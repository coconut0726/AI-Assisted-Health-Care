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
            return CreateRequest(session, ticket, new ActionObservationFrame { FrameId = "current", ScopeId = session.RunId + "/" + ticket.ActionId + "/single",
                Jpeg = jpeg, CapturedAtUtc = capturedAtUtc }, Array.Empty<ActionObservationFrame>(), model);
        }

        public static string CreateRequest(ActionRequirementSession session, ActionVerificationTicket ticket,
            ActionObservationFrame current, ActionObservationFrame[] recentFrames, string model = "project-backend")
        {
            if (session == null || ticket == null || current == null) throw new ArgumentException("A session, ticket and camera image are required.");
            if (ticket.Revision != session.Revision || ticket.ActionId != session.CurrentAction.action_id || ticket.Phase != session.Phase.ToString())
                throw new ArgumentException("The capture belongs to an obsolete action or phase.");
            var a = session.CurrentAction;
            ValidateFrame(current);
            if (current.ScopeId == null || !current.ScopeId.StartsWith(session.RunId + "/" + ticket.ActionId + "/", StringComparison.Ordinal))
                throw new ArgumentException("The current image belongs to another Action/run.");
            bool hasRules = ticket.Checks.Any(q => q.category == "error_compliance");
            var window = Array.Empty<ActionObservationFrame>();
            if (hasRules)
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
                    f.CapturedAtRealtime >= current.CapturedAtRealtime - ActionFrameWindow.DurationSeconds).OrderBy(f => f.CapturedAtRealtime).ToArray();
            }
            if (ticket.CurrentFrameId != null && (ticket.CurrentFrameId != current.FrameId || !ticket.RecentFrameIds.SequenceEqual(window.Select(f => f.FrameId))))
                throw new ArgumentException("The request's image context was already bound.");
            ticket.CurrentFrameId = current.FrameId; ticket.RecentFrameIds = window.Select(f => f.FrameId).ToArray();
            var context = new
            {
                request_id = ticket.RequestId, run_id = session.RunId,
                verification_scope = hasRules ? "current_image_and_recent_action_frames" : "single_current_image",
                task_goal = string.IsNullOrWhiteSpace(session.Procedure.task_goal) ? session.Procedure.procedure_title : session.Procedure.task_goal,
                current_step = new { step_id = ticket.StepId, title = session.CurrentStep.step_name, description = session.CurrentStep.step_description },
                current_action = new { action_id = a.action_id, instruction = a.instruction, applicability_condition = a.applicability_condition },
                phase = ticket.Phase,
                established_action_applicability = session.Applicability,
                current_requirements = ticket.Checks,
                completion_checks = ticket.Checks.Where(q => q.category == "postcondition").ToArray(),
                execution_rule_checks = ticket.Checks.Where(q => q.category == "error_compliance").ToArray(),
                required_supplies = ActionSupplyChecks.Supplies(ticket).Select(q => new { q.requirement_id, name = q.object_query }).ToArray(),
                supply_box_format = "[y_min,x_min,y_max,x_max], normalized 0–1000, image top-left origin",
                // Action history and graph gates stay local; only timestamped camera observations are attached.
                current_frame = new { frame_id = current.FrameId, captured_at_utc = current.CapturedAtUtc, kind = "single_current_rgb_frame" },
                recent_action_frames = !hasRules ? null : new { requested_window_seconds = ActionFrameWindow.DurationSeconds,
                    actual_span_seconds = window.Length < 2 ? 0 : window.Last().CapturedAtRealtime - window.First().CapturedAtRealtime,
                    sample_count = window.Length, frames = window.Select(f => new { frame_id = f.FrameId, captured_at_utc = f.CapturedAtUtc }).ToArray() }
            };
            var input = new JArray(new JObject { ["type"] = "text", ["text"] = ActionProcedureJson.Serialize(context) });
            foreach (var f in window.Where(f => f.FrameId != current.FrameId))
            {
                input.Add(new JObject { ["type"] = "text", ["text"] = "Execution-rule sample " + f.FrameId + ", captured " + f.CapturedAtUtc + ". Not a current completion image." });
                input.Add(Image(f.Jpeg));
            }
            if (hasRules) input.Add(new JObject { ["type"] = "text", ["text"] = "CURRENT frame " + current.FrameId + ", captured " + current.CapturedAtUtc + ". Use this image alone for completion conditions." });
            input.Add(Image(current.Jpeg));
            return new JObject
            {
                ["model"] = model, ["store"] = false,
                ["system_instruction"] = RequirementsPrompts.VerifyAction,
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

        public static ActionVerificationReply Parse(string envelope)
        {
            var root = ActionProcedureJson.Object(envelope);
            var reply = ActionProcedureJson.Object(GeminiVerificationProtocol.ExtractModelText(envelope)).ToObject<ActionVerificationReply>();
            reply.provider = (string)root["provider"];
            reply.model = (string)root["model"];
            return reply;
        }
    }
}
