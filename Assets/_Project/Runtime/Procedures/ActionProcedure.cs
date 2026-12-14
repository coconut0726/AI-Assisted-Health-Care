using System;

namespace HomeCare.Procedures.Actions
{
    // Independent of the legacy step-level ProcedureRequirements format.
    [Serializable] public sealed class ActionProcedure
    {
        public string schema_version = "action_requirements_v1";
        public bool linear_execution;
        public bool ShouldSerializelinear_execution() => linear_execution;
        public string procedure_title;
        public string task_goal;
        // Optional closing text from an imported step-based demo. Never a verification claim.
        public string completion_note;
        public bool ShouldSerializecompletion_note() => !string.IsNullOrWhiteSpace(completion_note);
        public string instruction;
        public ActionStep[] steps = Array.Empty<ActionStep>();
        public ActionErrorCriterion[] procedure_error_criteria = Array.Empty<ActionErrorCriterion>();
        public string[] context_notes = Array.Empty<string>();
        public string[] review_notes = Array.Empty<string>();
    }

    [Serializable] public sealed class ActionStep
    {
        public string step_id, step_name, step_description;
        public string[] dependencies = Array.Empty<string>();
        public ProcedureAction[] actions = Array.Empty<ProcedureAction>();
    }

    [Serializable] public sealed class ProcedureAction
    {
        public string action_id, instruction, original_text;
        public string[] dependencies = Array.Empty<string>();
        public ConditionalActionDependency[] conditional_dependencies = Array.Empty<ConditionalActionDependency>();
        public string applicability_condition = "";
        public string[] actor = Array.Empty<string>();
        public string[] tools = Array.Empty<string>();
        public string[] materials = Array.Empty<string>();
        public string[] contact_media = Array.Empty<string>();
        public string[] targets = Array.Empty<string>();
        public string[] associated_constraints = Array.Empty<string>();
        // No usable image postcondition: an explicit operator completion is required instead.
        public bool manual_completion_required;
        // Tied to the reviewed wording. Editing the action or any postcondition revokes the review.
        public string completion_boundary_review;
        public bool ShouldSerializecompletion_boundary_review() => HasReviewedCompletionBoundary();
        public bool HasReviewedCompletionBoundary() => !manual_completion_required && postconditions?.Length > 0 &&
            !string.IsNullOrEmpty(completion_boundary_review) && completion_boundary_review == CompletionBoundarySignature();
        public void ReviewCompletionBoundary(bool approved) =>
            completion_boundary_review = approved ? CompletionBoundarySignature() : null;

        string CompletionBoundarySignature()
        {
            var fields = Newtonsoft.Json.JsonConvert.SerializeObject(new {
                instruction, applicability_condition,
                conditions = Array.ConvertAll(postconditions, q => new { q.requirement_id, q.condition, q.vqa_question, q.vqa_reviewed })
            });
            using var sha = System.Security.Cryptography.SHA256.Create();
            return Convert.ToBase64String(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(fields)));
        }

        public ActionRequirement[] preconditions = Array.Empty<ActionRequirement>();
        public ActionRequirement[] postconditions = Array.Empty<ActionRequirement>();
        public ActionErrorCriterion[] error_criteria = Array.Empty<ActionErrorCriterion>();
        // Only reviewed timing cues and reviewed violation-only items enter observation requests.
        public AttemptCondition[] attempt_conditions = Array.Empty<AttemptCondition>();
        public bool ShouldSerializeattempt_conditions() => attempt_conditions == null || attempt_conditions.Length != 0;
        public ProcessReview[] process_reviews = Array.Empty<ProcessReview>();
        public bool ShouldSerializeprocess_reviews() => process_reviews == null || process_reviews.Length != 0;
    }

    // Guidance is authored separately from visual evidence. No runtime policy is implied by a draft.
    [Serializable] public sealed class ErrorAssistance
    {
        public string error = "", correction = "", source_reference = "";
        public string recovery_type = "human_confirmation";
        public bool reviewed;
        public static readonly string[] Modes = { "correct_and_recheck", "retry_action", "human_confirmation" };
    }

    // A reviewed question can change prompt wording, never the underlying check or its approval.
    [Serializable] public abstract class VisualQuestion
    {
        public ErrorAssistance error_assistance;
        public bool ShouldSerializeerror_assistance() => error_assistance != null;
        public void ResetAssistance() { if (error_assistance != null) error_assistance.reviewed = false; }
        public string vqa_question = "";
        public bool vqa_reviewed;
        public bool ShouldSerializevqa_question() => !string.IsNullOrEmpty(vqa_question);
        public bool ShouldSerializevqa_reviewed() => vqa_reviewed || ShouldSerializevqa_question();
    }

    // A candidate transition between observations of the same interaction.
    [Serializable] public sealed class AttemptCondition : VisualQuestion
    {
        public const string Initiation = "initiation", End = "end";
        public string kind, earlier, later, source, source_reference;
        public bool reviewed; // Approval of this wording, never an observation of an attempt.
    }

    [Serializable] public sealed class ProcessReview : VisualQuestion
    {
        public const string ViolationOnly = "violation_only", Manual = "manual_confirmation";
        public string mode, description, source, source_reference;
        public bool reviewed; // A person reviewed this wording. This says nothing about the actual operation.
    }

    [Serializable] public sealed class ConditionalActionDependency { public string action_id, condition; }

    [Serializable] public sealed class ActionRequirement : VisualQuestion
    {
        public string requirement_id, condition, source, source_reference;
        public bool requires_expert_review;
    }

    [Serializable] public sealed class ActionErrorCriterion : VisualQuestion
    {
        public string criterion_id, error_type, violation_condition, compliance_condition;
        public string applicability_condition = "";
        public string[] related_requirement_ids = Array.Empty<string>();
        public string[] relevant_action_ids = Array.Empty<string>(); // Global rules only.
        public string source, source_reference;
        public bool requires_expert_review;
    }

    public enum ActionCheckPhase { Applicability, Preconditions, Completion, Completed, Ready, InProgress, AttemptEnded, NeedsCorrection }
    public enum VerificationLane { Combined, Static, Temporal }
    public enum ActionVerificationMode { Condition, AtomicVQA }

    [Serializable] public sealed class ActiveActionCheck
    {
        public const string Activity = "action_activity", Released = "release_visible";
        public string requirement_id, category, condition, applicability_condition;
        // Nonempty only for runtime presence checks derived from tools/materials.
        public string object_query;
        public bool ShouldSerializeobject_query() => !string.IsNullOrWhiteSpace(object_query);
        public string observation_scope;
        public bool requires_expert_review;
        public bool is_global;
        [Newtonsoft.Json.JsonIgnore] public bool IsTiming => category == AttemptCondition.Initiation || category == AttemptCondition.End;
        [Newtonsoft.Json.JsonIgnore] public bool IsRecoveryProbe => category == Activity || category == Released;
        [Newtonsoft.Json.JsonIgnore] public bool IsViolationOnly => category == ProcessReview.ViolationOnly;
        [Newtonsoft.Json.JsonIgnore] public bool IsProcess => category == "error_compliance" || IsViolationOnly;
        [Newtonsoft.Json.JsonIgnore] public bool UsesRecentFrames => observation_scope == "recent_action_frames";
    }

    [Serializable] public sealed class ActionCheckResult
    {
        public string requirement_id, status, reason;
        public string[] frame_ids = Array.Empty<string>();
    }

    [Serializable] public sealed class ActionVerificationReply
    {
        public string request_id, step_id, action_id, phase;
        public string action_applicability;
        public ActionCheckResult[] results;
        // An event observation is never a positive compliance verdict.
        public ActionCheckResult[] violation_observations = Array.Empty<ActionCheckResult>();
        public UnassessedProcessCheck[] unassessed_process_checks = Array.Empty<UnassessedProcessCheck>();
        public ActionSupplyBox[] supply_boxes = Array.Empty<ActionSupplyBox>();
        [Newtonsoft.Json.JsonIgnore] public string provider, model;
    }

    [Serializable] public sealed class UnassessedProcessCheck
    {
        public string requirement_id, reason;
    }

    [Serializable] public sealed class ActionSupplyBox
    {
        public string requirement_id;
        // Matches the V2 spatial lifter: [y_min,x_min,y_max,x_max], 0–1000, top-left origin.
        public int[] box_2d;
    }

    [Serializable] public sealed class ActionHistoryEvent
    {
        public string run_id, attempt_id, at_utc, event_type, step_id, action_id, requirement_id, status, source, reason;
        public string[] frame_ids = Array.Empty<string>();
    }

    // Frozen request context; a reply can never mutate a different action or phase.
    public sealed class ActionVerificationTicket
    {
        public string RequestId, StepId, ActionId, AttemptId, FrameScope, Phase;
        public VerificationLane Lane { get; internal set; }
        internal bool SeparateProcessEvidence;
        public ActionVerificationMode PromptMode { get; internal set; }
        // Only active, reviewed questions are selected. The UI and state machine keep the original checks.
        internal readonly System.Collections.Generic.Dictionary<string, string> Questions = new();
        public bool UsesQuestion(string id) => Questions.ContainsKey(id);
        public int QuestionCount => Questions.Count;
        public string PromptText(ActiveActionCheck check) =>
            Questions.TryGetValue(check.requirement_id, out var question) ? question : check.condition;
        public bool TimingRecovery;
        public string[] RecheckIds = Array.Empty<string>();
        // Keep the current observation separate from the execution record frozen at End.
        internal readonly System.Collections.Generic.Dictionary<string, ActionCheckResult> Observations = new();
        public int Revision;
        public ActiveActionCheck[] Checks;
        public string CurrentFrameId;
        public double CurrentFrameTime;
        public double[] RecentFrameTimes = Array.Empty<double>();
        public string[] RecentFrameIds = Array.Empty<string>();
    }
}
