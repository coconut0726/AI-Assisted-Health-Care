using System;
using System.IO;
using System.Linq;
using HomeCare.Procedures.Actions;
using Newtonsoft.Json.Linq;

namespace HomeCare.Authoring
{
    public static class ActionTemporalChecks
    {
#if UNITY_EDITOR
        [UnityEditor.MenuItem("AHC/Checks/Temporal verification")]
        public static void RunInEditor() => UnityEngine.Debug.Log("Temporal verification: " + Run("Assets/_Project/Content/Procedures") + " checks passed.");
#endif
        public static int Run(string directory)
        {
            int count = 0;
            Action<bool, string> check = (ok, name) => { if (!ok) throw new Exception("Temporal checks: " + name); count++; };
            Action<System.Action, string> rejects = (body, name) =>
            { bool rejected = false; try { body(); } catch (ArgumentException) { rejected = true; } check(rejected, name); };
            var buffer = new ActionFrameWindow(); buffer.Reset("attempt-1");
            for (int i = 0; i < 10; i++) buffer.Add(Frame("attempt-1", i));
            var frames = buffer.Snapshot(9);
            check(frames.Length == 6 && frames.First().CapturedAtRealtime == 4 && frames.Last().CapturedAtRealtime == 9,
                "the rolling window keeps the last five seconds including both endpoints");
            check(buffer.Count == 6 && buffer.SpanSeconds == 5, "older image payloads are evicted as captures arrive");
            check(buffer.Snapshot(12).All(f => f.CapturedAtRealtime >= 7), "a late request cannot reuse expired observations");
            check(!buffer.Add(frames.Last()) && buffer.Count == 6, "duplicate captures do not inflate temporal coverage");
            check(!buffer.Add(Frame("attempt-1", 1)) && !buffer.Add(Frame("other-action", 10)), "expired and foreign captures are rejected");
            var reduced = buffer.Snapshot(9, 3);
            check(reduced.Length == 3 && reduced.First() == frames.First() && reduced.Last() == frames.Last(), "a smaller image budget preserves window endpoints");
            buffer.Reset("attempt-2");
            check(buffer.Count == 0 && !buffer.Add(frames.Last()), "retry/pause epochs reject a late capture from the earlier epoch");
            var invalid = Frame("attempt-2", 1); invalid.Jpeg = null;
            rejects(() => buffer.Add(invalid), "empty image payloads cannot become temporal observations");
            for (int i = 0; i < 100; i++) buffer.Add(Frame("attempt-2", i / 100.0, "dense-" + i));
            check(buffer.Count == 64, "the capture cache has a hard memory-entry bound");
            check(buffer.Snapshot(0.5).All(f => f.CapturedAtRealtime <= 0.5), "future captures are excluded from a frozen request");

            var session = RuleSession(directory);
            string scope = session.RunId + "/" + session.CurrentAction.action_id + "/attempt-1";
            var earlier = Frame(scope, 7); var current = Frame(scope, 10);
            var ticket = session.BeginVerification();
            string requestText = ActionVerificationProtocol.CreateRequest(session, ticket, current,
                new[] { Frame(scope, 4), earlier, Frame(scope, 11) });
            var request = JObject.Parse(requestText); var context = JObject.Parse((string)request["input"][0]["text"]);
            check(request["input"].Count(p => (string)p["type"] == "image") == 2,
                "only in-window frames and the latest completion image are sent");
            check((int)context["recent_action_frames"]["sample_count"] == 2 && (double)context["recent_action_frames"]["actual_span_seconds"] == 3,
                "the prompt reports actual observed span instead of assuming a complete five-second clip");
            check(context["completion_checks"].All(q => (string)q["observation_scope"] == "current_frame") &&
                context["execution_rule_checks"].All(q => (string)q["observation_scope"] == "recent_action_frames"),
                "completion and execution rules have separate observation scopes");
            check((string)request["input"][1]["text"] == "Execution-rule sample " + earlier.FrameId + ", captured " + earlier.CapturedAtUtc + ". Not a current completion image.",
                "old frames are timestamped, ordered and labeled as rule-only samples");
            check((string)request["input"].Last()["data"] == Convert.ToBase64String(current.Jpeg), "the latest image appears last in a temporal request");
            var reply = Answer(ticket); var postId = ticket.Checks.First(q => q.category == "postcondition").requirement_id;
            var ruleId = ticket.Checks.First(q => q.category == "error_compliance").requirement_id;
            reply.results.First(r => r.requirement_id == postId).frame_ids = new[] { earlier.FrameId };
            session.Accept(ticket, reply);
            check(session.Result(postId).status == ActionRequirementSession.Unknown && !session.CanAdvance,
                "an old successful-looking image cannot certify present completion");
            check(session.Result(ruleId).status == ActionRequirementSession.Yes, "the independent execution-rule result remains available");

            ticket = session.BeginVerification(); ActionVerificationProtocol.CreateRequest(session, ticket, current, new[] { earlier });
            reply = Answer(ticket); reply.results.First(r => r.requirement_id == ruleId).status = ActionRequirementSession.Unknown;
            reply.results.First(r => r.requirement_id == ruleId).frame_ids = Array.Empty<string>();
            session.Accept(ticket, reply);
            check(session.Result(postId).status == ActionRequirementSession.Yes && !session.ShouldAutoAdvance(true, false),
                "completion alone cannot trigger auto advancement while a rule is unknown");

            ticket = session.BeginVerification(); ActionVerificationProtocol.CreateRequest(session, ticket, current, new[] { earlier });
            reply = Answer(ticket); var violation = reply.results.First(r => r.requirement_id == ruleId);
            violation.status = ActionRequirementSession.No; violation.frame_ids = new[] { "not-in-request" };
            session.Accept(ticket, reply);
            check(!session.HasLatchedViolation && session.Result(ruleId).status == ActionRequirementSession.Unknown,
                "a violation citing an unrelated frame is unresolved rather than latched as a fact");

            session.Confirm(ruleId);
            ticket = session.BeginVerification(); ActionVerificationProtocol.CreateRequest(session, ticket, current, new[] { earlier });
            reply = Answer(ticket); violation = reply.results.First(r => r.requirement_id == ruleId);
            violation.status = ActionRequirementSession.No; violation.frame_ids = new[] { "not-in-request" };
            session.Accept(ticket, reply);
            check(session.IsHumanConfirmed(ruleId) && !session.HasLatchedViolation,
                "an ungrounded model contradiction cannot revoke an explicit operator confirmation");

            ticket = session.BeginVerification(); ActionVerificationProtocol.CreateRequest(session, ticket, current, new[] { earlier });
            reply = Answer(ticket); violation = reply.results.First(r => r.requirement_id == ruleId);
            violation.status = ActionRequirementSession.No; violation.frame_ids = new[] { earlier.FrameId };
            session.Accept(ticket, reply);
            check(session.HasLatchedViolation && !session.ShouldAutoAdvance(true, true) && !session.IsHumanConfirmed(ruleId),
                "a witnessed earlier violation blocks progression even with a completed latest image");
            check(session.History.Last(h => h.event_type == "rule_violation").frame_ids.SequenceEqual(new[] { earlier.FrameId }),
                "the violation log retains the actual supporting frame reference");
            ticket = session.BeginVerification(); ActionVerificationProtocol.CreateRequest(session, ticket, current, new[] { earlier });
            session.Accept(ticket, Answer(ticket));
            check(session.HasLatchedViolation && !session.CanAdvance, "a later compliant window does not erase the recorded violation");

            session.RetryCurrentAction();
            ticket = session.BeginVerification(); var retryCurrent = Frame(session.RunId + "/" + session.CurrentAction.action_id + "/attempt-2", 12);
            rejects(() => ActionVerificationProtocol.CreateRequest(session, ticket, retryCurrent, new[] { earlier }),
                "earlier-attempt images cannot enter a retry's verification request");
            var retryEarlier = Frame(retryCurrent.ScopeId, 11);
            ActionVerificationProtocol.CreateRequest(session, ticket, retryCurrent, new[] { retryEarlier });
            session.Accept(ticket, Answer(ticket));
            check(session.CanAdvance && session.ShouldAutoAdvance(true, false), "all groups passing after retry permit normal automatic progression");
            check(!session.ShouldAutoAdvance(false, false) && !session.ShouldAutoAdvance(false, true),
                "the old auto-skip option does not automatically advance an applicable action");
            var pending = session.BeginVerification();
            check(!session.ShouldAutoAdvance(true, true), "a pending verification prevents committing a previous pass");
            session.Fail(pending, "Network error");
            check(!session.ShouldAutoAdvance(true, true), "a failed verification revokes automated readiness");

            var warmup = RuleSession(directory); var warmTicket = warmup.BeginVerification();
            var firstFrame = Frame(warmup.RunId + "/" + warmup.CurrentAction.action_id + "/first", 0);
            ActionVerificationProtocol.CreateRequest(warmup, warmTicket, firstFrame, Array.Empty<ActionObservationFrame>());
            warmup.Accept(warmTicket, Answer(warmTicket));
            check(warmup.CurrentChecks.Where(q => q.category == "error_compliance").All(q => warmup.Result(q.requirement_id).status == ActionRequirementSession.Unknown),
                "one initial sample cannot automatically confirm a temporal execution rule");
            check(!warmup.ShouldAutoAdvance(true, true), "automatic progression waits during rule-window warmup");
            warmTicket = warmup.BeginVerification(); ActionVerificationProtocol.CreateRequest(warmup, warmTicket, firstFrame, Array.Empty<ActionObservationFrame>());
            var firstViolation = Answer(warmTicket); firstViolation.results.First(r => r.requirement_id == ruleId).status = ActionRequirementSession.No;
            warmup.Accept(warmTicket, firstViolation);
            check(warmup.HasLatchedViolation, "a conclusive violation can be reported immediately from one sample");

            var wound = ActionProcedureJson.Parse(File.ReadAllText(Path.Combine(directory, "wound_action_requirements.json")));
            var manual = new ActionRequirementSession(wound);
            check(!manual.ShouldAutoAdvance(true, false), "an action requiring operator completion never auto-passes an empty rubric");
            manual.ConfirmActionCompletion(); check(manual.ShouldAutoAdvance(true, false), "explicit operator completion may then trigger automatic progression");
            wound.steps[0].actions[0].applicability_condition = "The source condition holds.";
            var conditional = new ActionRequirementSession(wound);
            check(!conditional.ShouldAutoAdvance(true, true), "unknown applicability cannot trigger an automatic skip");
            conditional.ConfirmApplicability(false);
            check(conditional.ShouldAutoAdvance(true, false) && conditional.ShouldAutoAdvance(false, true) && !conditional.ShouldAutoAdvance(false, false),
                "global auto-advance and the legacy skip-only option preserve their distinct behavior");
            return count;
        }

        static ActionObservationFrame Frame(string scope, double time, string id = null) => new()
        { FrameId = id ?? "frame-" + time, ScopeId = scope, CapturedAtRealtime = time,
            CapturedAtUtc = new DateTime(2026, 12, 8, 0, 0, 0, DateTimeKind.Utc).AddSeconds(time).ToString("o"), Jpeg = new[] { (byte)(time + 1) } };

        static ActionRequirementSession RuleSession(string directory)
        {
            var s = new ActionRequirementSession(ActionProcedureJson.Parse(File.ReadAllText(Path.Combine(directory, "tabletop_action_requirements.json"))));
            for (int guard = 0; guard < 10 && s.CurrentAction.action_id != "A3"; guard++)
            {
                foreach (var q in s.CurrentChecks.ToArray()) s.Confirm(q.requirement_id);
                if (s.CanAdvance) s.Advance();
            }
            return s;
        }

        static ActionVerificationReply Answer(ActionVerificationTicket t) => new()
        { request_id = t.RequestId, action_id = t.ActionId, step_id = t.StepId, phase = t.Phase, action_applicability = "applies",
            results = t.Checks.Select(q => new ActionCheckResult { requirement_id = q.requirement_id, status = ActionRequirementSession.Yes,
                reason = "Observed in the supplied test image(s).", frame_ids = q.category == "error_compliance" ? t.RecentFrameIds : new[] { t.CurrentFrameId } }).ToArray() };
    }
}
