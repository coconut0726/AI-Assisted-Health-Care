using System;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace HomeCare.Procedures.Actions
{
    public static class ActionVerificationProtocol
    {
        public static string CreateRequest(ActionRequirementSession session, ActionVerificationTicket ticket,
            byte[] jpeg, string capturedAtUtc, string model = "project-backend")
        {
            if (session == null || ticket == null) throw new ArgumentException("A session and ticket are required.");
            return CreateRequest(session, ticket, new ActionObservationFrame { FrameId = "current", ScopeId = ticket.FrameScope,
                Jpeg = jpeg, CapturedAtUtc = capturedAtUtc }, Array.Empty<ActionObservationFrame>(), model);
        }

        public static string CreateRequest(ActionRequirementSession session, ActionVerificationTicket ticket,
            ActionObservationFrame current, ActionObservationFrame[] recentFrames, string model = "project-backend")
        {
            if (session == null || ticket == null || current == null) throw new ArgumentException("A session, ticket and camera image are required.");
            if (ticket.Revision != session.Revision || ticket.ActionId != session.CurrentAction.action_id || ticket.Phase != session.Phase.ToString() ||
                ticket.AttemptId != session.AttemptId || ticket.FrameScope != session.FrameScope)
                throw new ArgumentException("The capture belongs to an obsolete action or phase.");
            bool temporal = ticket.Lane == VerificationLane.Temporal;
            if (ticket.Checks.Any(q => q.category == "postcondition") && !session.CanCapturePostconditions(current.CapturedAtRealtime))
                throw new ArgumentException("Wait for a new frame after the postcondition recheck interval.");
            var a = session.CurrentAction;
            ValidateFrame(current);
            if (current.ScopeId == null || !current.ScopeId.StartsWith(session.RunId + "/" + ticket.ActionId + "/", StringComparison.Ordinal) ||
                ((ticket.Lane != VerificationLane.Combined || session.UsesTiming || session.HasViolationChecks) && current.ScopeId != ticket.FrameScope))
                throw new ArgumentException("The current image belongs to another Action/run.");
            if (current.CapturedAtRealtime < session.ObserveFrom || (!temporal && session.CheckingResult && current.CapturedAtRealtime <= session.LastResultTime))
                throw new ArgumentException("A fresh observation is required for this attempt.");
            if (ticket.Lane == VerificationLane.Static && (current.VisibleHands != null || recentFrames?.Length > 0))
                throw new ArgumentException("Static verification requires one scene image.");
            bool hasTiming = ticket.Checks.Any(q => q.IsTiming);
            var events = ticket.Checks.Where(q => q.IsViolationOnly).ToArray();
            bool useWindow = ticket.Checks.Any(q => q.UsesRecentFrames);
            var window = Array.Empty<ActionObservationFrame>();
            if (useWindow)
            {
                var candidates = (recentFrames ?? Array.Empty<ActionObservationFrame>()).Concat(new[] { current }).ToArray();
                foreach (var f in candidates)
                {
                    ValidateFrame(f);
                    if (f.ScopeId != current.ScopeId) throw new ArgumentException("A recent image belongs to another Action attempt.");
                }
                var groups = candidates.GroupBy(f => f.FrameId).ToArray();
                if (groups.Any(g => g.Any(f => !ReferenceEquals(f, g.First())))) throw new ArgumentException("Duplicate frame IDs refer to different images.");
                window = groups.Select(g => g.First()).Where(f => f.CapturedAtRealtime <= current.CapturedAtRealtime &&
                    (!session.RecheckingResult || f.CapturedAtRealtime > session.ObserveFrom) &&
                    f.CapturedAtRealtime >= Math.Max(session.ObserveFrom, current.CapturedAtRealtime - ActionFrameWindow.DurationSeconds))
                    .OrderBy(f => f.CapturedAtRealtime).ToArray();
            }
            if (temporal && (window.Length == 0 || window.Length > 4 || window.Last() != current ||
                window.Any(f => f.CapturedAtRealtime <= session.TemporalThrough ||
                    (f.VisibleHands != "left" && f.VisibleHands != "right" && f.VisibleHands != "both")) ||
                window.Select(f => f.CapturedAtRealtime).Distinct().Count() != window.Length))
                throw new ArgumentException("Expected one to four new joint hand crops from the active attempt.");
            if (ticket.CurrentFrameId != null && (ticket.CurrentFrameId != current.FrameId ||
                ticket.CurrentFrameTime != current.CapturedAtRealtime ||
                !ticket.RecentFrameIds.SequenceEqual(window.Select(f => f.FrameId)) ||
                !ticket.RecentFrameTimes.SequenceEqual(window.Select(f => f.CapturedAtRealtime))))
                throw new ArgumentException("The request's image context was already bound.");
            if (temporal && session.CompletionCutoff is double cutoff && window[0].CapturedAtRealtime > cutoff)
                throw new ArgumentException("The entire hand window is after the reviewed completion boundary.");
            if (temporal) session.ReserveWindow(ticket, window);
            ticket.CurrentFrameId = current.FrameId; ticket.CurrentFrameTime = current.CapturedAtRealtime;
            ticket.RecentFrameIds = window.Select(f => f.FrameId).ToArray();
            ticket.RecentFrameTimes = window.Select(f => f.CapturedAtRealtime).ToArray();
            var context = new
            {
                request_id = ticket.RequestId, run_id = session.RunId,
                verification_scope = useWindow ? "current_image_and_recent_action_frames" : "single_current_image",
                task_goal = string.IsNullOrWhiteSpace(session.Procedure.task_goal) ? session.Procedure.procedure_title : session.Procedure.task_goal,
                current_step = new { step_id = ticket.StepId, title = session.CurrentStep.step_name, description = session.CurrentStep.step_description },
                current_action = new { action_id = a.action_id, instruction = a.instruction, applicability_condition = a.applicability_condition },
                phase = ticket.Phase,
                established_action_applicability = session.Applicability,
                current_requirements = ticket.Checks.Where(q => !q.IsViolationOnly).ToArray(),
                completion_checks = ticket.Checks.Where(q => q.category == "postcondition").ToArray(),
                execution_rule_checks = ticket.Checks.Where(q => q.category == "error_compliance").ToArray(),
                // Action history and graph gates stay local; only timestamped camera observations are attached.
                current_frame = new { frame_id = current.FrameId, captured_at_utc = current.CapturedAtUtc, kind = "single_current_rgb_frame" },
                recent_action_frames = !useWindow ? null : new { requested_window_seconds = ActionFrameWindow.DurationSeconds,
                    actual_span_seconds = window.Length < 2 ? 0 : window.Last().CapturedAtRealtime - window.First().CapturedAtRealtime,
                    sample_count = window.Length, frames = window.Select(f => new { frame_id = f.FrameId, captured_at_utc = f.CapturedAtUtc }).ToArray() }
            };
            var payload = JObject.FromObject(context);
            var supplies = ActionSupplyChecks.Supplies(ticket);
            if (supplies.Length > 0)
            {
                payload["required_supplies"] = JArray.FromObject(supplies.Select(q => new { q.requirement_id, name = q.object_query }));
                payload["supply_box_format"] = "[y_min,x_min,y_max,x_max], normalized 0–1000, image top-left origin";
            }
            if (temporal)
            {
                payload["verification_scope"] = "hand_roi_sequence";
                payload.Remove("current_frame");
                var frames = (JArray)payload["recent_action_frames"]["frames"];
                for (int i = 0; i < frames.Count; i++) frames[i]["visible_hands"] = window[i].VisibleHands;
            }
            // Use the same input contract in both modes. Replace wording in every view of a check
            // so the model never receives the original condition alongside its reviewed question.
            if (ticket.QuestionCount > 0)
                foreach (var row in payload["current_requirements"].Concat(payload["completion_checks"]).Concat(payload["execution_rule_checks"]))
                    if (ticket.Questions.TryGetValue((string)row["requirement_id"], out var question))
                        row["condition"] = question;
            if (ticket.RecheckIds.Length > 0) payload["recheck_ids"] = JArray.FromObject(ticket.RecheckIds);
            if (events.Length > 0)
                payload["violation_only_checks"] = JArray.FromObject(events.Select(q => new { q.requirement_id, description = ticket.PromptText(q) }));
            var input = new JArray(new JObject { ["type"] = "text", ["text"] = payload.ToString(Formatting.Indented) });
            foreach (var f in window.Where(f => temporal || f.FrameId != current.FrameId))
            {
                string label = temporal ? "Hand crop (" + f.VisibleHands + ") " : session.RecheckingResult ? "Correction sample " : hasTiming || events.Length > 0 ? "Attempt sample " : "Execution-rule sample ";
                input.Add(new JObject { ["type"] = "text", ["text"] = label + f.FrameId + ", captured " + f.CapturedAtUtc + ". Not a current completion image." });
                input.Add(Image(f.Jpeg));
            }
            if (useWindow && !temporal) input.Add(new JObject { ["type"] = "text", ["text"] = "CURRENT frame " + current.FrameId + ", captured " + current.CapturedAtUtc + ". Use this image alone for completion conditions." });
            if (!temporal) input.Add(Image(current.Jpeg));
            string instructions = temporal ? (session.TracksAttemptInRoi
                ? (ticket.Phase == nameof(ActionCheckPhase.Ready) ? RequirementsPrompts.VerifyHandActivity : RequirementsPrompts.VerifyHandEnd)
                : RequirementsPrompts.VerifyHandWindow) :
                ticket.Lane == VerificationLane.Static ? RequirementsPrompts.VerifyStatic :
                events.Length > 0 ? RequirementsPrompts.VerifyWithViolations(hasTiming) :
                hasTiming ? RequirementsPrompts.VerifyAttempt : RequirementsPrompts.VerifyAction;
            if (ticket.QuestionCount > 0)
                instructions = RequirementsPrompts.AtomicVerification(events.Length > 0) + instructions;
            if (supplies.Length > 0) instructions += "\n" + RequirementsPrompts.LegacySupplyLocalization;
            if (ticket.TimingRecovery) instructions += RequirementsPrompts.TimingRecovery;
            if (session.RecheckingResult) instructions += RequirementsPrompts.VerifyCorrection;
            if (ticket.SeparateProcessEvidence && ticket.Checks.Any(q => q.IsProcess)) instructions += RequirementsPrompts.SeparateProcessEvidence;
            return new JObject
            {
                ["model"] = model, ["store"] = false,
                ["system_instruction"] = instructions,
                ["input"] = input,
                ["response_format"] = new JObject { ["type"] = "text", ["mime_type"] = "application/json", ["schema"] = JObject.Parse(ActionProcedureJson.ReplySchema(ticket)) }
            }.ToString(Formatting.None);
        }

        static JObject Image(byte[] jpeg) => new JObject { ["type"] = "image", ["mime_type"] = "image/jpeg", ["data"] = Convert.ToBase64String(jpeg) };
        static void ValidateFrame(ActionObservationFrame f)
        {
            if (f == null || string.IsNullOrWhiteSpace(f.FrameId) || string.IsNullOrWhiteSpace(f.CapturedAtUtc) ||
                f.Jpeg == null || f.Jpeg.Length == 0 || double.IsNaN(f.CapturedAtRealtime) || double.IsInfinity(f.CapturedAtRealtime))
                throw new ArgumentException("A frame ID, timestamp and JPEG are required.");
        }

        public static ActionVerificationReply Parse(string envelope, ActionVerificationTicket ticket = null)
        {
            var root = ActionProcedureJson.Object(envelope);
            var body = ActionProcedureJson.Object(GeminiVerificationProtocol.ExtractModelText(envelope));
            if (ticket?.SeparateProcessEvidence == true && ticket.Checks.Any(q => q.IsViolationOnly) &&
                !(body["violation_observations"] is JArray))
                throw new ArgumentException("Expected a violation_observations array, even when it is empty.");
            var reply = body.ToObject<ActionVerificationReply>();
            reply.provider = (string)root["provider"];
            reply.model = (string)root["model"];
            return reply;
        }
    }
}
