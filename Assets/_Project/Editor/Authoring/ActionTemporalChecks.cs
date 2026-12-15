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
            CheckAttemptTiming(directory, check, rejects);
            CheckSplitVerification(directory, check, rejects);
            var joint = new HomeCare.AR.JointHandCrop();
            var union = joint.Next(640, 480, (15, 30, 115, 140), (200, 100, 310, 180));
            check(union.Value == (15, 30, 310, 180), "two expanded regions become a single interaction crop");
            var smoothed = joint.Next(640, 480, null, (220, 120, 430, 160));
            check(smoothed.Value.left > 15 && smoothed.Value.left < 220 && smoothed.Value.right == 430, "shrink smoothly without clipping movement");
            check(!joint.Next(640, 480, null, null).HasValue && joint.Next(640, 480, (50, 90, 140, 200), null).Value.left == 50,
                "tracking loss clears smoothing and never reuses a previous crop");
            check(!joint.Next(640, 480, (0, 0, 100, 100), (500, 400, 640, 480)).HasValue, "no full scene fallback");
            var buffer = new ActionFrameWindow(); buffer.Reset("attempt-1");
            for (int i = 0; i < 10; i++) buffer.Add(Frame("attempt-1", i));
            var frames = buffer.Snapshot(9);
            check(frames.Length == 6 && frames.First().CapturedAtRealtime == 4 && frames.Last().CapturedAtRealtime == 9,
                "the rolling window keeps the last five seconds including both endpoints");
            check(buffer.Count == 6 && buffer.SpanSeconds == 5, "older image payloads are evicted as captures arrive");
            check(buffer.Snapshot(12).All(f => f.CapturedAtRealtime >= 7), "a late request cannot reuse expired observations");
            check(!buffer.Add(frames.Last()) && buffer.Count == 6, "duplicate captures do not inflate temporal coverage");
            check(!buffer.Add(Frame("attempt-1", 1)) && !buffer.Add(Frame("other-action", 10)), "expired and foreign captures are rejected");
            var candidates = buffer.Unchecked(9, 3, out bool expired);
            check(!expired && candidates.Select(f => f.CapturedAtRealtime).SequenceEqual(new double[] { 4, 6, 7, 9 }),
                "six unexamined times are spread over four slots");
            check(buffer.Unchecked(9, 8, out expired).Length == 1 && !expired, "short final window never reuses the cursor");
            check(buffer.Unchecked(9, 9, out expired).Length == 0, "no replay after a successful request");
            buffer.Unchecked(9, 1, out expired);
            check(expired, "expired unchecked samples produce a gap");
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

        static void CheckAttemptTiming(string directory, Action<bool, string> check, Action<System.Action, string> rejects)
        {
            void Blocks(System.Action body, string name)
            {
                bool blocked = false;
                try { body(); } catch (InvalidOperationException) { blocked = true; }
                check(blocked, name);
            }
            ActionProcedure Plan(bool start = true, bool end = true, bool rule = true)
            {
                var p = ActionProcedureJson.Parse(File.ReadAllText(Path.Combine(directory, "tabletop_action_requirements.json")));
                var a = p.steps[1].actions[1];
                a.dependencies = Array.Empty<string>();
                if (!rule) a.error_criteria = Array.Empty<ActionErrorCriterion>();
                p.steps = new[] { new ActionStep { step_id = "S1", step_name = "Wrap", actions = new[] { a } } };
                a.attempt_conditions = new[] {
                    new AttemptCondition { kind = "initiation", earlier = "Strap beside block", later = "Hand bends strap around block",
                        source = "explicit_instruction", source_reference = a.original_text, reviewed = start },
                    new AttemptCondition { kind = "end", earlier = "Hand moving strap", later = "Hand releases strap and withdraws",
                        source = "explicit_instruction", source_reference = a.original_text, reviewed = end }
                };
                return p;
            }
            ActionVerificationTicket Bind(ActionRequirementSession s, double now, params double[] earlier)
            {
                var ticket = s.BeginVerification();
                ActionVerificationProtocol.CreateRequest(s, ticket, Frame(s.FrameScope, now), earlier.Select(t => Frame(s.FrameScope, t)).ToArray());
                return ticket;
            }
            void AnswerPost(ActionRequirementSession s, double now, string verdict)
            {
                var ticket = Bind(s, now);
                var reply = Answer(ticket);
                reply.results.Single(r => ticket.Checks.Any(q => q.category == "postcondition" && q.requirement_id == r.requirement_id)).status = verdict;
                s.Accept(ticket, reply);
            }
            var session = new ActionRequirementSession(Plan());
            var initialAttempt = session.AttemptId;
            check(session.Phase == ActionCheckPhase.Ready && session.CurrentChecks.Single().category == "initiation" &&
                !session.CanAdvance, "Ready requests only initiation");
            Blocks(session.Advance, "Ready cannot advance");
            var one = Bind(session, 0); session.Accept(one, Answer(one));
            check(session.Phase == ActionCheckPhase.Ready && session.Result(one.Checks[0].requirement_id).status == "unknown",
                "one frame cannot establish initiation");
            foreach (var refs in new[] { new[] { "frame-2", "frame-1" }, new[] { "frame-1", "frame-1" },
                new[] { "other", "frame-2" }, new[] { "frame-1" }, new[] { "frame-0", "frame-1", "frame-2" } })
            {
                var invalid = Bind(session, 2, 0, 1); var response = Answer(invalid);
                response.results[0].frame_ids = refs;
                session.Accept(invalid, response);
                check(session.Phase == ActionCheckPhase.Ready, "missing, extra, reversed or invalid timing evidence cannot start an attempt");
            }
            var idle = Bind(session, 2, 1); var idleReply = Answer(idle); idleReply.results[0].status = "not_satisfied";
            session.Accept(idle, idleReply);
            check(session.OverallStatus == "unknown" && !session.HasLatchedViolation, "waiting for initiation is not an error");
            var startTicket = session.BeginVerification();
            var startRequest = ActionVerificationProtocol.CreateRequest(session, startTicket, Frame(session.FrameScope, 3),
                new[] { Frame(session.FrameScope, 1), Frame(session.FrameScope, 2) });
            check(startRequest.Contains("Hand bends strap") && !startRequest.Contains("Hand releases strap") &&
                startRequest.Contains("VISUAL EVIDENCE REVIEW") && startRequest.Contains("exactly TWO"),
                "the single request carries only the active cue and retains evidence review");
            var startReply = Answer(startTicket); startReply.results[0].frame_ids = new[] { "frame-1", "frame-2" };
            session.Accept(startTicket, startReply);
            check(session.Phase == ActionCheckPhase.InProgress && session.CurrentChecks.Select(q => q.category)
                .SequenceEqual(new[] { "end", "error_compliance" }) && !session.CanAdvance, "end and execution rules share the next poll");
            var watching = Bind(session, 4, 0, 1, 2, 3);
            check(watching.RecentFrameIds.SequenceEqual(new[] { "frame-2", "frame-3", "frame-4" }),
                "rule samples begin at the observed onset, retaining frames collected during inference");
            var still = Answer(watching);
            still.results[0].status = "unknown";
            still.results[1].status = "not_satisfied"; still.results[1].frame_ids = new[] { "frame-1" };
            session.Accept(watching, still);
            check(!session.HasLatchedViolation && session.Phase == ActionCheckPhase.InProgress,
                "neither an occlusion nor a pre-start violation can end the attempt");
            var ending = Bind(session, 5, 4);
            session.Accept(ending, Answer(ending));
            check(session.Phase == ActionCheckPhase.AttemptEnded && !session.CanAdvance &&
                session.CurrentChecks.Single().category == "postcondition" && session.DisplayChecks.Length == 2,
                "end freezes independent rule evidence and requests a fresh result");
            var stale = session.BeginVerification();
            rejects(() => ActionVerificationProtocol.CreateRequest(session, stale, Frame(session.FrameScope, 5), null),
                "the end image cannot be reused as a fresh postcondition");
            session.Fail(stale, "no fresh image");
            AnswerPost(session, 6, "not_satisfied");
            check(session.Phase == ActionCheckPhase.AttemptEnded && !session.CanAdvance, "one missed result cannot classify failure");
            AnswerPost(session, 7, "unknown"); AnswerPost(session, 8, "not_satisfied");
            check(session.Phase == ActionCheckPhase.AttemptEnded, "unknown interrupts consecutive contradictions");
            AnswerPost(session, 9, "not_satisfied");
            check(session.Phase == ActionCheckPhase.NeedsCorrection && !session.ShouldAutoAdvance(true, true) &&
                !session.HasLatchedViolation, "two fresh contradictions request correction without inventing an execution violation");
            AnswerPost(session, 10, "satisfied");
            check(session.ShouldAutoAdvance(true, false) && session.History.All(h => h.attempt_id == initialAttempt) &&
                session.History.Select(h => h.event_type).SequenceEqual(new[] { "attempt_started", "attempt_ended", "correction_needed", "result_corrected" }),
                "fresh result restores readiness and keeps attempt history");
            session.Advance(); check(session.Completed, "the timed Action can complete");
            CheckTimingFallbacks(Plan(), Plan(true, false, false), Plan(false, true, false), check, rejects, Blocks);
            CheckTimingRecovery(Plan(), Plan(true, false, false), Plan(false, true, false), check, rejects);
            CheckErrorAssistance(Plan(), Plan(false, false, false), check, rejects, Blocks);
            CheckViolationOnly(Plan(), Plan(false, false, false), check, rejects, Blocks);
            CheckAtomicVerification(Plan(false, false), Plan(), check, rejects);
        }

        static void CheckAtomicVerification(ActionProcedure mixed, ActionProcedure timed, Action<bool, string> check,
            Action<System.Action, string> rejects)
        {
            const ActionVerificationMode atomic = ActionVerificationMode.AtomicVQA;
            JObject Request(ActionRequirementSession session, ActionVerificationTicket ticket, int time) =>
                JObject.Parse(ActionVerificationProtocol.CreateRequest(session, ticket, Frame(session.FrameScope, time),
                    new[] { Frame(session.FrameScope, time - 1) }));
            JObject Context(JObject request) => JObject.Parse((string)request["input"][0]["text"]);
            void Approve(VisualQuestion item, string question)
            {
                item.vqa_question = question; item.vqa_reviewed = true;
            }
            var s = new ActionRequirementSession(mixed);
            var legacy = s.BeginVerification(atomic);
            var original = Request(s, legacy, 1);
            check(s.ReviewedQuestionCount == 0 && legacy.QuestionCount == 0 &&
                (string)original["system_instruction"] == HomeCare.Procedures.RequirementsPrompts.VerifyAction,
                "Atomic VQA with a legacy plan uses the original instructions without extra tokens");

            var a = mixed.steps.Single().actions.Single();
            var post = a.postconditions.Single();
            var rule = a.error_criteria.Single();
            Approve(post, "Is the yellow strap wrapped around the red block?");
            Approve(rule, "Is the red block on the blue pad during wrapping?");
            rule.applicability_condition = "The strap is being wrapped.";
            var pending = new ActionRequirement { requirement_id = "A3__violation_2", condition = "The strap ends overlap.",
                source = "author_edit", source_reference = "Tabletop test", vqa_question = "Do the ends overlap?" };
            a.postconditions = new[] { post, pending };
            var shared = new ActionErrorCriterion { criterion_id = "P_TRAY", error_type = "spatial_error",
                relevant_action_ids = new[] { a.action_id }, source = "author_edit", source_reference = "Tabletop test",
                compliance_condition = "The pad stays on the tray.", violation_condition = "The pad is off the tray." };
            Approve(shared, "Does the pad remain on the tray during wrapping?");
            mixed.procedure_error_criteria = new[] { shared };
            Approve(a.attempt_conditions[0], "Does the person begin wrapping the block?");
            ProcessReview Event(string text, bool enabled) => new() { mode = ProcessReview.ViolationOnly, description = text,
                source = "explicit_instruction", source_reference = a.original_text, reviewed = enabled };
            var disabled = Event("The wrong block is being wrapped.", false);
            var visible = Event("The wrong strap is being used.", true);
            var fallback = Event("The strap is being cut.", true);
            Approve(disabled, "Is the wrong block being wrapped?");
            Approve(visible, "Is the person wrapping a different strap around the block?");
            a.process_reviews = new[] { disabled, visible, fallback };
            s = new ActionRequirementSession(mixed);
            check(s.ReviewedQuestionCount == 4 && s.Phase == ActionCheckPhase.Completion,
                "question approval does not enable a disabled timing cue or violation");
            var baseline = s.BeginVerification();
            var before = Request(s, baseline, 2);
            check(baseline.PromptMode == ActionVerificationMode.Condition && baseline.QuestionCount == 0 &&
                !before.ToString().Contains(post.vqa_question) && !before.ToString().Contains(visible.vqa_question),
                "Condition is the default even for a fully approved question");
            s.Fail(baseline, "Compare the same images");
            var ticket = s.BeginVerification(atomic);
            var after = Request(s, ticket, 2);
            var data = Context(after);
            string Text(string group, string id) => (string)data[group].Single(q => (string)q["requirement_id"] == id)["condition"];
            check(ticket.QuestionCount == 4 && Text("current_requirements", post.requirement_id) == post.vqa_question &&
                Text("completion_checks", post.requirement_id) == post.vqa_question &&
                Text("completion_checks", pending.requirement_id) == pending.condition && !after.ToString().Contains(pending.vqa_question),
                "each completion check independently chooses reviewed wording across both lists");
            check(Text("execution_rule_checks", rule.criterion_id) == rule.vqa_question &&
                Text("current_requirements", shared.criterion_id) == shared.vqa_question &&
                (string)data["execution_rule_checks"][0]["applicability_condition"] == rule.applicability_condition &&
                (bool)data["execution_rule_checks"][1]["is_global"], "local and shared compliance questions retain their scope");
            var observed = ticket.Checks.First(q => q.IsViolationOnly);
            check(observed.requirement_id != pending.requirement_id && ticket.UsesQuestion(observed.requirement_id) &&
                !ticket.UsesQuestion(pending.requirement_id) && (string)data["violation_only_checks"][0]["description"] == visible.vqa_question &&
                (string)data["violation_only_checks"][1]["description"] == fallback.description && !after.ToString().Contains(disabled.vqa_question),
                "only enabled violations use their own reviewed question even after an ID collision");
            check(!after.ToString().Contains(post.condition) && !after.ToString().Contains(rule.compliance_condition) &&
                !after.ToString().Contains(visible.description) && s.DisplayChecks.First().condition == post.condition,
                "the prompt replaces each claim while the interface retains the plan");
            string instructions = (string)after["system_instruction"];
            check(instructions.Contains("Yes means observed") && instructions.Contains("Yes means satisfied") &&
                instructions.Contains("VISUAL EVIDENCE REVIEW") && instructions.EndsWith((string)before["system_instruction"]),
                "the question instructions preserve separate event polarity, evidence review and reasoning");
            check(before["input"].Skip(1).Select(i => i.ToString()).SequenceEqual(after["input"].Skip(1).Select(i => i.ToString())) &&
                before["response_format"].ToString().Replace(baseline.RequestId, ticket.RequestId) == after["response_format"].ToString(),
                "switching modes preserves the ordered image payloads, timestamps and response schema");
            var answer = Answer(ticket);
            answer.violation_observations = new[] { new ActionCheckResult { requirement_id = observed.requirement_id,
                status = "yes", reason = "A different strap is being wrapped.", frame_ids = new[] { ticket.CurrentFrameId } } };
            rejects(() => s.Accept(ticket, answer), "a literal yes cannot bypass the required event vocabulary");
            answer.violation_observations[0].status = "observed";
            s.Accept(ticket, answer);
            check(s.HasLatchedViolation && !s.CanAdvance && s.AssistanceChecks.Single().condition == visible.description,
                "the event blocks progression and assistance still describes the actual violation");

            a = timed.steps.Single().actions.Single();
            var pre = new ActionRequirement { requirement_id = "A3__initiation", condition = "The block is visible.",
                requires_expert_review = true, source = "author_edit", source_reference = "Tabletop test" };
            Approve(pre, "Is the red block visible?");
            a.preconditions = new[] { pre }; a.tools = new[] { "strap" };
            var start = a.attempt_conditions[0]; var end = a.attempt_conditions[1];
            Approve(start, "Does the hand begin bending the strap around the block?");
            Approve(end, "Does the hand go from moving the strap to releasing it?");
            Approve(a.postconditions.Single(), post.vqa_question);
            s = new ActionRequirementSession(timed);
            var prep = s.BeginVerification(atomic);
            var prepData = Context(Request(s, prep, 1));
            check(prep.QuestionCount == 1 && (string)prepData["current_requirements"][0]["condition"] == pre.vqa_question &&
                (string)prepData["required_supplies"].Single()["name"] == "strap" && !prep.UsesQuestion(prep.Checks.Last().requirement_id),
                "supplies keep their presence check beside a visual precondition question");
            var prepAnswer = Answer(prep); prepAnswer.results.Last().status = "unknown";
            s.Accept(prep, prepAnswer);
            check(s.Result(pre.requirement_id).status == "unknown", "reviewing a question never lifts the expert review restriction");
            foreach (var q in s.CurrentChecks) s.Confirm(q.requirement_id);
            for (int now = 2; now <= 3; now++)
            {
                var ready = s.BeginVerification(atomic); var req = Request(s, ready, now);
                check(ready.Checks.Single().requirement_id != pre.requirement_id && req.ToString().Contains(start.vqa_question) &&
                    !req.ToString().Contains(end.vqa_question) && req.ToString().Contains("exactly TWO"), "start questions keep the ordered evidence policy");
                var unclear = Answer(ready); unclear.results.Single().status = "unknown"; s.Accept(ready, unclear);
            }
            var expanded = s.BeginVerification(atomic); var expandedRequest = Request(s, expanded, 4);
            check(expanded.TimingRecovery && expanded.QuestionCount == 2 && expandedRequest.ToString().Contains(end.vqa_question) &&
                expanded.Checks.Where(q => q.IsRecoveryProbe).All(q => !expanded.UsesQuestion(q.requirement_id)),
                "expanded monitoring uses reviewed timing questions alongside unchanged recovery probes");
            var recovered = Answer(expanded);
            foreach (var r in recovered.results) r.status = r.requirement_id == expanded.Checks[0].requirement_id ? "satisfied" : "unknown";
            s.Accept(expanded, recovered);
            var stopping = s.BeginVerification(atomic); Request(s, stopping, 5); s.Accept(stopping, Answer(stopping));
            for (int now = 6; now <= 7; now++)
            {
                var result = s.BeginVerification(atomic); var request = Request(s, result, now);
                check(request["input"].Count(i => (string)i["type"] == "image") == 1 && result.QuestionCount == 1,
                    "ended attempts verify the result from a single fresh image");
                var mismatch = Answer(result); mismatch.results.Single().status = "not_satisfied"; s.Accept(result, mismatch);
            }
            var recheck = s.BeginVerification(atomic); var correction = Request(s, recheck, 8);
            check(s.RecheckingResult && recheck.RecheckIds.Single() == post.requirement_id &&
                correction.ToString().Contains(post.vqa_question) && correction.ToString().Contains("fresh review"),
                "targeted rechecking uses the same question and existing correction policy");
            s.Accept(recheck, Answer(recheck));
            check(s.CanAdvance, "the same correction and execution gates still control advancement in VQA mode");
        }

        static void CheckErrorAssistance(ActionProcedure plan, ActionProcedure untimed, Action<bool, string> check,
            Action<System.Action, string> rejects, Action<System.Action, string> blocks)
        {
            const string yes = "satisfied", no = "not_satisfied", unknown = "unknown";
            var a = plan.steps.Single().actions.Single();
            var first = a.postconditions.Single();
            var second = new ActionRequirement { requirement_id = "A3_POST2", condition = "The strap ends overlap.",
                source = "explicit_instruction", source_reference = a.original_text };
            a.postconditions = new[] { first, second };
            var rule = a.error_criteria.Single();
            var s = new ActionRequirementSession(plan);
            void End(int time, bool confirmRule = true)
            {
                s.Confirm(s.CurrentChecks.Single().requirement_id);
                var t = s.BeginVerification();
                ActionVerificationProtocol.CreateRequest(s, t, Frame(s.FrameScope, time), new[] { Frame(s.FrameScope, time - 1) });
                var answer = Answer(t);
                if (!confirmRule) answer.results.Single(r => r.requirement_id == rule.criterion_id).status = unknown;
                s.Accept(t, answer);
            }
            string Observe(int time, string one, string two, string execution = unknown,
                bool wrongEvent = false, bool stalePost = false, bool omitSecond = false)
            {
                var t = s.BeginVerification();
                var request = ActionVerificationProtocol.CreateRequest(s, t, Frame(s.FrameScope, time),
                    new[] { Frame(s.FrameScope, time - 0.5) });
                var reply = Answer(t);
                foreach (var r in reply.results)
                {
                    r.status = r.requirement_id == first.requirement_id ? one : r.requirement_id == second.requirement_id ? two : execution;
                    if (r.status == no) r.reason = "Earlier visible mismatch " + r.requirement_id;
                    if (r.status == unknown) r.frame_ids = Array.Empty<string>();
                    if (stalePost && r.requirement_id == second.requirement_id) r.frame_ids = new[] { t.RecentFrameIds.First() };
                }
                if (omitSecond) reply.results = reply.results.Where(r => r.requirement_id != second.requirement_id).ToArray();
                if (wrongEvent) reply.violation_observations = new[] { new ActionCheckResult {
                    requirement_id = t.Checks.Single(q => q.IsViolationOnly).requirement_id, status = "observed",
                    frame_ids = new[] { t.RecentFrameIds.First() }, reason = "A different strap is being wrapped." } };
                Array.Reverse(reply.results);
                s.Accept(t, reply);
                return request;
            }
            End(1);
            Observe(2, no, yes); Observe(3, yes, no);
            check(!s.HasAssistance, "different one-off result mismatches do not trigger correction");
            var previousScope = s.FrameScope;
            Observe(4, no, no);
            var trigger = s.AssistanceFor(second.requirement_id);
            check(s.RecheckingResult && s.AssistanceChecks.Single().condition == second.condition && trigger.requirement_id == second.requirement_id &&
                trigger.frame_ids.SequenceEqual(new[] { "frame-3", "frame-4" }), "targeted assistance names the exact repeated condition and both supporting views");
            check(s.FrameScope != previousScope && s.NeedsRecentFrames && s.CurrentChecks.First().requirement_id == second.requirement_id,
                "correction starts a new observation window and puts the affected result first");
            blocks(() => s.Confirm(second.requirement_id), "confirmation cannot dismiss an outstanding contradiction before a recheck");
            var old = s.BeginVerification();
            rejects(() => ActionVerificationProtocol.CreateRequest(s, old, Frame(s.FrameScope, 4), null),
                "the image that triggered assistance cannot verify the correction");
            rejects(() => ActionVerificationProtocol.CreateRequest(s, old, Frame(s.FrameScope, 5), new[] { Frame(previousScope, 4) }),
                "earlier execution images cannot enter correction monitoring");
            check(!s.CanConfirmRequirement(second.requirement_id), "a pending review cannot be discarded by a confirmation");
            s.Fail(old, "offline");
            check(!s.CanAdvance && s.AssistanceFor(second.requirement_id) == trigger && s.Result(rule.criterion_id).status == yes &&
                !s.CanConfirmRequirement(second.requirement_id), "failure preserves the trigger and frozen rules without authorizing manual dismissal");
            var payload = JObject.Parse(Observe(5, no, no));
            var context = JObject.Parse((string)payload["input"][0]["text"]);
            check(context["recheck_ids"].Single().Value<string>() == second.requirement_id &&
                context["completion_checks"].Count() == 2 && context["execution_rule_checks"].Count() == 1 &&
                payload["input"].Count(i => (string)i["type"] == "image") == 2 &&
                ((string)payload["system_instruction"]).Contains("fresh review") && !payload.ToString().Contains("Earlier visible mismatch"),
                "one unbiased recheck request includes every result and the correction window without earlier verdicts");
            Observe(6, no, no); Observe(7, no, no);
            check(s.AssistanceChecks.Length == 2 && s.History.Count(h => h.event_type == "correction_needed") == 2,
                "each outstanding item is recorded once even across repeated failures");
            Observe(8, yes, yes, stalePost: true);
            check(s.RecheckingResult && s.AssistanceChecks.Single().requirement_id == second.requirement_id &&
                !s.CanConfirmRequirement(second.requirement_id) && !s.CanAdvance,
                "one verified correction cannot clear another item supported only by an older frame");
            Observe(9, unknown, yes);
            check(!s.HasAssistance && !s.CanAdvance && s.RecheckingResult && s.History.Count(h => h.event_type == "result_corrected") == 2,
                "individual corrections do not combine stale model passes across images");
            Observe(10, yes, yes);
            check(s.CanAdvance && s.Phase == ActionCheckPhase.AttemptEnded && s.History.Any(h => h.event_type == "result_corrected" &&
                h.requirement_id == second.requirement_id && h.source == "VLM" && h.frame_ids.Single() == "frame-9"),
                "all results passing together restores readiness and records fresh evidence per corrected item");
            Observe(11, yes, no); Observe(12, yes, no);
            check(s.History.Count(h => h.event_type == "correction_needed") == 3, "a later recurrence starts a new correction");
            Observe(13, yes, unknown, omitSecond: true);
            check(!s.CanConfirmRequirement(second.requirement_id), "omission is not an explicit inconclusive recheck");
            Observe(14, yes, unknown);
            check(!s.CanAdvance && s.CanConfirmRequirement(second.requirement_id), "a genuinely unclear recheck offers explicit operator review");
            s.RefreshAfterPause();
            check(s.HasAssistance && !s.CanConfirmRequirement(second.requirement_id), "pause retains open issues and expires manual review eligibility");
            var paused = s.BeginVerification();
            rejects(() => ActionVerificationProtocol.CreateRequest(s, paused, Frame(s.FrameScope, 14), null),
                "a pause cannot make a previous result frame fresh");
            ActionVerificationProtocol.CreateRequest(s, paused, Frame(s.FrameScope, 14.5), new[] { Frame(s.FrameScope, 14) });
            check(paused.RecentFrameIds.Length == 1, "the preceding observation is excluded from the new correction window");
            s.Fail(paused, "offline");
            Observe(15, yes, unknown);
            s.Confirm(second.requirement_id);
            check(s.CanAdvance && s.History.Last().source == "human_confirmation" && s.History.Last().frame_ids.Length == 0,
                "operator correction does not claim visual evidence");
            s.ResumeAttempt();
            check(!s.HasAssistance && !s.CanAdvance && !s.IsHumanConfirmed(second.requirement_id), "resuming discards old result approvals");
            s.RetryCurrentAction(); End(16, false);
            Observe(17, no, yes); Observe(18, no, yes); Observe(19, yes, yes, yes);
            check(s.NeedsRuleConfirmation && !s.CanAdvance && s.Result(rule.criterion_id).status == unknown,
                "a compliant correction cannot retroactively certify unclear execution");
            Observe(20, no, yes); Observe(21, no, yes); Observe(22, yes, yes, no);
            check(s.HasLatchedViolation && !s.RecheckingResult && !s.CanAdvance && s.AssistanceChecks.Single().requirement_id == rule.criterion_id &&
                s.History.Last().event_type == "rule_violation", "a new rule breach during correction takes priority over passing results");
            blocks(() => s.Confirm(rule.criterion_id), "a detected process breach cannot be confirmed away");
            s.RetryCurrentAction();
            check(!s.HasAssistance && s.History.Any(h => h.event_type == "rule_violation"), "retry closes local assistance while retaining prior evidence");

            a.process_reviews = new[] { new ProcessReview { mode = ProcessReview.ViolationOnly, reviewed = true,
                description = "The user is wrapping a different strap around the block.", source = "explicit_instruction",
                source_reference = a.original_text } };
            s = new ActionRequirementSession(plan); End(1);
            Observe(2, no, yes); Observe(3, no, yes);
            var request = Observe(4, yes, yes, wrongEvent: true);
            check(request.Contains("violation_only_checks") && s.HasLatchedViolation && s.AssistanceChecks.Single().IsViolationOnly &&
                s.AssistanceFor(s.AssistanceChecks.Single().requirement_id).frame_ids.Length == 1 && !s.CanResumeAttempt,
                "a brief reviewed event during correction preserves its own evidence and blocks recovery");
            s = new ActionRequirementSession(untimed);
            Observe(1, no, yes); Observe(2, no, yes);
            check(!s.HasAssistance && !s.CanAdvance && s.Phase == ActionCheckPhase.Completion,
                "an unfinished result without an end cue is not treated as an error");
        }

        static void CheckTimingRecovery(ActionProcedure both, ActionProcedure startOnly, ActionProcedure endOnly,
            Action<bool, string> check, Action<System.Action, string> rejects)
        {
            var s = new ActionRequirementSession(both);
            const string yes = "satisfied", no = "not_satisfied", unknown = "unknown";
            string Observe(int now, string start = unknown, string end = unknown, string activity = unknown,
                string release = unknown, string rule = yes, string post = yes, bool wrongEvent = false)
            {
                var t = s.BeginVerification();
                var request = ActionVerificationProtocol.CreateRequest(s, t, Frame(s.FrameScope, now), new[] { Frame(s.FrameScope, now - 1) });
                var reply = Answer(t);
                foreach (var r in reply.results)
                {
                    var q = t.Checks.Single(c => c.requirement_id == r.requirement_id);
                    r.status = q.category switch
                    {
                        AttemptCondition.Initiation => start, AttemptCondition.End => end,
                        ActiveActionCheck.Activity => activity, ActiveActionCheck.Released => release,
                        "error_compliance" => rule, _ => post
                    };
                    if (r.status == unknown) r.frame_ids = Array.Empty<string>();
                }
                if (wrongEvent) reply.violation_observations = new[] { new ActionCheckResult {
                    requirement_id = t.Checks.Single(q => q.IsViolationOnly).requirement_id,
                    status = "observed", reason = "The wrong strap is being wrapped.", frame_ids = new[] { t.CurrentFrameId } } };
                Array.Reverse(reply.results);
                s.Accept(t, reply);
                return request;
            }

            var normal = Observe(1); Observe(1);
            check(!s.TimingRecovery && !normal.Contains("action_activity"), "repeated samples do not open recovery");
            s.Fail(s.BeginVerification(), "offline"); Observe(2);
            check(!s.TimingRecovery, "request failure interrupts the unknown sequence");
            var missing = s.BeginVerification();
            ActionVerificationProtocol.CreateRequest(s, missing, Frame(s.FrameScope, 3), new[] { Frame(s.FrameScope, 2) });
            var omitted = Answer(missing); omitted.results = Array.Empty<ActionCheckResult>();
            s.Accept(missing, omitted); Observe(4);
            check(!s.TimingRecovery, "omitted timing results do not count as model uncertainty");
            Observe(5);
            check(s.TimingRecovery && s.Phase == ActionCheckPhase.Ready && s.DisplayChecks.Single().IsTiming &&
                s.CurrentChecks.Select(q => q.category).SequenceEqual(new[] { "initiation", "action_activity", "end", "error_compliance" }),
                "two distinct uncertainties widen the next poll without exposing speculative confirmations");
            var expanded = JObject.Parse(Observe(6, rule: no));
            check(expanded["input"].Count(item => (string)item["type"] == "image") == 2 &&
                ((string)expanded["system_instruction"]).Contains("action_activity") &&
                ((string)expanded["system_instruction"]).Contains("VISUAL EVIDENCE REVIEW"),
                "recovery reuses the same images and retains visual review");
            check(!s.HasLatchedViolation && !s.CanAdvance && s.Phase == ActionCheckPhase.Ready,
                "preparation alone cannot establish an execution rule violation");
            Observe(7, start: no, activity: yes, end: yes, rule: no);
            check(!s.TimingRecovery && s.CurrentChecks.Single().category == "initiation" && !s.HasLatchedViolation,
                "clear negative start cancels recovery even if auxiliary answers conflict");
            Observe(8); Observe(9); Observe(10, activity: yes);
            check(s.Phase == ActionCheckPhase.InProgress && !s.TimingRecovery && s.ObserveFrom == 9 &&
                s.History.All(h => h.event_type != "attempt_started") && s.History.Single(h => h.event_type == "initiation_missed")
                    .frame_ids.SequenceEqual(new[] { "frame-9", "frame-10" }), "witnessed work establishes execution and preserves a missed start");
            Observe(11); Observe(12);
            var preview = s.CurrentChecks.Single(q => q.category == "postcondition").requirement_id;
            rejects(() => s.Confirm(preview), "preview results cannot be confirmed manually");
            Observe(13); Observe(14);
            check(s.ResultVisibleDuringRecovery && !s.CanAdvance && !s.AfterEnd, "repeated result previews alone never infer a stop");
            Observe(15, release: yes, post: no); Observe(15, release: yes, post: no);
            check(!s.AfterEnd && s.OverallStatus == unknown, "one withdrawal and a repeated frame cannot end the attempt or trigger correction");
            Observe(16); Observe(17, release: yes);
            check(!s.AfterEnd, "uncertain disengagement interrupts the two-view sequence");
            s.Fail(s.BeginVerification(), "offline"); Observe(18, release: yes);
            check(!s.AfterEnd && s.TimingRecovery, "failed verification also breaks the release sequence");
            var oldScope = s.FrameScope;
            Observe(19, release: yes);
            var inferred = s.History.Single(h => h.event_type == "end_inferred");
            check(s.AfterEnd && !s.CanAdvance && !s.TimingRecovery && s.Result(preview) == null && oldScope != s.FrameScope &&
                inferred.status == unknown && inferred.frame_ids.SequenceEqual(new[] { "frame-18", "frame-19" }) &&
                s.History.All(h => h.event_type != "attempt_ended"), "two visible releases infer a stop without certifying the result or transition");
            var stale = s.BeginVerification();
            rejects(() => ActionVerificationProtocol.CreateRequest(s, stale, Frame(s.FrameScope, 19), null),
                "a release preview cannot double as the result observation");
            s.Fail(stale, "stale"); Observe(20);
            check(!s.CanAdvance && s.NeedsRuleConfirmation, "two static release frames cannot prove execution compliance even with a fresh result");
            s.Confirm(s.DisplayChecks.Single(q => q.category == "error_compliance").requirement_id);
            check(s.CanAdvance, "fresh result and confirmed rules permit progression after inference");
            s.ResumeAttempt(); Observe(21); Observe(22); Observe(23, release: yes); s.RefreshAfterPause(); Observe(24);
            check(!s.TimingRecovery && !s.AfterEnd && !s.CanAdvance, "pause clears widened checks and pending release evidence");
            Observe(25); Observe(26, end: yes, release: no);
            check(s.TimingRecovery && !s.AfterEnd, "visible ongoing work conflicts with an apparent end in recovery");
            Observe(27, end: no, release: yes);
            check(!s.TimingRecovery && !s.AfterEnd && s.Result(preview) == null, "clear ongoing work restores ordinary end monitoring");
            Observe(28); Observe(29); Observe(30, release: yes); s.RetryCurrentAction();
            check(!s.TimingRecovery && s.Phase == ActionCheckPhase.Ready && !s.CanAdvance, "retry isolates recovery data");
            Observe(31); Observe(32); Observe(33, end: yes);
            check(s.AfterEnd && !s.CanAdvance && s.History.Last().event_type == "attempt_ended" &&
                s.History.Any(h => h.attempt_id == s.AttemptId && h.event_type == "initiation_missed"),
                "witnessed end with visible execution can recover a short attempt");
            s.RetryCurrentAction(); Observe(34); Observe(35);
            var shortAttempt = s.BeginVerification();
            ActionVerificationProtocol.CreateRequest(s, shortAttempt, Frame(s.FrameScope, 39),
                new[] { Frame(s.FrameScope, 36), Frame(s.FrameScope, 37), Frame(s.FrameScope, 38) });
            var shortReply = Answer(shortAttempt);
            foreach (var r in shortReply.results)
            {
                string kind = shortAttempt.Checks.Single(q => q.requirement_id == r.requirement_id).category;
                if (kind == "initiation") r.frame_ids = new[] { "frame-36", "frame-37" };
                if (kind == "end") r.frame_ids = new[] { "frame-37", "frame-38" };
                if (kind == "error_compliance") { r.status = no; r.frame_ids = new[] { "frame-36" }; }
            }
            Array.Reverse(shortReply.results);
            s.Accept(shortAttempt, shortReply);
            check(s.AfterEnd && !s.HasLatchedViolation && s.NeedsRuleConfirmation &&
                s.History.Where(h => h.attempt_id == s.AttemptId).Select(h => h.event_type)
                    .SequenceEqual(new[] { "timing_recovery_started", "attempt_started", "attempt_ended" }),
                "directly witnessed boundaries in a single reply exclude preparation and require valid rule evidence");

            s = new ActionRequirementSession(startOnly);
            Observe(1); Observe(2); Observe(3);
            check(s.ResultVisibleDuringRecovery && !s.CanAdvance && s.Phase == ActionCheckPhase.Ready,
                "a result alone cannot bypass a missing initiation");
            var incomplete = s.BeginVerification();
            ActionVerificationProtocol.CreateRequest(s, incomplete, Frame(s.FrameScope, 3.5), new[] { Frame(s.FrameScope, 3) });
            var single = Answer(incomplete);
            single.results[0].status = unknown;
            single.results[1].frame_ids = new[] { incomplete.CurrentFrameId };
            s.Accept(incomplete, single);
            check(s.Phase == ActionCheckPhase.Ready && s.TimingRecovery, "a single activity citation cannot replace the missed start");
            Observe(4, activity: yes);
            check(!s.CanAdvance && s.CheckingResult && s.Result(s.CurrentChecks.Single().requirement_id) == null,
                "start-only recovery also discards the preview");
            Observe(5); check(s.CanAdvance, "start-only actions still use their ordinary result check");

            s = new ActionRequirementSession(endOnly);
            Observe(1); Observe(2); Observe(3, release: yes); Observe(4, release: yes);
            check(!s.AfterEnd && !s.CanAdvance, "end-only requires observed execution before a release can count");
            Observe(5, activity: yes, release: yes); Observe(6, release: yes);
            check(!s.AfterEnd, "a contradictory release in the activity window cannot count toward the inferred end");
            Observe(7, release: yes);
            check(s.AfterEnd && !s.CanAdvance && s.History.Any(h => h.event_type == "execution_observed"), "end-only recovery follows active work");
            Observe(8);
            check(s.ShouldAutoAdvance(true, false), "a verified new result can advance when no execution rules are outstanding");
            s.RetryCurrentAction(); Observe(9); Observe(10); Observe(11);
            s.Confirm(s.DisplayChecks.Single().requirement_id);
            check(s.AfterEnd && !s.TimingRecovery && !s.CanAdvance && s.History.Last().source == "human_confirmation",
                "operator stop remains available but discards the preview");

            var action = both.steps[0].actions[0];
            action.process_reviews = new[] { new ProcessReview { mode = ProcessReview.ViolationOnly, reviewed = true,
                description = "The user is wrapping a different strap around the block.", source = "explicit_instruction",
                source_reference = action.original_text } };
            s = new ActionRequirementSession(both);
            Observe(1); Observe(2); var withEvent = Observe(3, wrongEvent: true);
            check(withEvent.Contains("violation_only_checks") && s.HasLatchedViolation && !s.TimingRecovery &&
                s.Phase == ActionCheckPhase.NeedsCorrection, "direct evidence of a wrong event blocks even when the onset is missed");
            s.RetryCurrentAction(); Observe(4); Observe(5); Observe(6, activity: yes, rule: no);
            check(s.HasLatchedViolation && !s.CanAdvance, "execution evidence also restores ordinary violation detection before a known onset");
        }

        static void CheckViolationOnly(ActionProcedure timed, ActionProcedure untimed, Action<bool, string> check,
            Action<System.Action, string> rejects, Action<System.Action, string> blocks)
        {
            foreach (var plan in new[] { timed, untimed })
            {
                var action = plan.steps[0].actions[0];
                action.process_reviews = new[] { new ProcessReview { mode = ProcessReview.ViolationOnly, reviewed = true,
                    description = "The user is wrapping a different strap around the block.", source = "explicit_instruction",
                    source_reference = action.original_text } };
            }
            var s = new ActionRequirementSession(timed);
            var initial = s.BeginVerification();
            var ready = ActionVerificationProtocol.CreateRequest(s, initial, Frame(s.FrameScope, 1), new[] { Frame(s.FrameScope, 0) });
            check(!ready.Contains("violation_only_checks") && !ready.Contains("violation_observations"),
                "the start check excludes preparation from event monitoring");
            var unclear = Answer(initial); unclear.results[0].status = "unknown";
            s.Accept(initial, unclear);
            check(s.Phase == ActionCheckPhase.Ready && !s.HasLatchedViolation, "unknown initiation leaves the action ready");
            var start = s.BeginVerification();
            ActionVerificationProtocol.CreateRequest(s, start, Frame(s.FrameScope, 2), new[] { Frame(s.FrameScope, 1) });
            s.Accept(start, Answer(start));
            var watch = s.CurrentChecks.Single(q => q.IsViolationOnly);
            check(s.CurrentChecks.Select(q => q.category).SequenceEqual(new[] { "end", "error_compliance", "violation_only" }),
                "end, execution rule and wrong event share one verification");
            blocks(() => s.Confirm(watch.requirement_id), "no manual compliance override for detection-only events");
            ActionVerificationTicket Bind(double now, params double[] earlier)
            {
                var ticket = s.BeginVerification();
                ActionVerificationProtocol.CreateRequest(s, ticket, Frame(s.FrameScope, now),
                    earlier.Select(time => Frame(s.FrameScope, time)).ToArray());
                return ticket;
            }
            ActionVerificationReply Witness(ActionVerificationTicket ticket, params string[] ids)
            {
                var reply = Answer(ticket);
                var end = reply.results.FirstOrDefault(r => ticket.Checks.Any(q => q.requirement_id == r.requirement_id && q.IsTiming));
                if (end != null) end.status = "unknown";
                reply.violation_observations = new[] { new ActionCheckResult { requirement_id = watch.requirement_id,
                    status = ActionRequirementSession.Observed, frame_ids = ids, reason = "A different strap is being wrapped." } };
                return reply;
            }
            foreach (var invalid in new[] { Array.Empty<string>(), new[] { "frame-1" }, new[] { "wrong" },
                new[] { "frame-3", "frame-3" }, new[] { "frame-4", "frame-3" } })
            {
                var ticket = Bind(4, 1, 2, 3);
                s.Accept(ticket, Witness(ticket, invalid));
                check(!s.HasLatchedViolation && s.Phase == ActionCheckPhase.InProgress && s.Result(watch.requirement_id).status == "unknown",
                    "invalid or pre-start citations cannot establish a violation");
            }
            var noReason = Bind(5, 4); var missing = Witness(noReason, "frame-4");
            missing.violation_observations[0].reason = "";
            s.Accept(noReason, missing);
            check(!s.HasLatchedViolation && s.Result(watch.requirement_id).status == "unknown", "observed needs an explanation");
            var seen = Bind(6, 5);
            var witnessed = Witness(seen, "frame-5");
            string envelope = ActionProcedureJson.Serialize(new { status = "completed", provider = "local-test",
                steps = new[] { new { type = "model_output", content = new[] { new { type = "text", text = ActionProcedureJson.Serialize(witnessed) } } } } });
            var decoded = ActionVerificationProtocol.Parse(envelope);
            check(decoded.provider == "local-test" && decoded.violation_observations.Single().requirement_id == watch.requirement_id &&
                decoded.results.Length == seen.Checks.Count(q => !q.IsViolationOnly), "bridge envelope carries timing, ordinary checks and event observations together");
            s.Accept(seen, decoded);
            check(s.Phase == ActionCheckPhase.NeedsCorrection && s.HasLatchedViolation && !s.CanAdvance &&
                s.History.Single(h => h.event_type == "rule_violation").frame_ids.SequenceEqual(new[] { "frame-5" }),
                "unknown end still catches a brief violation in an earlier view");
            s.RefreshAfterPause();
            var log = JArray.Parse(ActionProcedureJson.Serialize(s.History));
            check(s.Result(watch.requirement_id).status == "observed" && log.Any(entry =>
                (string)entry["attempt_id"] == s.AttemptId && (string)entry["requirement_id"] == watch.requirement_id &&
                (string)entry["status"] == "observed" && (string)entry["frame_ids"][0] == "frame-5"),
                "pausing retains the event and its cited frame in the serialized attempt history");
            blocks(s.Advance, "a witnessed breach blocks progression");
            blocks(s.ResumeAttempt, "a witnessed breach cannot be undone by Still working");
            var firstAttempt = s.AttemptId;
            s.RetryCurrentAction(); s.Confirm(s.CurrentChecks.Single().requirement_id);
            check(!s.Accept(seen, witnessed) && !s.HasLatchedViolation && s.AttemptId != firstAttempt &&
                s.History.Any(h => h.attempt_id == firstAttempt && h.event_type == "rule_violation"),
                "a retry retains evidence without accepting a stale observation");
            var ended = Bind(10, 8, 9); var late = Witness(ended, "frame-10");
            late.results[0].status = "satisfied"; late.results[0].frame_ids = new[] { "frame-8", "frame-9" };
            late.results[1].frame_ids = new[] { "frame-8", "frame-9" };
            s.Accept(ended, late);
            check(s.AfterEnd && !s.HasLatchedViolation && !s.NeedsRuleConfirmation && s.Result(watch.requirement_id).status == "unknown" &&
                s.CurrentChecks.Single().category == "postcondition", "a sample after the observed end cannot establish an execution error");
            var post = Bind(11); s.Accept(post, Answer(post));
            check(s.CanAdvance, "unknown event status does not block an independently verified result");

            s = new ActionRequirementSession(untimed);
            var good = Bind(1); var incomplete = Answer(good); incomplete.results.Single().status = "unknown";
            s.Accept(good, incomplete);
            check(!s.CanAdvance && s.Result(watch.requirement_id).status == "unknown", "an omitted event is unknown and cannot certify a missing result");
            good = Bind(2);
            var unresolved = Witness(good); unresolved.violation_observations[0].status = "unknown";
            unresolved.violation_observations[0].reason = "The interaction is hidden.";
            s.Accept(good, unresolved);
            check(s.CanAdvance && s.Result(watch.requirement_id).status == "unknown" && !s.NeedsRuleConfirmation,
                "a hidden interaction remains unknown without becoming a mandatory approval");
            var pending = Bind(3);
            check(s.PendingViolationCheck && !s.CanAdvance, "Next cannot discard a pending observation");
            var wrongGroup = Witness(pending, "frame-3");
            wrongGroup.results = wrongGroup.results.Concat(wrongGroup.violation_observations).ToArray();
            rejects(() => s.Accept(pending, wrongGroup), "a violation ID cannot be submitted as a completion verdict");
            s.Accept(pending, Witness(pending, "frame-3"));
            check(!s.CanAdvance && s.Phase == ActionCheckPhase.NeedsCorrection && s.CurrentChecks.Length == 0,
                "a witnessed violation blocks a simultaneous good result without timing cues");
            var oldScope = s.FrameScope;
            s.RetryCurrentAction();
            var retry = s.BeginVerification();
            rejects(() => ActionVerificationProtocol.CreateRequest(s, retry, Frame(oldScope, 5), null),
                "untimed violation monitoring rejects a prior attempt's entire window");
            s.Fail(retry, "old frame");
            var manual = untimed.steps[0].actions[0];
            manual.postconditions = Array.Empty<ActionRequirement>(); manual.manual_completion_required = true;
            s = new ActionRequirementSession(untimed);
            var only = Bind(1);
            var schema = JObject.Parse(ActionProcedureJson.ReplySchema(only));
            check((int)schema["properties"]["results"]["maxItems"] == 0 && only.Checks.Single().IsViolationOnly,
                "a monitoring-only request explicitly allows no ordinary results");
            blocks(s.ConfirmActionCompletion, "manual completion waits for an outstanding event observation");
            s.Accept(only, Answer(only));
            check(!s.CanAdvance, "manual completion remains necessary regardless of event observations");
            s.ConfirmActionCompletion();
            check(s.CanAdvance, "operator completion remains available for a manual action without a witnessed violation");
        }

        static void CheckTimingFallbacks(ActionProcedure both, ActionProcedure startOnly, ActionProcedure endOnly,
            Action<bool, string> check, Action<System.Action, string> rejects, Action<System.Action, string> blocks)
        {
            var starting = startOnly.steps[0].actions[0];
            starting.applicability_condition = "The action is needed.";
            starting.preconditions = new[] { new ActionRequirement { requirement_id = "A3__initiation", condition = "The block is visible.",
                source = "explicit_instruction", source_reference = starting.original_text } };
            var s = new ActionRequirementSession(startOnly);
            s.ConfirmApplicability(false);
            check(s.CanAdvance && s.CurrentChecks.Length == 0, "an inapplicable Action bypasses timing");
            s.RetryCurrentAction(); s.ConfirmApplicability(true);
            check(s.Phase == ActionCheckPhase.Preconditions, "timing cannot bypass preparation");
            s.Confirm("A3__initiation");
            check(s.Phase == ActionCheckPhase.Ready && s.CurrentChecks.Single().requirement_id != "A3__initiation",
                "generated timing IDs avoid existing check IDs");
            var pending = s.BeginVerification();
            s.Confirm(s.CurrentChecks.Single().requirement_id);
            check(!s.Accept(pending, Answer(pending)) && s.Phase == ActionCheckPhase.InProgress &&
                s.CurrentChecks.Single().category == "postcondition" && !s.CanAdvance,
                "human onset invalidates an in-flight result and initiation-only proceeds to ordinary verification");
            s.Confirm(s.CurrentChecks.Single().requirement_id);
            check(s.CanAdvance && s.History.Any(h => h.event_type == "attempt_started" && h.source == "human_confirmation"),
                "a missed start can be recorded explicitly without claiming visual evidence");

            var manual = endOnly.steps[0].actions[0];
            manual.manual_completion_required = true; manual.postconditions = Array.Empty<ActionRequirement>();
            s = new ActionRequirementSession(endOnly);
            check(s.Phase == ActionCheckPhase.InProgress && s.CurrentChecks.Single().category == "end",
                "end-only monitors the interaction without claiming an observed start");
            blocks(s.ConfirmActionCompletion, "manual completion cannot bypass timing");
            var endTicket = s.BeginVerification();
            ActionVerificationProtocol.CreateRequest(s, endTicket, Frame(s.FrameScope, 2), new[] { Frame(s.FrameScope, 1) });
            check(endTicket.RecentFrameIds.Length == 2, "timing alone uses a multi-frame request without execution rules");
            s.Accept(endTicket, Answer(endTicket));
            check(!s.CanAdvance && s.CurrentChecks.Length == 0 && s.CheckingResult, "an observed stop does not certify a manual Action");
            s.ConfirmActionCompletion();
            check(s.CanAdvance && !s.History.Any(h => h.event_type == "attempt_started"), "manual completion stays explicit for end-only actions");

            s = new ActionRequirementSession(both);
            s.Confirm(s.CurrentChecks.Single().requirement_id);
            string attempt = s.AttemptId;
            var end = s.CurrentChecks.Single(q => q.IsTiming).requirement_id;
            var rule = s.CurrentChecks.Single(q => !q.IsTiming).requirement_id;
            s.Confirm(end);
            s.Confirm(s.CurrentChecks.Single().requirement_id);
            check(!s.CanAdvance && s.CanResumeAttempt, "operator stop and good result cannot bypass unobserved execution rules");
            var oldScope = s.FrameScope;
            pending = s.BeginVerification(); s.ResumeAttempt();
            check(s.AttemptId == attempt && s.FrameScope != oldScope && !s.Accept(pending, Answer(pending)) &&
                s.Phase == ActionCheckPhase.InProgress && !s.CanAdvance && s.Result(end) == null,
                "Still working resumes the same attempt and discards stale end and result evidence");
            var beforePause = s.FrameScope;
            s.RefreshAfterPause();
            var ticket = s.BeginVerification();
            rejects(() => ActionVerificationProtocol.CreateRequest(s, ticket, Frame(beforePause, 4), new[] { Frame(beforePause, 3) }),
                "a whole stale window is rejected after pause");
            ActionVerificationProtocol.CreateRequest(s, ticket, Frame(s.FrameScope, 5), new[] { Frame(s.FrameScope, 3), Frame(s.FrameScope, 4) });
            var after = Answer(ticket);
            after.results[0].frame_ids = new[] { "frame-3", "frame-4" };
            after.results[1].status = "not_satisfied"; after.results[1].frame_ids = new[] { "frame-5" };
            Array.Reverse(after.results);
            s.Accept(ticket, after);
            check(!s.HasLatchedViolation && s.Result(rule).status == "unknown" && s.AfterEnd,
                "only evidence during execution may latch a violation regardless of reply order");
            s.Confirm(rule); s.Confirm(s.CurrentChecks.Single().requirement_id);
            check(s.CanAdvance, "the operator can resolve an unknown frozen rule");

            s.RetryCurrentAction();
            check(s.AttemptId != attempt && s.History.Any(h => h.attempt_id == attempt && h.event_type == "attempt_resumed") &&
                !s.CanAdvance && !s.IsHumanConfirmed(rule), "retry preserves history but separates evidence and confirmations");
            s.Confirm(s.CurrentChecks.Single().requirement_id);
            ticket = s.BeginVerification();
            ActionVerificationProtocol.CreateRequest(s, ticket, Frame(s.FrameScope, 7), new[] { Frame(s.FrameScope, 6) });
            var violation = Answer(ticket);
            violation.results[1].status = "not_satisfied"; violation.results[1].frame_ids = new[] { "frame-6" };
            s.Accept(ticket, violation);
            check(s.HasLatchedViolation && s.Phase == ActionCheckPhase.NeedsCorrection && !s.CanAdvance && !s.CanResumeAttempt,
                "an observed violation wins over a simultaneous end");
            blocks(s.ResumeAttempt, "resuming cannot erase a recorded violation");
            blocks(() => s.Confirm(rule), "confirming a failed execution rule cannot override the violation");
        }

        static void CheckSplitVerification(string directory, Action<bool, string> check, Action<System.Action, string> rejects)
        {
            var timer = new HomeCare.Procedures.VerificationPollingSchedule();
            timer.Start(0, 1);
            check(timer.TakeWhenFree(1, 1, false) && !timer.TakeWhenFree(2, 1, true) && !timer.TakeWhenFree(3, 1, true) &&
                timer.TakeWhenFree(4, 1, false) && !timer.TakeWhenFree(4.01, 1, false), "overrun dispatches fresh at 4s without a backlog");
            ActionRequirementSession Start(bool events = false, bool rules = true)
            {
                var plan = RuleSession(directory).Procedure;
                var a = plan.steps.SelectMany(s => s.actions).Single(a => a.action_id == "A3");
                a.dependencies = Array.Empty<string>();
                a.postconditions[0].vqa_question = "Is the yellow strap around the block?";
                a.postconditions[0].vqa_reviewed = true;
                if (!rules) a.error_criteria = Array.Empty<ActionErrorCriterion>();
                if (events) a.process_reviews = new[] { new ProcessReview { mode = ProcessReview.ViolationOnly, reviewed = true,
                    source = "explicit_instruction", source_reference = a.original_text, description = "A different strap is being wrapped.",
                    vqa_question = "Is a different strap being wrapped?", vqa_reviewed = true } };
                plan.steps = new[] { new ActionStep { step_id = "S1", step_name = "Verify", actions = new[] { a } } };
                return new ActionRequirementSession(plan, true);
            }
            ActionVerificationTicket Static(ActionRequirementSession s, double now)
            {
                var ticket = s.BeginVerification(ActionVerificationMode.AtomicVQA, VerificationLane.Static);
                var packet = JObject.Parse(ActionVerificationProtocol.CreateRequest(s, ticket, Frame(s.FrameScope, now), null));
                check(ticket.Checks.All(q => q.category == "postcondition") && packet["input"].Count(x => (string)x["type"] == "image") == 1 &&
                    packet.ToString().Contains("Is the yellow strap") && !packet.ToString().Contains("error_assistance"), "only result, latest RGB and approved question");
                return ticket;
            }
            ActionVerificationTicket Temporal(ActionRequirementSession s, params double[] times)
            {
                var ticket = s.BeginVerification(ActionVerificationMode.AtomicVQA, VerificationLane.Temporal);
                var samples = times.Select(t => Frame(s.FrameScope, t, "roi-" + t)).ToArray();
                foreach (var f in samples) f.VisibleHands = "both";
                var packet = JObject.Parse(ActionVerificationProtocol.CreateRequest(s, ticket, samples.Last(), samples));
                var info = JObject.Parse((string)packet["input"][0]["text"]);
                check(info["current_frame"] == null && (string)info["verification_scope"] == "hand_roi_sequence" &&
                    ticket.Checks.All(q => q.UsesRecentFrames) && packet["input"].Count(x => (string)x["type"] == "image") == times.Length &&
                    ((string)packet["system_instruction"]).Contains("crop"), "hand-only window without a duplicate full image");
                return ticket;
            }
            var s = Start();
            var one = Static(s, 1);
            var pair = Temporal(s, .5, 1.5);
            bool blocked = false;
            try { s.BeginVerification(ActionVerificationMode.Condition, VerificationLane.Temporal); }
            catch (InvalidOperationException) { blocked = true; }
            check(blocked && s.Busy && s.StaticBusy && s.TemporalBusy, "two disjoint requests at most");
            check(s.Accept(one, Answer(one)) && !s.CanAdvance && s.NeedsTemporalDrain, "positive static result waits for active process");
            var wrong = Answer(pair);
            wrong.results[0].status = ActionRequirementSession.No;
            check(s.Accept(pair, wrong) && s.HasLatchedViolation && !s.CanAdvance, "late rule breach vetoes completion");
            s.RetryCurrentAction();
            pair = Temporal(s, 4, 4.5);
            one = Static(s, 5);
            check(s.Accept(pair, Answer(pair)) && s.StaticBusy && !s.CanAdvance, "early process result leaves static pending");
            s.Accept(one, Answer(one));
            check(!s.CanAdvance && s.NeedsTemporalDrain, "process coverage must reach the result");
            pair = Temporal(s, 5, 5.5);
            s.Fail(pair, "offline");
            check(!s.CanAdvance && s.TemporalThrough == 4.5 && s.Result(one.Checks[0].requirement_id).status == ActionRequirementSession.Yes,
                "failed process leaves cursor and independent result intact");
            pair = Temporal(s, 5, 5.5);
            check(s.Accept(pair, Answer(pair)) && s.CanAdvance, "retry finishes required coverage");
            s.ExpireStaticCandidate(11);
            check(!s.CanAdvance && !s.CandidateTime.HasValue, "stale static confirmation expires");
            pair = Temporal(s, 11, 12);
            one = Static(s, 12);
            s.RefreshAfterPause();
            check(!s.Accept(one, Answer(one)) && !s.Accept(pair, Answer(pair)) && !s.Busy, "pause revokes both tickets");
            s = Start(true, false);
            one = Static(s, 2);
            pair = Temporal(s, .5, 1, 1.5, 2);
            var observed = Answer(pair);
            observed.violation_observations = new[] { new ActionCheckResult { requirement_id = pair.Checks.Single().requirement_id,
                status = ActionRequirementSession.Observed, reason = "Other strap", frame_ids = new[] { pair.RecentFrameIds[1] } } };
            check(s.Accept(pair, observed) && !s.Accept(one, Answer(one)) && s.HasLatchedViolation && !s.Busy,
                "process event invalidates slower static reply");
            s = Start(true, false);
            one = Static(s, 3);
            s.Accept(one, Answer(one));
            check(!s.CanAdvance, "event-only action waits for final window");
            pair = Temporal(s, 3);
            check(s.Accept(pair, Answer(pair)) && s.CanAdvance && s.Result(pair.Checks.Single().requirement_id) == null,
                "an empty event reply closes the window without recording a verdict");
            s = Start(true, false);
            one = Static(s, 3);
            s.Accept(one, Answer(one));
            pair = Temporal(s, 3);
            var absent = Answer(pair);
            absent.violation_observations = new[] { new ActionCheckResult { requirement_id = pair.Checks.Single().requirement_id,
                status = ActionRequirementSession.NotObserved, reason = "Visible interaction", frame_ids = pair.RecentFrameIds } };
            check(s.Accept(pair, absent) && s.CanAdvance, "partial final event window is checked");
            s = Start();
            one = Static(s, 2);
            s.Accept(one, Answer(one));
            s.MissingHandWindow(2.5);
            check(!s.CanAdvance && !s.NeedsTemporalDrain, "missing hands cannot certify an execution rule");
            var bad = s.BeginVerification(ActionVerificationMode.Condition, VerificationLane.Temporal);
            rejects(() => ActionVerificationProtocol.CreateRequest(s, bad, Frame(s.FrameScope, 3), null), "no RGB fallback for process");
            s.Fail(bad, "no image");
            s = Start(false, false);
            one = Static(s, 1);
            check(s.Accept(one, Answer(one)) && s.CanAdvance && !s.HasTemporalChecks, "static-only action has no temporal wait");

            // The Flash-Lite backend can have three scene images and two disjoint hand windows in flight.
            ActionRequirementSession Cloud(bool events = false, bool rules = true)
            {
                var session = Start(events, rules);
                session.ConfigureInference(true);
                return session;
            }

            void RejectFull(VerificationLane lane)
            {
                bool full = false;
                try { s.BeginVerification(ActionVerificationMode.Condition, lane); }
                catch (InvalidOperationException) { full = true; }
                check(full, "bounded admission rejects overflow on " + lane);
            }

            s = Cloud();
            var old = Static(s, 1);
            var middle = Static(s, 2);
            var newest = Static(s, 3);
            var early = Temporal(s, .5, 1, 1.5, 2);
            var late = Temporal(s, 2.5, 3, 3.5, 4);
            check(s.StateFull && s.ProcessFull && s.ReservedThrough == 4, "3 + 2 outstanding requests");
            RejectFull(VerificationLane.Static);
            RejectFull(VerificationLane.Temporal);
            var notDone = Answer(middle);
            notDone.results[0].status = ActionRequirementSession.No;
            check(s.Accept(middle, notDone) && !s.Accept(old, Answer(old)) && !s.StateFull &&
                s.LastResultTime == 2 && s.Result(middle.Checks[0].requirement_id).status == ActionRequirementSession.No,
                "a slower, older state image cannot overwrite an accepted observation");
            s.Accept(newest, Answer(newest));
            s.Fail(old, "late failure");
            check(s.CandidateTime == 3 && !s.CanAdvance && s.WaitingForProcess, "stale failure cannot revoke the result");
            check(s.Accept(late, Answer(late)) && !s.CanAdvance && double.IsNegativeInfinity(s.TemporalThrough),
                "a newer process interval cannot close an earlier gap");
            var earlierViolation = Answer(early);
            earlierViolation.results[0].status = ActionRequirementSession.No;
            check(s.Accept(early, earlierViolation) && s.HasLatchedViolation && !s.CanAdvance && !s.Busy,
                "late breach overrides a newer compliant observation");

            s = Cloud();
            early = Temporal(s, .5, 1);
            late = Temporal(s, 1.5, 2);
            check(s.Accept(late, Answer(late)) && !s.ProcessFull && s.ReservedThrough == 2 &&
                double.IsNegativeInfinity(s.TemporalThrough), "out-of-order completion frees a slot without releasing the gap");
            var thirdWindow = Temporal(s, 2.5, 3);
            s.Accept(thirdWindow, Answer(thirdWindow));
            check(s.ReservedThrough == 3 && s.TemporalBusy, "completed suffix is coalesced behind the oldest window");
            s.Accept(early, Answer(early));
            check(s.TemporalThrough == 3 && !s.TemporalBusy && !s.PendingViolationCheck, "coverage includes the entire answered suffix");

            s = Cloud(true, false);
            var candidate = Static(s, 3);
            early = Temporal(s, .5, 1, 1.5, 2);
            late = Temporal(s, 2.5, 3, 3.5, 4);
            s.Accept(candidate, Answer(candidate));
            ActionVerificationReply EventReply(ActionVerificationTicket t, string value)
            {
                var reply = Answer(t);
                reply.violation_observations = new[] { new ActionCheckResult { requirement_id = t.Checks.Single().requirement_id,
                    status = value, frame_ids = new[] { t.RecentFrameIds[0] }, reason = "Sampled hand interaction." } };
                return reply;
            }
            s.Accept(late, EventReply(late, ActionRequirementSession.NotObserved));
            check(s.Accept(early, EventReply(early, ActionRequirementSession.Observed)) && s.HasLatchedViolation && !s.CanAdvance,
                "late violation-only observation is never erased by a more recent clean interval");

            s = Cloud(true, true);
            early = Temporal(s, .5, 1);
            late = Temporal(s, 1.5, 2);
            var firstBreach = Answer(late);
            firstBreach.results[0].status = ActionRequirementSession.No;
            check(s.Accept(late, firstBreach) && s.HasLatchedViolation && s.TemporalBusy && !s.CanAdvance,
                "a first breach blocks immediately while preserving other hand observations");
            var secondBreach = Answer(early);
            secondBreach.violation_observations = new[] { new ActionCheckResult {
                requirement_id = early.Checks.Single(q => q.IsViolationOnly).requirement_id,
                status = ActionRequirementSession.Observed, reason = "Different strap.", frame_ids = early.RecentFrameIds } };
            check(s.Accept(early, secondBreach) && s.AssistanceChecks.Length == 2 && !s.Busy && !s.CanAdvance,
                "distinct violations survive out-of-order results");
            s = Cloud();
            early = Temporal(s, .5, 1);
            var duplicate = s.BeginVerification(ActionVerificationMode.Condition, VerificationLane.Temporal);
            var overlap = Frame(s.FrameScope, 1);
            overlap.VisibleHands = "both";
            rejects(() => ActionVerificationProtocol.CreateRequest(s, duplicate, overlap, new[] { overlap }), "cannot reuse reserved crops");
            s.Fail(duplicate, "overlap");
            late = Temporal(s, 1.5, 2);
            candidate = Static(s, 2);
            s.Accept(candidate, Answer(candidate));
            s.Accept(late, Answer(late));
            s.Fail(early, "transport failure");
            check(!s.CanAdvance && !s.ProcessFull && s.RetryWindow.Length == 2 && s.ReservedThrough == 2,
                "failed earlier window retains its samples for retry");
            ActionVerificationTicket RetryWindow()
            {
                var images = s.RetryWindow;
                var retry = s.BeginVerification(ActionVerificationMode.AtomicVQA, VerificationLane.Temporal);
                ActionVerificationProtocol.CreateRequest(s, retry, images.Last(), images);
                return retry;
            }
            var retry = RetryWindow();
            var invalid = Answer(retry);
            invalid.results[0].frame_ids = new[] { "unsubmitted-frame" };
            check(s.Accept(retry, invalid) && !s.CanAdvance && s.RetryWindow != null,
                "a verdict with invalid evidence cannot advance the reservation cursor");
            retry = RetryWindow();
            check(s.Accept(retry, Answer(retry)) && s.CanAdvance && s.TemporalThrough == 2 && s.RetryWindow == null,
                "retry closes the gap without losing the completed later window");

            s = Cloud(false, false);
            old = Static(s, 1);
            newest = Static(s, 2);
            check(s.Accept(old, Answer(old)) && s.CanAdvance && !s.Busy && !s.Accept(newest, Answer(newest)),
                "once all required checks pass, redundant scene calls are retired");
            s = Cloud();
            one = Static(s, 1);
            early = Temporal(s, .5, 1);
            late = Temporal(s, 1.5, 2);
            s.RetryCurrentAction();
            check(!s.Accept(early, Answer(early)) && !s.Accept(late, Answer(late)) && !s.Accept(one, Answer(one)) &&
                !s.Busy && s.RetryWindow == null && double.IsNegativeInfinity(s.ReservedThrough), "retry clears all pending requests and windows");
            early = Temporal(s, .5, 1);
            s.Fail(early, "network");
            s.RefreshAfterPause();
            check(!s.Busy && s.RetryWindow == null && !s.PendingViolationCheck, "pause clears retained crops");
            s = Cloud();
            var unclearPost = Static(s, 1);
            var obsoleteState = Static(s, 2);
            var otherState = Static(s, 3);
            var pendingProcess = Temporal(s, 1, 2);
            var unclearReply = Answer(unclearPost);
            unclearReply.results[0].status = ActionRequirementSession.Unknown;
            unclearReply.results[0].reason = "The target is occluded.";
            check(s.Accept(unclearPost, unclearReply, receivedAt: 4) &&
                !s.IsCurrent(obsoleteState) && !s.IsCurrent(otherState) && s.IsCurrent(pendingProcess),
                "accepted Unknown retires redundant state replies while retaining the process window");
            check(!s.Accept(otherState, Answer(otherState), receivedAt: 4.1) &&
                s.Result(unclearPost.Checks[0].requirement_id).status == ActionRequirementSession.Unknown &&
                !s.CanCapturePostconditions(4.99) && s.CanCapturePostconditions(5),
                "only images captured at least one second after Unknown may be used for a recheck");
            var premature = s.BeginVerification(ActionVerificationMode.Condition, VerificationLane.Static);
            rejects(() => ActionVerificationProtocol.CreateRequest(s, premature, Frame(s.FrameScope, 4.9), null),
                "a previously captured frame cannot bypass the recheck delay");
            s.Fail(premature, "early frame");
            check(s.Accept(pendingProcess, Answer(pendingProcess), receivedAt: 4.5),
                "process verification continues while state verification is delayed");
            var freshPost = Static(s, 5);
            check(s.Accept(freshPost, Answer(freshPost), receivedAt: 6) &&
                s.Result(freshPost.Checks[0].requirement_id).status == ActionRequirementSession.Yes,
                "a fresh postcondition result can replace Unknown after the delay");
            s.RetryCurrentAction();
            check(s.CanCapturePostconditions(0), "a new attempt has no inherited postcondition delay");

            s = Cloud(true, true);
            var window = Temporal(s, .5, 1);
            var schema = JObject.Parse(ActionProcedureJson.ReplySchema(window))["properties"];
            check(!schema["results"].ToString().Contains("\"unknown\"") &&
                !schema["violation_observations"].ToString().Contains("\"unknown\"") &&
                schema.Count() == 7, "process schema contains only request context and the verdict arrays");
            var noEvidence = Answer(window);
            noEvidence.results[0].status = ActionRequirementSession.Unknown;
            rejects(() => s.Accept(window, noEvidence), "execution rules reject an inline Unknown");
            noEvidence.results = Array.Empty<ActionCheckResult>();
            noEvidence.violation_observations = new[] { new ActionCheckResult {
                requirement_id = window.Checks.Single(q => q.IsViolationOnly).requirement_id,
                reason = "The target is hidden.", status = ActionRequirementSession.Unknown } };
            rejects(() => s.Accept(window, noEvidence), "violation-only checks reject an inline Unknown");
            noEvidence.violation_observations = Array.Empty<ActionCheckResult>();
            var missingGroup = JObject.FromObject(noEvidence);
            missingGroup.Remove("violation_observations");
            string incompleteEnvelope = ActionProcedureJson.Serialize(new { status = "completed",
                steps = new[] { new { type = "model_output", content = new[] { new { type = "text", text = missingGroup.ToString() } } } } });
            rejects(() => ActionVerificationProtocol.Parse(incompleteEnvelope, window), "an absent event array is a malformed response");
            var visibleResult = Static(s, 1);
            s.Accept(visibleResult, Answer(visibleResult));
            check(s.Accept(window, noEvidence) && s.TemporalThrough == 1 && s.RetryWindow == null &&
                window.Checks.All(q => s.Result(q.requirement_id) == null) && !s.HasLatchedViolation && !s.CanAdvance,
                "omitted verdicts close the window without certifying a required compliance rule");
            window = Temporal(s, 1.5, 2);
            var partial = Answer(window);
            partial.results = Array.Empty<ActionCheckResult>();
            string violationId = window.Checks.Single(q => q.IsViolationOnly).requirement_id;
            partial.violation_observations = new[] { new ActionCheckResult { requirement_id = violationId,
                reason = "The user wrapped a different strap.", status = ActionRequirementSession.Observed, frame_ids = new[] { window.RecentFrameIds[0] } } };
            check(s.Accept(window, partial) && s.Result(violationId)?.status == ActionRequirementSession.Observed &&
                window.Checks.Where(q => !q.IsViolationOnly).All(q => s.Result(q.requirement_id) == null) && s.HasLatchedViolation && !s.CanAdvance,
                "a witnessed violation still blocks progression when another rule has no verdict");

            ActionRequirementSession ReviewedBoundary(bool bounded = true, bool reviewed = true)
            {
                var plan = Start().Procedure;
                plan.steps[0].actions[0].ReviewCompletionBoundary(reviewed);
                var session = new ActionRequirementSession(plan, true);
                session.ConfigureInference(bounded);
                return session;
            }

            s = ReviewedBoundary();
            early = Temporal(s, 1, 2, 3);
            late = Temporal(s, 3.5, 4);
            candidate = Static(s, 3);
            var unusedState = Static(s, 4);
            check(s.Accept(candidate, Answer(candidate)) && s.TryLimitProcessToCompletion(3, 1) &&
                s.IsCurrent(early) && !s.IsCurrent(late) && !s.IsCurrent(unusedState) && !s.ShouldAutoAdvance(true, false),
                "reviewed end retires only process windows wholly after the successful image");
            check(s.Accept(early, Answer(early)) && s.ShouldAutoAdvance(true, false) && !s.ShouldAutoAdvance(false, false),
                "automatic progression follows the last relevant window");
            var obsoleteBreach = Answer(late);
            obsoleteBreach.results[0].status = ActionRequirementSession.No;
            check(!s.Accept(late, obsoleteBreach) && !s.HasLatchedViolation, "retired window cannot affect progression");
            s.Advance();
            check(s.Completed && !s.CompletionCutoff.HasValue, "the completion boundary is cleared on advance");

            s = ReviewedBoundary();
            early = Temporal(s, 1, 2.5);
            late = Temporal(s, 3.5, 4);
            candidate = Static(s, 3);
            s.Accept(candidate, Answer(candidate));
            check(s.TryLimitProcessToCompletion(2.5, 1) && s.IsCurrent(early) && !s.IsCurrent(late),
                "completion waits for the last actual pre-boundary sample even if it is earlier than the state image");
            var earlyBreach = Answer(early);
            earlyBreach.results[0].status = ActionRequirementSession.No;
            check(s.Accept(early, earlyBreach) && !s.ShouldAutoAdvance(true, false) && s.HasLatchedViolation,
                "a relevant violation still blocks automatic progression");

            s = ReviewedBoundary();
            early = Temporal(s, 1, 2);
            late = Temporal(s, 2.5, 3, 3.5);
            candidate = Static(s, 3);
            s.Accept(candidate, Answer(candidate));
            check(s.TryLimitProcessToCompletion(3, 1) && s.IsCurrent(late), "a window crossing the boundary stays active");
            s.Accept(early, Answer(early));
            var lateEvidence = Answer(late);
            lateEvidence.results[0].frame_ids = new[] { late.RecentFrameIds.Last() };
            check(s.Accept(late, lateEvidence) && !s.ShouldAutoAdvance(true, false),
                "evidence solely after the boundary cannot pass an execution rule");
            late = RetryWindow();
            var beforeEnd = Answer(late);
            beforeEnd.results[0].frame_ids = late.RecentFrameIds.Take(2).ToArray();
            check(s.Accept(late, beforeEnd) && s.ShouldAutoAdvance(true, false), "a retried crossing window can verify earlier evidence");

            s = ReviewedBoundary(bounded: false);
            early = Temporal(s, 1, 2.5);
            candidate = Static(s, 3);
            s.Accept(candidate, Answer(candidate));
            check(s.TryLimitProcessToCompletion(2.5, 1) && s.Accept(early, Answer(early)) &&
                s.ShouldAutoAdvance(true, false), "the local single-request stream uses the same evidence boundary");

            s = ReviewedBoundary(reviewed: false);
            early = Temporal(s, 1, 2);
            late = Temporal(s, 3.5, 4);
            candidate = Static(s, 3);
            s.Accept(candidate, Answer(candidate));
            check(!s.TryLimitProcessToCompletion(2, 1) && s.IsCurrent(late) && !s.ShouldAutoAdvance(true, false),
                "a passing outcome alone does not establish an end");
            s = ReviewedBoundary();
            early = Temporal(s, .5, 1);
            candidate = Static(s, 3);
            s.Accept(candidate, Answer(candidate));
            check(!s.TryLimitProcessToCompletion(1, 1), "tracking gap near completion keeps conservative monitoring");
            s = ReviewedBoundary();
            early = Temporal(s, 1, 2.5);
            late = Temporal(s, 3.5, 4);
            s.Accept(late, Answer(late));
            candidate = Static(s, 3);
            s.Accept(candidate, Answer(candidate));
            check(!s.TryLimitProcessToCompletion(2.5, 1) && !s.CanAdvance,
                "do not retroactively close a window that already influenced the process result");

            var reviewedPlan = ReviewedBoundary().Procedure;
            var reviewedAction = reviewedPlan.steps[0].actions[0];
            check(reviewedAction.HasReviewedCompletionBoundary(), "completion review round-trips with the care plan");
            reviewedAction.postconditions[0].condition += " Revised.";
            check(!reviewedAction.HasReviewedCompletionBoundary(), "editing the completion criterion revokes its boundary review");
            var clipBuffer = new ActionFrameWindow();
            clipBuffer.Reset("cutoff");
            foreach (double time in new[] { 1, 2, 3, 4, 5 }) clipBuffer.Add(Frame("cutoff", time));
            check(clipBuffer.LatestAtOrBefore(3.5) == 3 &&
                clipBuffer.Unchecked(5, 1, out _, 3.5).Select(f => f.CapturedAtRealtime).SequenceEqual(new[] { 2.0, 3.0 }),
                "the final request only selects samples inside the completion boundary");

            var preparation = Start(false, false).Procedure;
            var prep = preparation.steps[0].actions[0];
            prep.preconditions = prep.postconditions;
            prep.postconditions = Array.Empty<ActionRequirement>();
            prep.manual_completion_required = true;
            s = new ActionRequirementSession(preparation, true);
            s.ConfigureInference(true);
            ActionVerificationTicket Prepare(double at)
            {
                var t = s.BeginVerification();
                ActionVerificationProtocol.CreateRequest(s, t, Frame(s.FrameScope, at), null);
                return t;
            }
            old = Prepare(1);
            middle = Prepare(2);
            newest = Prepare(3);
            RejectFull(VerificationLane.Combined);
            check(s.Accept(middle, Answer(middle)) && !s.ParallelPreparation && !s.Busy &&
                !s.Accept(old, Answer(old)) && !s.Accept(newest, Answer(newest)), "preparation transition retires unfinished scene requests");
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
            results = t.Checks.Where(q => !q.IsViolationOnly).Select(q => new ActionCheckResult { requirement_id = q.requirement_id, status = ActionRequirementSession.Yes,
                reason = "Observed in the supplied test image(s).", frame_ids = q.UsesRecentFrames ? t.RecentFrameIds : new[] { t.CurrentFrameId } }).ToArray() };
    }
}
