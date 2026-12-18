using System;
using System.Collections.Generic;
using System.Linq;

namespace HomeCare.Procedures.Actions
{
    /// <summary>Phase-aware action execution. No Unity, provider or camera dependency.</summary>
    public sealed class ActionRequirementSession
    {
        public const string Yes = "satisfied", No = "not_satisfied", Unknown = "unknown", NotApplicable = "not_applicable";
        public const string Observed = "observed", NotObserved = "not_observed";
        public const int UnknownsBeforeRecovery = 2;
        public const double PostconditionRecheckDelay = 1;
        double _postconditionResumeAt = double.NegativeInfinity;
        public bool CanCapturePostconditions(double now) => now >= _postconditionResumeAt;
        public bool TimingRecovery { get; private set; }
        public bool ResultVisibleDuringRecovery => TimingRecovery && _posts.Length > 0 && _posts.All(CheckAccepted);
        public ActionProcedure Procedure { get; }
        public ActionCheckPhase Phase { get; private set; }
        public int Revision { get; private set; }
        public int ActionIndex { get; private set; }
        public bool Busy => _pending.Count != 0;
        public bool StaticBusy => _pending.Any(t => t.Lane != VerificationLane.Temporal);
        public bool TemporalBusy => _pending.Any(t => t.Lane == VerificationLane.Temporal);
        public bool BoundedInference { get; private set; }
        public bool ParallelPreparation => BoundedInference && Phase == ActionCheckPhase.Preconditions;
        public bool StateFull => _pending.Count(t => t.Lane != VerificationLane.Temporal) >=
            // V3 hand-tracked Actions ask pre/post one question at a time: the next goes out only after this answer.
            (BoundedInference && !TracksAttemptInRoi && (SplitMonitoring || ParallelPreparation) ? 3 : 1);
        // Keep the reservation until each earlier window has been accounted for. A fast
        // response must never move the coverage watermark past a slow or failed request.
        sealed class HandWindow
        {
            public ActionVerificationTicket Ticket;
            public ActionObservationFrame[] Frames;
            public double Through;
        }
        readonly List<HandWindow> _windows = new();
        public double ReservedThrough => _windows.Count == 0 ? TemporalThrough : _windows[_windows.Count - 1].Through;
        public ActionObservationFrame[] RetryWindow => _windows.FirstOrDefault(w => w.Ticket == null)?.Frames;
        public bool ProcessFull => !BoundedInference || TracksAttemptInRoi ? TemporalBusy :
            _pending.Any(t => t.Lane == VerificationLane.Temporal && t.CurrentFrameId == null) ||
            (_windows.Count >= 2 && RetryWindow == null);
        public bool WaitingForProcess => BoundedInference && ProcessTarget.HasValue &&
            ReservedThrough >= ProcessTarget.Value && _windows.Count != 0;
        double? _processCutoffThrough;
        public double? CompletionCutoff => _processCutoffThrough.HasValue ? CandidateTime : null;
        double? ProcessTarget => _processCutoffThrough ?? CandidateTime;
        double _lastProcessTime = double.NegativeInfinity;

        public void ConfigureInference(bool bounded)
        {
            if (Busy || _windows.Count != 0) throw new InvalidOperationException("Cannot change inference policy during verification.");
            BoundedInference = bounded && _splitVerification;
        }

        readonly bool _splitVerification;
        public bool TracksAttemptInRoi => _splitVerification && CurrentAction.roi_attempt_tracking && _initiation != null && _end != null;
        public bool SplitMonitoring => _splitVerification && !Completed && Applicability == "applies" && !HasLatchedViolation &&
            (TracksAttemptInRoi ? Phase == ActionCheckPhase.Ready || Phase == ActionCheckPhase.InProgress || AfterEnd
                : !UsesTiming && Phase == ActionCheckPhase.Completion);
        public bool CanCheckHandWindow => SplitMonitoring && (TracksAttemptInRoi ? !AfterEnd : HasTemporalChecks);
        public bool CanCheckStatic => SplitMonitoring && HasStaticChecks && (!TracksAttemptInRoi || AfterEnd);
        double? _manualEndTime;
        public bool ResultCheckRequested => _manualEndTime.HasValue;
        public bool CanRequestResultCheck => TracksAttemptInRoi && CanCheckHandWindow && !ResultCheckRequested;
        public bool HasStaticChecks => _posts.Length > 0;
        public bool HasTemporalChecks => _execution.Length > 0;
        public double TemporalThrough { get; private set; } = double.NegativeInfinity;
        public double? CandidateTime { get; private set; }
        public bool NeedsTemporalDrain => SplitMonitoring && !TracksAttemptInRoi && HasTemporalChecks &&
            ProcessTarget.HasValue && TemporalThrough < ProcessTarget.Value;
        bool Synchronized => !SplitMonitoring || (!Busy && _windows.Count == 0 && (TracksAttemptInRoi || !HasTemporalChecks ||
            (ProcessTarget.HasValue && TemporalThrough >= ProcessTarget.Value)));
        public bool Completed => Phase == ActionCheckPhase.Completed;
        public bool ActionCompletionConfirmed { get; private set; }
        public string[] ManualConfirmationItems => Procedure.linear_execution
            ? CurrentAction.process_reviews.Where(r => r.mode == ProcessReview.Manual).Select(r => r.description).ToArray()
            : Array.Empty<string>();
        public bool RequiresManualConfirmation => CurrentAction.manual_completion_required ||
            (Procedure.linear_execution && CurrentAction.process_reviews.Any(r => r.mode == ProcessReview.Manual));
        public ProcedureAction CurrentAction => _actions[ActionIndex];
        public ActionStep CurrentStep => _owners[CurrentAction.action_id];
        public int StepIndex => Array.IndexOf(Procedure.steps, CurrentStep);
        public int ActionCount => _actions.Length;
        public string RunId { get; private set; } = Guid.NewGuid().ToString("N");
        public string AttemptId { get; private set; }
        public string FrameScope { get; private set; }
        public double ObserveFrom { get; private set; } = double.NegativeInfinity;
        public double LastResultTime { get; private set; } = double.NegativeInfinity;
        public IReadOnlyList<ActionHistoryEvent> History => _history;
        public string Applicability { get; private set; }
        public bool CheckingApplicability => Phase == ActionCheckPhase.Preconditions && Applicability == Unknown;
        public IReadOnlyList<ActiveActionCheck> RequiredSupplies => _supplies[CurrentAction.action_id];
        public bool UsesTiming => _initiation != null || _end != null;
        public bool HasViolationChecks => _execution.Length > _rules.Length;
        public bool PendingViolationCheck => _windows.Count != 0 || _pending.Any(t => t.Lane == VerificationLane.Temporal || t.Checks.Any(q => q.IsViolationOnly));
        public bool RecheckingResult => Phase == ActionCheckPhase.NeedsCorrection && !HasLatchedViolation;
        public bool AfterEnd => Phase == ActionCheckPhase.AttemptEnded || RecheckingResult;
        // V3 hand-tracked Actions: a before/after check the model could not see (unknown) is not asked again
        // automatically. The patient adjusts their view and selects Check again.
        public ActiveActionCheck[] UnclearViewChecks => !TracksAttemptInRoi || Completed || HasLatchedViolation || Applicability != "applies"
            ? Array.Empty<ActiveActionCheck>()
            : (Phase == ActionCheckPhase.Preconditions ? CurrentChecks.Where(q => q.category == "precondition") : AfterEnd ? _posts : Enumerable.Empty<ActiveActionCheck>())
                .Where(q => Result(q.requirement_id)?.status == Unknown).ToArray();
        public bool AwaitingBetterView => UnclearViewChecks.Length > 0;
        public bool AwaitingCorrectionCheck => TracksAttemptInRoi && RecheckingResult;
        public bool AwaitingManualRecheck => AwaitingBetterView || AwaitingCorrectionCheck;
        public bool CanResumeAttempt => AfterEnd && !HasLatchedViolation;
        public bool NeedsRuleConfirmation => AfterEnd && !_rules.All(CheckAccepted);
        public bool CheckingResult => Phase == ActionCheckPhase.Completion || AfterEnd ||
            (Phase == ActionCheckPhase.InProgress && _end == null);
        public bool MonitoringAction => Phase == ActionCheckPhase.Ready || Phase == ActionCheckPhase.InProgress || Phase == ActionCheckPhase.Completion;
        public bool NeedsRecentFrames => TracksAttemptInRoi ? CanCheckHandWindow : !HasLatchedViolation && Applicability == "applies" &&
            (RecheckingResult ? _execution.Length != 0 : MonitoringAction && (Phase == ActionCheckPhase.Ready || _end != null || _execution.Length != 0));
        public string OverallStatus => Completed || CanAdvance ? Yes : HasLatchedViolation ||
            DisplayChecks.Any(q => !q.IsTiming && Result(q.requirement_id)?.status == No) ? No : Unknown;
        public bool CanAdvance => Synchronized && CheckingResult && !RecheckingResult && !PendingViolationCheck &&
            _globalViolations.Count == 0 && (Applicability == NotApplicable || (DependenciesMet() && _localViolations.Count == 0 &&
             (!RequiresManualConfirmation || ActionCompletionConfirmed) &&
             _posts.All(CheckAccepted) && _rules.All(CheckAccepted)));

        readonly ProcedureAction[] _actions;
        readonly Dictionary<string, ActionStep> _owners;
        readonly Dictionary<string, ActiveActionCheck[]> _supplies;
        readonly Dictionary<string, ActiveActionCheck[]> _timing;
        readonly Dictionary<string, ActiveActionCheck[]> _events;
        readonly Dictionary<string, string> _reviewedQuestions = new();
        public int ReviewedQuestionCount => _reviewedQuestions.Count;
        ActiveActionCheck _initiation, _end, _activity, _release;
        int _unknownCount;
        bool _executionSeen;
        string _lastTimingFrame, _releaseFrame;
        double _lastTimingTime;
        ActiveActionCheck[] _rules, _posts, _execution;
        readonly HashSet<string> _previousFailures = new();
        string _lastResultFrame;
        readonly Dictionary<string, string> _finished = new();
        readonly Dictionary<string, ActionCheckResult> _results = new();
        readonly HashSet<string> _manual = new(), _reviewableCorrections = new();
        readonly Dictionary<string, ActionHistoryEvent> _corrections = new(), _localViolations = new(), _globalViolations = new();
        readonly List<ActionHistoryEvent> _history = new();
        readonly HashSet<ActionVerificationTicket> _pending = new();

        public ActionRequirementSession(ActionProcedure procedure, bool splitVerification = false)
        {
            _splitVerification = splitVerification;
            Procedure = ActionProcedureJson.Parse(ActionProcedureJson.Serialize(procedure));
            _actions = Procedure.steps.SelectMany(s => s.actions).ToArray();
            _owners = Procedure.steps.SelectMany(s => s.actions.Select(a => new { a.action_id, Step = s })).ToDictionary(x => x.action_id, x => x.Step);
            var reserved = new HashSet<string>(_actions.SelectMany(a => a.preconditions.Concat(a.postconditions)).Select(q => q.requirement_id)
                .Concat(_actions.SelectMany(a => a.error_criteria).Concat(Procedure.procedure_error_criteria).Select(e => e.criterion_id)));
            // In V3 the start screen owns the inventory. Keep all explicit authored preconditions.
            _supplies = _actions.ToDictionary(a => a.action_id, a => splitVerification
                ? Array.Empty<ActiveActionCheck>() : ActionSupplyChecks.Create(a, reserved));
            // Bind questions to the same IDs as the active checks, including collision-safe timing and event IDs.
            string BindQuestion(string id, VisualQuestion source)
            {
                if (source != null && source.vqa_reviewed && ActionProcedureJson.IsSingleQuestion(source.vqa_question))
                    _reviewedQuestions.Add(id, source.vqa_question.Trim());
                return id;
            }
            foreach (var q in _actions.SelectMany(a => a.preconditions.Concat(a.postconditions)))
                BindQuestion(q.requirement_id, q);
            foreach (var e in _actions.SelectMany(a => a.error_criteria).Concat(Procedure.procedure_error_criteria))
                BindQuestion(e.criterion_id, e);
            string UniqueId(string id)
            {
                while (!reserved.Add(id)) id += "_";
                return id;
            }
            _timing = _actions.ToDictionary(a => a.action_id, a =>
            {
                ActiveActionCheck Cue(string kind, string condition, string scope = "recent_action_frames", AttemptCondition source = null) => new()
                { requirement_id = BindQuestion(UniqueId(a.action_id + "__" + kind), source), category = kind, applicability_condition = "",
                    condition = condition, observation_scope = scope };
                var reviewed = a.attempt_conditions.Where(c => c.reviewed).ToArray();
                if (a.roi_attempt_tracking && (!_splitVerification || !procedure.linear_execution || reviewed.Length != 2))
                    return Array.Empty<ActiveActionCheck>();
                var checks = reviewed.Select(c => a.roi_attempt_tracking && c.kind == AttemptCondition.Initiation
                    ? Cue(c.kind, c.later)
                    : Cue(c.kind, "Earlier view: " + c.earlier + " Later view: " + c.later, source: c)).ToList();
                if (reviewed.Length > 0)
                    checks.Add(Cue(ActiveActionCheck.Activity, "Two views show the person actively performing this Action on its target, even if the onset is missing."));
                var stop = reviewed.SingleOrDefault(c => c.kind == AttemptCondition.End);
                if (stop != null) checks.Add(Cue(ActiveActionCheck.Released, stop.later, "current_frame"));
                return checks.ToArray();
            });
            _events = _actions.ToDictionary(a => a.action_id, a => a.process_reviews
                .Select((item, index) => new { item, index })
                .Where(x => x.item.reviewed && x.item.mode == ProcessReview.ViolationOnly)
                .Select(x => new ActiveActionCheck { requirement_id = BindQuestion(UniqueId(a.action_id + "__violation_" + (x.index + 1)), x.item),
                    category = ProcessReview.ViolationOnly, condition = x.item.description, applicability_condition = "",
                    observation_scope = "recent_action_frames" }).ToArray());
            StartAction();
        }

        public ActiveActionCheck[] CurrentChecks
        {
            get
            {
                if (Completed || Applicability == NotApplicable) return Array.Empty<ActiveActionCheck>();
                var a = CurrentAction;
                if (Phase == ActionCheckPhase.Preconditions) return a.preconditions.Select(q => Check(q, "precondition")).Concat(RequiredSupplies).ToArray();
                if (TimingRecovery)
                {
                    // Put the temporal evidence before the rules so their scope is known even for unordered replies.
                    var expanded = new List<ActiveActionCheck>();
                    if (Phase == ActionCheckPhase.Ready) expanded.Add(_initiation);
                    if (!_executionSeen) expanded.Add(_activity);
                    if (Phase == ActionCheckPhase.InProgress) expanded.Add(_release);
                    if (_end != null) expanded.Add(_end);
                    expanded.AddRange(_execution);
                    if (_end == null || Phase == ActionCheckPhase.InProgress) expanded.AddRange(_posts);
                    return expanded.ToArray();
                }
                if (Phase == ActionCheckPhase.Ready) return TracksAttemptInRoi
                    ? new[] { _initiation, _end }.Concat(_execution).ToArray()
                    : new[] { _initiation };
                if (Phase == ActionCheckPhase.InProgress && _end != null) return new[] { _end }.Concat(_execution).ToArray();
                if (RecheckingResult)
                    return _posts.OrderByDescending(q => _corrections.ContainsKey(q.requirement_id)).Concat(_execution).ToArray();
                if (AfterEnd) return _posts.ToArray();
                if (Phase == ActionCheckPhase.NeedsCorrection) return Array.Empty<ActiveActionCheck>();
                return _posts.Concat(_execution).ToArray();
            }
        }

        // Execution evidence is frozen once an end is observed. Unresolved rules still require
        // explicit confirmation and must never be certified from a later, static result image.
        public ActiveActionCheck[] DisplayChecks => TracksAttemptInRoi && CanCheckHandWindow
            ? Phase == ActionCheckPhase.Ready ? Array.Empty<ActiveActionCheck>() : _execution
            : TimingRecovery
            ? Phase == ActionCheckPhase.Ready ? new[] { _initiation } : new[] { _end }.Concat(_execution).ToArray()
            : AfterEnd ? _posts.Concat(_execution).ToArray() :
                Phase == ActionCheckPhase.NeedsCorrection ? _execution.ToArray() : CurrentChecks;

        static ActiveActionCheck Check(ActionRequirement q, string category) => new()
        { requirement_id = q.requirement_id, category = category, condition = q.condition, applicability_condition = "", requires_expert_review = q.requires_expert_review,
            observation_scope = "current_frame" };
        static ActiveActionCheck Check(ActionErrorCriterion e, bool global) => new()
        { requirement_id = e.criterion_id, category = "error_compliance", condition = e.compliance_condition,
            applicability_condition = e.applicability_condition, requires_expert_review = e.requires_expert_review, is_global = global,
            observation_scope = "recent_action_frames" };
        static bool Accepted(string value) => value == Yes || value == NotApplicable;
        bool CheckAccepted(ActiveActionCheck check) => Accepted(Result(check.requirement_id)?.status);
        public ActionCheckResult Result(string id) => _results.TryGetValue(id, out var result) ? result : null;
        public bool IsHumanConfirmed(string id) => _manual.Contains(id);
        public bool ShouldAutoAdvance(bool autoAdvance, bool autoSkipNotApplicable) => !Busy && CanAdvance &&
            (autoAdvance || (autoSkipNotApplicable && Applicability == NotApplicable));
        public bool HasLatchedViolation => _localViolations.Count > 0 || _globalViolations.Count > 0;
        public bool HasGlobalViolation => _globalViolations.Count > 0;
        public bool HasAssistance => HasLatchedViolation || _corrections.Count > 0;
        public ActiveActionCheck[] AssistanceChecks => HasAssistance
            ? _execution.Concat(_posts).Where(q => AssistanceFor(q.requirement_id) != null).OrderByDescending(q => q.is_global).ToArray()
            : Array.Empty<ActiveActionCheck>();
        public ActionHistoryEvent AssistanceFor(string id)
        {
            if (_globalViolations.TryGetValue(id, out var global)) return global;
            if (_localViolations.TryGetValue(id, out var local)) return local;
            return _corrections.TryGetValue(id, out var result) ? result : null;
        }
        public bool CanConfirmRequirement(string id) => !CheckingApplicability && !HasLatchedViolation && !PendingViolationCheck && !(Busy && RecheckingResult) &&
            (!_corrections.ContainsKey(id) || _reviewableCorrections.Contains(id));
        public ProcedureAction[] ConditionalActions => Procedure.linear_execution ? Array.Empty<ProcedureAction>() :
            _actions.Where(a => !string.IsNullOrWhiteSpace(a.applicability_condition) &&
                (!_finished.TryGetValue(a.action_id, out var state) || state == NotApplicable)).ToArray();

        public object[] DependencySummary() => CurrentAction.dependencies.Concat(CurrentAction.conditional_dependencies.Select(d => d.action_id))
            .Concat(CurrentStep.dependencies.SelectMany(id => Procedure.steps.First(s => s.step_id == id).actions).Select(a => a.action_id))
            .Distinct().Select(id => (object)new { action_id = id, instruction = _actions.First(a => a.action_id == id).instruction,
                status = _finished.TryGetValue(id, out var state) ? state : "unconfirmed" }).ToArray();

        public bool DependenciesMet()
        {
            // Conditional prerequisite actions recorded not_applicable do not block their dependents.
            // An unresolved prerequisite never becomes a successful completion by absence from history.
            var ids = CurrentAction.dependencies.Concat(CurrentAction.conditional_dependencies.Select(d => d.action_id))
                .Concat(CurrentStep.dependencies.SelectMany(id => Procedure.steps.First(s => s.step_id == id).actions).Select(a => a.action_id));
            return ids.All(id => _finished.ContainsKey(id));
        }

        public ActionVerificationTicket BeginVerification(ActionVerificationMode mode = ActionVerificationMode.Condition,
            VerificationLane lane = VerificationLane.Combined)
        {
            bool temporal = lane == VerificationLane.Temporal;
            if (SplitMonitoring != (lane != VerificationLane.Combined) ||
                (temporal && !CanCheckHandWindow) || (lane == VerificationLane.Static && !CanCheckStatic) ||
                (temporal ? ProcessFull : StateFull) || (!SplitMonitoring && !ParallelPreparation && Busy) || (_splitVerification && HasLatchedViolation))
                throw new InvalidOperationException("Inactive or busy verification lane.");
            var checks = temporal && !TracksAttemptInRoi ? _execution : lane == VerificationLane.Static ? _posts : CurrentChecks;
            if (Completed || Applicability == NotApplicable || (!CheckingApplicability && checks.Length == 0))
                throw new InvalidOperationException("No current image checks available.");
            var ticket = new ActionVerificationTicket { RequestId = Guid.NewGuid().ToString("N"), StepId = CurrentStep.step_id,
                ActionId = CurrentAction.action_id, AttemptId = AttemptId, FrameScope = FrameScope, Lane = lane,
                Phase = Phase.ToString(), Revision = Revision, TimingRecovery = TimingRecovery, Checks = checks, PromptMode = mode,
                SeparateProcessEvidence = _splitVerification,
                RecheckIds = RecheckingResult ? _corrections.Keys.ToArray() : Array.Empty<string>() };
            if (mode == ActionVerificationMode.AtomicVQA)
                foreach (var q in checks)
                    if (_reviewedQuestions.TryGetValue(q.requirement_id, out var question))
                        ticket.Questions.Add(q.requirement_id, question);
            _pending.Add(ticket);
            return ticket;
        }

        internal void ReserveWindow(ActionVerificationTicket ticket, ActionObservationFrame[] frames)
        {
            if ((!BoundedInference && !TracksAttemptInRoi) || ticket.CurrentFrameId != null) return;
            if (!IsCurrent(ticket)) throw new ArgumentException("Obsolete hand window.");
            var retry = _windows.FirstOrDefault(w => w.Ticket == null);
            if (retry != null)
            {
                if (!retry.Frames.SequenceEqual(frames)) throw new ArgumentException("Retry the entire unresolved hand window first.");
                retry.Ticket = ticket;
                return;
            }
            if (_windows.Count >= 2 || frames[0].CapturedAtRealtime <= ReservedThrough)
                throw new ArgumentException("Hand windows must be disjoint and ordered.");
            _windows.Add(new HandWindow { Ticket = ticket, Frames = frames, Through = frames.Last().CapturedAtRealtime });
        }

        void ResolveWindow(ActionVerificationTicket ticket, bool complete)
        {
            if (!BoundedInference && !TracksAttemptInRoi)
            {
                if (complete) TemporalThrough = ticket.CurrentFrameTime;
                return;
            }
            int index = _windows.FindIndex(w => w.Ticket == ticket);
            if (index < 0) return; // Capture or validation failed before reservation.
            var window = _windows[index];
            if (!complete) { window.Ticket = null; return; }
            // Fold a completed suffix into the preceding unresolved interval. This frees
            // the slot immediately, even when the oldest request is still in flight.
            if (index == 0) TemporalThrough = window.Through;
            else _windows[index - 1].Through = window.Through;
            _windows.RemoveAt(index);
        }

        // Retire redundant state calls once a result can actually be committed.
        // Never retire a process request just because a later interval came back first.
        void RetireIfReady()
        {
            if (BoundedInference && SplitMonitoring && CandidateTime.HasValue && !NeedsTemporalDrain &&
                !PendingViolationCheck && _rules.All(CheckAccepted) && DependenciesMet())
                _pending.Clear();
        }

        void BlockAttempt()
        {
            // Stop scene checks immediately. A different, already submitted window
            // may still report a second breach (including a procedure-wide rule).
            // (V3 hand-tracked Actions send one window at a time, so for them nothing is left in flight.)
            _pending.RemoveWhere(t => t.Lane != VerificationLane.Temporal);
            CandidateTime = null;
            if (TemporalBusy) return;
            Invalidate();
            Phase = ActionCheckPhase.NeedsCorrection;
        }

        // The caller supplies the last tracked sample at or before the completion image,
        // once no older capture can still arrive. Keep any window that starts before or at the boundary.
        public bool TryLimitProcessToCompletion(double? lastSample, double maxSampleAge)
        {
            if (!SplitMonitoring || TracksAttemptInRoi || !HasTemporalChecks || !CandidateTime.HasValue || CompletionCutoff.HasValue ||
                !CurrentAction.HasReviewedCompletionBoundary() ||
                !_posts.All(q => !_manual.Contains(q.requirement_id) && Result(q.requirement_id)?.status == Yes)) return false;
            double cutoff = CandidateTime.Value;
            // Keep the conservative path if a later window already influenced a process result.
            if (_lastProcessTime > cutoff || !lastSample.HasValue || lastSample.Value > cutoff ||
                cutoff - lastSample.Value > maxSampleAge || double.IsNaN(lastSample.Value) || double.IsInfinity(lastSample.Value) ||
                double.IsNaN(maxSampleAge) || double.IsInfinity(maxSampleAge) || maxSampleAge <= 0) return false;
            _processCutoffThrough = lastSample.Value;
            _pending.RemoveWhere(t => t.Lane != VerificationLane.Temporal ||
                (t.RecentFrameTimes.Length != 0 && t.RecentFrameTimes[0] > cutoff));
            _windows.RemoveAll(w => w.Frames[0].CapturedAtRealtime > cutoff);
            RetireIfReady();
            return true;
        }

        void UpdateCandidate(double time)
        {
            if (!SplitMonitoring || TracksAttemptInRoi) return;
            CandidateTime = _posts.All(CheckAccepted) && (!RequiresManualConfirmation || ActionCompletionConfirmed)
                ? time : (double?)null;
        }

        // Only called after all usable crops have been submitted. Tracking gaps contain no rule verdict.
        public void MissingHandWindow(double through)
        {
            if (!CanCheckHandWindow || CompletionCutoff.HasValue || TemporalBusy || _windows.Count != 0 || through <= TemporalThrough ||
                double.IsInfinity(through) || double.IsNaN(through)) return;
            TemporalThrough = through;
            foreach (var q in _execution.Where(q => !_manual.Contains(q.requirement_id)))
                if (q.IsViolationOnly || !CheckAccepted(q)) _results.Remove(q.requirement_id);
            RetireIfReady();
        }

        public bool ExpireStaticCandidate(double now)
        {
            if (!SplitMonitoring || !CandidateTime.HasValue || !HasStaticChecks ||
                now - CandidateTime.Value <= ActionFrameWindow.DurationSeconds) return false;
            foreach (var q in _posts.Where(q => !_manual.Contains(q.requirement_id)))
                _results.Remove(q.requirement_id);
            if (_posts.All(CheckAccepted)) return false;
            CandidateTime = _processCutoffThrough = null;
            return true;
        }

        public void RecordWindowGap(string reason)
        {
            if (SplitMonitoring) Add("observation_gap", "", Unknown, "camera", reason);
        }

        public bool Accept(ActionVerificationTicket ticket, ActionVerificationReply reply, double? receivedAt = null)
        {
            if (!IsCurrent(ticket)) return false;
            if (reply == null || reply.request_id != ticket.RequestId || reply.step_id != ticket.StepId || reply.action_id != ticket.ActionId || reply.phase != ticket.Phase)
                throw new ArgumentException("The response does not match the active request, action and phase.");
            if (!new[] { "applies", NotApplicable, Unknown }.Contains(reply.action_applicability) || reply.results == null)
                throw new ArgumentException("Invalid action applicability or missing results.");
            var wanted = ticket.Checks.ToDictionary(q => q.requirement_id);
            var incoming = new Dictionary<string, ActionCheckResult>();
            void ReadResults(ActionCheckResult[] items, bool events)
            {
                if (items == null) throw new ArgumentException("Expected a result array.");
                var statuses = events ? new[] { Observed, NotObserved, Unknown } : new[] { Yes, No, Unknown, NotApplicable };
                foreach (var result in items)
                {
                    if (result?.requirement_id == null || !wanted.TryGetValue(result.requirement_id, out var check) ||
                        check.IsViolationOnly != events || incoming.ContainsKey(result.requirement_id) || !statuses.Contains(result.status) ||
                        (ticket.SeparateProcessEvidence && check.IsProcess && result.status == Unknown))
                        throw new ArgumentException("Unknown or duplicate check, incorrect result group or invalid status.");
                    incoming.Add(result.requirement_id, result);
                }
            }
            ReadResults(reply.results, false);
            ReadResults(reply.violation_observations, true);
            ActionSupplyChecks.ValidateBoxes(ticket, reply);
            if ((ticket.Lane != VerificationLane.Combined || ParallelPreparation) && ticket.CurrentFrameId == null)
                throw new ArgumentException("Split verification requires a bound camera observation.");
            _pending.Remove(ticket);
            if (BoundedInference && (ticket.Lane == VerificationLane.Static || ParallelPreparation))
            {
                _pending.RemoveWhere(t => t.Lane == ticket.Lane && t.CurrentFrameId != null && t.CurrentFrameTime <= ticket.CurrentFrameTime);
            }
            bool historical = ticket.Lane == VerificationLane.Temporal && ticket.CurrentFrameTime < _lastProcessTime;
            if (CheckingApplicability)
            {
                SetApplicability(reply.action_applicability, "VLM", "Conditional trigger and preparation checked together.");
                // Only a confirmed applicable branch may consume the readiness answers on this frame.
                if (Applicability != "applies" || ticket.Checks.Length == 0) return true;
            }
            // Applicability was established before entering a phase. A contrary/unresolved reply is
            // not an implicit skip; all active checks become unresolved until explicitly reassessed.
            bool scopeKnown = reply.action_applicability == "applies";
            _reviewableCorrections.Clear();
            bool rechecking = RecheckingResult;
            var cue = Phase == ActionCheckPhase.Ready ? _initiation : Phase == ActionCheckPhase.InProgress ? _end : null;
            bool unclear = scopeKnown && cue != null && incoming.TryGetValue(cue.requirement_id, out var timing) &&
                timing.status == Unknown && !string.IsNullOrWhiteSpace(timing.reason) &&
                (timing.frame_ids == null || timing.frame_ids.All(id => ticket.RecentFrameIds.Contains(id)));
            bool findingStart = ticket.TimingRecovery && Phase == ActionCheckPhase.Ready;
            bool roiWindow = TracksAttemptInRoi && ticket.Lane == VerificationLane.Temporal;
            bool roiReady = roiWindow && Phase == ActionCheckPhase.Ready;
            int firstExecution = findingStart || roiReady ? -1 : 0;
            int usableFrames = ticket.RecentFrameIds.Length;
            foreach (var q in ticket.Checks)
            {
                bool execution = q.IsProcess;
                // A Ready window can report process evidence only after a supported start.
                if (roiReady && firstExecution < 0 && (execution || q == _end)) continue;
                int from = execution ? Math.Max(0, firstExecution) : 0;
                if (_manual.Contains(q.requirement_id))
                {
                    if (!scopeKnown || !incoming.TryGetValue(q.requirement_id, out var later) || later.status != No || q.requires_expert_review ||
                        string.IsNullOrWhiteSpace(later.reason) || !ValidFrameReferences(ticket, q, later.frame_ids, usableFrames, from)) continue;
                    _manual.Remove(q.requirement_id); // A later direct contradiction cannot be hidden by an older confirmation.
                }
                string status = Unknown;
                string reason = "The model omitted this requirement.";
                string[] frameIds = Array.Empty<string>();
                incoming.TryGetValue(q.requirement_id, out var supplied);
                if (scopeKnown && supplied != null)
                {
                    status = supplied.status; reason = supplied.reason;
                    frameIds = supplied.frame_ids ?? Array.Empty<string>();
                    if (string.IsNullOrWhiteSpace(reason)) { status = Unknown; reason = "No explanation was supplied."; }
                    if (status != Unknown && !ValidFrameReferences(ticket, q, frameIds, usableFrames, from))
                    { status = Unknown; reason = "The cited frames do not match this check's observation scope."; frameIds = Array.Empty<string>(); }
                    if (status == Yes && q.category == "error_compliance" && ticket.CurrentFrameId != null && usableFrames - from < 2)
                    { status = Unknown; reason = "Waiting for at least two recent Action frames before confirming an execution rule."; }
                    bool clearsProcessCheck = (Accepted(status) && q.category == "error_compliance") || status == NotObserved;
                    if (ticket.Lane == VerificationLane.Temporal && clearsProcessCheck &&
                        CompletionCutoff is double cutoff && ticket.CurrentFrameTime > cutoff &&
                        ((q.category == "error_compliance" && ticket.RecentFrameTimes.Count(t => t <= cutoff) < 2) ||
                         frameIds.Any(id => ticket.RecentFrameTimes[Array.IndexOf(ticket.RecentFrameIds, id)] > cutoff)))
                    {
                        status = Unknown;
                        reason = "The process check needs evidence from before the end of the action.";
                    }
                    if (status == NotApplicable && string.IsNullOrWhiteSpace(q.applicability_condition))
                    { status = Unknown; reason = "An unconditional requirement cannot be marked not applicable."; }
                    if (q.requires_expert_review && status != Unknown)
                    { status = Unknown; reason = "This criterion is marked for expert review; model certainty cannot resolve that flag."; }
                }
                else if (!scopeKnown) reason = "Action applicability was not confirmed for this observation.";
                // Resolve the interval before execution checks, regardless of the model's reply order.
                if (findingStart && q == _initiation && status == Yes)
                    firstExecution = Array.IndexOf(ticket.RecentFrameIds, frameIds[1]);
                if (roiReady && q == _initiation && status == Yes)
                    firstExecution = Array.IndexOf(ticket.RecentFrameIds, frameIds[0]);
                if (findingStart && q == _activity && unclear && status == Yes)
                    firstExecution = Array.IndexOf(ticket.RecentFrameIds, frameIds[0]);
                if (q == _end && status == Yes)
                {
                    int active = Array.IndexOf(ticket.RecentFrameIds, frameIds[0]);
                    int stopped = Array.IndexOf(ticket.RecentFrameIds, frameIds[1]);
                    var activity = ticket.Checks.Contains(_activity) ? Result(_activity.requirement_id) : null;
                    var roiActivity = TracksAttemptInRoi ? Result(_initiation.requirement_id) : null;
                    bool beforeStart = (roiReady || (findingStart && !unclear)) && (firstExecution < 0 || active < firstExecution);
                    bool stillActive = (activity?.status == Yes && Array.IndexOf(ticket.RecentFrameIds, activity.frame_ids[1]) >= stopped) ||
                        (roiActivity?.status == Yes && roiActivity.frame_ids.Any(id => Array.IndexOf(ticket.RecentFrameIds, id) >= stopped)) ||
                        (ticket.Checks.Contains(_release) && Result(_release.requirement_id)?.status == No);
                    if (beforeStart || stillActive)
                    { status = Unknown; reason = "The reported end conflicts with the visible interaction."; frameIds = Array.Empty<string>(); }
                    else
                    {
                        if (findingStart && unclear && (firstExecution < 0 || active < firstExecution)) firstExecution = active;
                        usableFrames = stopped + 1;
                    }
                }
                // A directly witnessed wrong action is evidence in its own right. Static preparation
                // cannot establish an ordinary rule or compliance while the onset remains uncertain.
                if (execution && firstExecution < 0 && !(unclear && q.IsViolationOnly && status == Observed))
                { status = Unknown; reason = "No active manipulation was established in these views."; frameIds = Array.Empty<string>(); }
                if (q.category == "error_compliance" && Accepted(status) && ticket.TimingRecovery &&
                    Phase == ActionCheckPhase.InProgress && Result(_release.requirement_id)?.status == Yes)
                {
                    // Two static release views can never certify how the action was performed.
                    double releaseTime = _releaseFrame == null ? ticket.CurrentFrameTime : _lastTimingTime;
                    if (!frameIds.Any(id => ticket.RecentFrameTimes[Array.IndexOf(ticket.RecentFrameIds, id)] < releaseTime))
                    { status = Unknown; reason = "An execution rule needs evidence from before disengagement."; frameIds = Array.Empty<string>(); }
                }
                if (ticket.SeparateProcessEvidence && execution && status == Unknown)
                {
                    if (!rechecking && !historical && !HasLatchedViolation) _results.Remove(q.requirement_id);
                    continue;
                }
                // V3 hand-tracked Actions: a satisfied pre/post check stays satisfied for this attempt: a later view with the
                // head turned or a hand out of frame cannot take it back. Only unresolved checks change.
                if (TracksAttemptInRoi && (q.category == "precondition" || q.category == "postcondition") &&
                    Result(q.requirement_id)?.status == Yes && status != Yes) continue;
                var observation = new ActionCheckResult { requirement_id = q.requirement_id, status = status, reason = reason, frame_ids = frameIds };
                ticket.Observations[q.requirement_id] = observation;
                bool breach = (q.category == "error_compliance" && status == No) || (q.IsViolationOnly && status == Observed);
                // Correction samples may reveal new violations, but cannot certify the original execution.
                if (rechecking && execution && !breach) continue;
                if (_corrections.ContainsKey(q.requirement_id) && scopeKnown && supplied?.status == Unknown &&
                    !string.IsNullOrWhiteSpace(supplied.reason) && frameIds.Length <= 1 && frameIds.All(id => id == ticket.CurrentFrameId) &&
                    ticket.CurrentFrameId != null && ticket.CurrentFrameId != _lastResultFrame && ticket.CurrentFrameTime > LastResultTime)
                    _reviewableCorrections.Add(q.requirement_id);
                if (breach || (!historical && !HasLatchedViolation)) _results[q.requirement_id] = observation;
                if (breach)
                {
                    var violations = q.is_global ? _globalViolations : _localViolations;
                    if (!violations.ContainsKey(q.requirement_id))
                        violations[q.requirement_id] = Add("rule_violation", q.requirement_id, status, "VLM", reason);
                }
            }
            if (ticket.Lane == VerificationLane.Static && !TracksAttemptInRoi)
            {
                LastResultTime = ticket.CurrentFrameTime;
                _lastResultFrame = ticket.CurrentFrameId;
                UpdateCandidate(ticket.CurrentFrameTime);
            }
            DelayPostconditionRecheck(ticket, receivedAt);
            // A valid reply may omit process verdicts. Retry the window when a supplied verdict has invalid evidence.
            if (ticket.Lane == VerificationLane.Temporal)
            {
                bool complete = scopeKnown && incoming.Values.All(item =>
                    (roiReady && firstExecution < 0 && item.requirement_id != _initiation.requirement_id) ||
                    (!string.IsNullOrWhiteSpace(item.reason) && (_manual.Contains(item.requirement_id) ||
                        ticket.Observations.ContainsKey(item.requirement_id))));
                if (complete) _lastProcessTime = Math.Max(_lastProcessTime, ticket.CurrentFrameTime);
                ResolveWindow(ticket, complete);
                if (roiWindow)
                {
                    // Finish processing this window before changing phase, so a witnessed
                    // violation always takes precedence over a simultaneous end.
                    if (roiReady && firstExecution >= 0 && (complete || HasLatchedViolation))
                    {
                        var active = Result(_initiation.requirement_id);
                        Add("attempt_started", _initiation.requirement_id, Yes, "VLM", active.reason, active.frame_ids);
                        Phase = ActionCheckPhase.InProgress; Revision++;
                    }
                    if (HasLatchedViolation) BlockAttempt();
                    else if (complete && Phase == ActionCheckPhase.InProgress &&
                        ticket.Observations.TryGetValue(_end.requirement_id, out var end) && end.status == Yes)
                        RecordBoundary(_end, ticket);
                    else if (ResultCheckRequested)
                        FinishRequestedResult();
                    return true;
                }
                if (HasLatchedViolation) { BlockAttempt(); return true; }
            }
            if (Phase == ActionCheckPhase.Preconditions) ProgressPreconditions();
            else if (UsesTiming || HasViolationChecks) ProgressAttempt(ticket, cue, unclear, firstExecution);
            if (ticket.Revision != Revision) _pending.Clear();
            RetireIfReady();
            return true;
        }

        void DelayPostconditionRecheck(ActionVerificationTicket ticket, double? receivedAt)
        {
            if (!ticket.SeparateProcessEvidence || !receivedAt.HasValue || ticket.CurrentFrameId == null ||
                double.IsNaN(receivedAt.Value) || double.IsInfinity(receivedAt.Value) ||
                receivedAt.Value < ticket.CurrentFrameTime ||
                !ticket.Checks.Any(q => q.category == "postcondition" &&
                    ticket.Observations.TryGetValue(q.requirement_id, out var outcome) && outcome.status == Unknown)) return;
            _postconditionResumeAt = receivedAt.Value + PostconditionRecheckDelay;
            // Earlier state replies were already retired by capture time. Retire the other
            // state captures from this interval, including an acquisition still in progress.
            _pending.RemoveWhere(t => t.Lane != VerificationLane.Temporal &&
                t.Checks.Any(q => q.category == "postcondition") &&
                (t.CurrentFrameId == null || t.CurrentFrameTime <= receivedAt.Value));
        }

        public bool IsCurrent(ActionVerificationTicket t) => t != null &&
            _pending.Contains(t) && Revision == t.Revision && t.AttemptId == AttemptId && t.FrameScope == FrameScope &&
            !Completed && t.ActionId == CurrentAction.action_id && t.Phase == Phase.ToString();

        bool ValidFrameReferences(ActionVerificationTicket ticket, ActiveActionCheck check, string[] ids, int usableFrames, int from)
        {
            if (ticket.CurrentFrameId == null) return !UsesTiming && !check.IsViolationOnly; // Legacy pure session checks.
            if (ids == null || ids.Length == 0 || ids.Distinct().Count() != ids.Length) return false;
            if (!check.UsesRecentFrames) return ids.Length == 1 && ids[0] == ticket.CurrentFrameId &&
                (check.category != "postcondition" || (ticket.CurrentFrameId != _lastResultFrame && ticket.CurrentFrameTime > LastResultTime));
            if (!ids.All(id => ticket.RecentFrameIds.Skip(from).Take(usableFrames - from).Contains(id))) return false;
            bool roiStart = TracksAttemptInRoi && check == _initiation;
            bool pair = (check.IsTiming && !roiStart) || check == _activity;
            if (!pair && !check.IsViolationOnly && !roiStart) return true;
            if ((pair && ids.Length != 2) || ticket.RecentFrameTimes.Length != ticket.RecentFrameIds.Length) return false;
            double previous = double.NegativeInfinity;
            foreach (string id in ids)
            {
                double time = ticket.RecentFrameTimes[Array.IndexOf(ticket.RecentFrameIds, id)];
                if (time < ObserveFrom || time <= previous) return false;
                previous = time;
            }
            return true;
        }

        void ProgressAttempt(ActionVerificationTicket ticket, ActiveActionCheck cue, bool unclear, int firstExecution)
        {
            if (HasLatchedViolation)
            {
                ResetTimingRecovery();
                ClearCorrections();
                Phase = ActionCheckPhase.NeedsCorrection; Revision++;
                return;
            }
            if (!DependenciesMet()) return;
            if (cue != null) ProgressTiming(ticket, cue, unclear, firstExecution);
            else if (AfterEnd)
            {
                // Hand-tracked actions ask for a manual recheck on the first definite failure.
                // Other timing plans still require two consecutive contradictions of the same check.
                var failures = _posts.Where(q => Result(q.requirement_id)?.status == No).Select(q => q.requirement_id).ToArray();
                foreach (var id in _corrections.Keys.Where(id => Result(id)?.status == Yes).ToArray())
                    ResolveCorrection(id, "VLM");
                foreach (var id in failures.Where(id => (TracksAttemptInRoi || _previousFailures.Contains(id)) && !_corrections.ContainsKey(id)))
                {
                    var evidence = TracksAttemptInRoi ? new[] { ticket.CurrentFrameId } : new[] { _lastResultFrame, ticket.CurrentFrameId };
                    _corrections[id] = Add("correction_needed", id, No, "session", Result(id).reason,
                        evidence);
                    Revision++;
                }
                if (Phase == ActionCheckPhase.AttemptEnded && _corrections.Count > 0)
                {
                    // Start a separate observation window for corrective manipulation.
                    ResetFrameScope();
                    ObserveFrom = ticket.CurrentFrameTime;
                    Phase = ActionCheckPhase.NeedsCorrection;
                }
                _previousFailures.Clear();
                _previousFailures.UnionWith(failures);
                _lastResultFrame = ticket.CurrentFrameId;
                LastResultTime = Math.Max(LastResultTime, ticket.CurrentFrameTime);
                FinishCorrectionIfReady();
            }
        }

        void ProgressTiming(ActionVerificationTicket ticket, ActiveActionCheck cue, bool unclear, int firstExecution)
        {
            var status = Result(cue.requirement_id).status;
            if (status == Yes)
            {
                RecordBoundary(cue, ticket);
                // A short attempt may start and finish within one expanded window.
                if (cue == _initiation && ticket.Checks.Contains(_end) && Result(_end.requirement_id).status == Yes)
                    RecordBoundary(_end, ticket);
                return;
            }
            if (status == No)
            {
                if (TimingRecovery) Revision++;
                ResetTimingRecovery();
                return;
            }
            if (!unclear || ticket.CurrentFrameId == null)
            {
                BreakTimingSequence();
                return;
            }
            if (ticket.CurrentFrameId == _lastTimingFrame || ticket.CurrentFrameTime <= _lastTimingTime) return;
            _lastTimingFrame = ticket.CurrentFrameId;
            _lastTimingTime = ticket.CurrentFrameTime;
            if (!TimingRecovery)
            {
                if (!ticket.RecentFrameTimes.Any(time => time < ticket.CurrentFrameTime)) return;
                if (++_unknownCount >= UnknownsBeforeRecovery)
                {
                    TimingRecovery = true;
                    Revision++;
                    Add("timing_recovery_started", cue.requirement_id, Unknown, "session",
                        "Repeated unclear timing observations. Checking additional evidence in the next window.");
                }
                return;
            }
            if (cue == _initiation)
            {
                if (firstExecution < 0) return;
                var evidence = Result(_activity.requirement_id)?.status == Yes ? _activity : _end;
                Add("initiation_missed", cue.requirement_id, Unknown, "session",
                    "Onset was not observed. Active manipulation was visible in the attempt window.", Result(evidence.requirement_id).frame_ids);
                EnterExecution(ticket, firstExecution);
                if (_end != null && Result(_end.requirement_id).status == Yes) RecordBoundary(_end, ticket);
                return;
            }

            // An end-only plan enters InProgress without any prior evidence of execution.
            if (!_executionSeen)
            {
                if (Result(_activity.requirement_id)?.status == Yes)
                {
                    _executionSeen = true;
                    ObserveFrom = ticket.RecentFrameTimes[Array.IndexOf(ticket.RecentFrameIds, Result(_activity.requirement_id).frame_ids[0])];
                    Add("execution_observed", _activity.requirement_id, Yes, "VLM", Result(_activity.requirement_id).reason);
                    Revision++;
                }
                return;
            }
            if (Result(_release.requirement_id)?.status != Yes) { _releaseFrame = null; return; }
            if (_releaseFrame == null) { _releaseFrame = ticket.CurrentFrameId; return; }
            Add("end_inferred", cue.requirement_id, Unknown, "session",
                "The transition was missed. Two subsequent views showed visible disengagement after execution.",
                new[] { _releaseFrame, ticket.CurrentFrameId });
            FinishAttempt(ticket);
        }

        void BreakTimingSequence()
        {
            _unknownCount = 0;
            _releaseFrame = null;
        }

        void ResetTimingRecovery()
        {
            BreakTimingSequence();
            _lastTimingFrame = null;
            _lastTimingTime = double.NegativeInfinity;
            if (!TimingRecovery) return;
            TimingRecovery = false;
            foreach (var post in _posts) _results.Remove(post.requirement_id);
        }

        void ClearCorrections()
        {
            _corrections.Clear();
            _reviewableCorrections.Clear();
        }

        void ResolveCorrection(string id, string source)
        {
            if (!_corrections.Remove(id)) return;
            _reviewableCorrections.Remove(id);
            Add("result_corrected", id, Yes, source, Result(id).reason);
            Revision++;
        }

        void FinishCorrectionIfReady()
        {
            if (!RecheckingResult || _corrections.Count != 0 || !_posts.All(CheckAccepted)) return;
            Phase = ActionCheckPhase.AttemptEnded; Revision++;
        }

        void RecordBoundary(ActiveActionCheck cue, ActionVerificationTicket ticket)
        {
            bool start = cue.category == AttemptCondition.Initiation;
            var result = Result(cue.requirement_id);
            Add(start ? "attempt_started" : "attempt_ended", cue.requirement_id, Yes,
                ticket == null ? "human_confirmation" : "VLM", result.reason, result.frame_ids);
            if (start) EnterExecution(ticket, ticket == null ? 0 : Array.IndexOf(ticket.RecentFrameIds, result.frame_ids[1]));
            else FinishAttempt(ticket);
        }

        void EnterExecution(ActionVerificationTicket ticket, int firstExecution)
        {
            // Retain samples taken during inference, but exclude all pre-start observations.
            if (ticket == null)
            {
                ResetFrameScope();
                foreach (var q in _execution) _results.Remove(q.requirement_id);
                if (_end != null) _results.Remove(_end.requirement_id);
            }
            else
            {
                ResetTimingRecovery();
                ObserveFrom = ticket.RecentFrameTimes[firstExecution];
                if (ticket.TimingRecovery && _end == null)
                {
                    _lastResultFrame = ticket.CurrentFrameId;
                    LastResultTime = ticket.CurrentFrameTime;
                }
            }
            _executionSeen = true;
            Phase = ActionCheckPhase.InProgress; Revision++;
        }

        void FinishAttempt(ActionVerificationTicket ticket)
        {
            ResetFrameScope();
            _lastResultFrame = ticket?.CurrentFrameId;
            LastResultTime = ticket?.CurrentFrameTime ?? double.NegativeInfinity;
            Phase = ActionCheckPhase.AttemptEnded; Revision++;
        }

        public void RequestResultCheck(double observedAt)
        {
            if (!CanRequestResultCheck) throw new InvalidOperationException("This action is not awaiting an execution boundary.");
            _manualEndTime = observedAt;
            if (!TemporalBusy) FinishRequestedResult();
        }

        void FinishRequestedResult()
        {
            double observedAt = _manualEndTime.Value;
            Add("attempt_ended", _end.requirement_id, Yes, "human_confirmation", "The operator requested verification of the result.");
            Invalidate();
            FinishAttempt(null);
            ObserveFrom = LastResultTime = observedAt;
        }

        public void Fail(ActionVerificationTicket ticket, string reason)
        {
            if (!IsCurrent(ticket)) return;
            _pending.Remove(ticket);
            if (ticket.Lane == VerificationLane.Temporal)
            {
                ResolveWindow(ticket, false);
                if (HasLatchedViolation) { BlockAttempt(); return; }
                if (TracksAttemptInRoi && ResultCheckRequested) { FinishRequestedResult(); return; }
                if (ticket.CurrentFrameTime < _lastProcessTime) return;
            }
            if (ticket.Lane == VerificationLane.Static) CandidateTime = _processCutoffThrough = null;
            _previousFailures.Clear();
            _reviewableCorrections.Clear();
            BreakTimingSequence();
            foreach (var q in ticket.Checks.Where(q => !_manual.Contains(q.requirement_id)))
            {
                if (RecheckingResult && q.UsesRecentFrames) continue;
                if (ticket.SeparateProcessEvidence && q.IsProcess) _results.Remove(q.requirement_id);
                else _results[q.requirement_id] = new ActionCheckResult { requirement_id = q.requirement_id, status = Unknown, reason = reason };
            }
        }

        public void Confirm(string id, bool notApplicable = false, double observedAt = 0)
        {
            var check = DisplayChecks.FirstOrDefault(q => q.requirement_id == id) ?? throw new ArgumentException("Not an active requirement: " + id);
            if (check.IsViolationOnly) throw new InvalidOperationException("An event observation cannot be confirmed as compliance.");
            if (!CanConfirmRequirement(id) || (check.IsTiming && !DependenciesMet()))
                throw new InvalidOperationException("Resolve the blocked attempt before confirming this check.");
            if (notApplicable && string.IsNullOrWhiteSpace(check.applicability_condition)) throw new ArgumentException("This check is unconditional.");
            Invalidate();
            var status = notApplicable ? NotApplicable : Yes;
            _manual.Add(id);
            _results[id] = new ActionCheckResult { requirement_id = id, status = status, reason = "Explicit operator confirmation; not a model observation." };
            if (check.IsTiming) { RecordBoundary(check, null); return; }
            Add("requirement_confirmed", id, status, "human_confirmation", check.condition);
            _previousFailures.Remove(id);
            if (RecheckingResult)
            {
                ResolveCorrection(id, "human_confirmation");
                FinishCorrectionIfReady();
            }
            else
            {
                UpdateCandidate(observedAt);
                ProgressPreconditions();
            }
        }

        public void ConfirmApplicability(bool applies)
        {
            if (!CheckingApplicability) throw new InvalidOperationException("This action is not awaiting applicability.");
            Invalidate(); SetApplicability(applies ? "applies" : NotApplicable, "human_confirmation", "Explicit operator assessment of the source condition.");
        }
        public bool CanConfirmActionCompletion => CheckingResult && !HasLatchedViolation &&
            (Procedure.linear_execution || !PendingViolationCheck) && Applicability == "applies" &&
            RequiresManualConfirmation && !ActionCompletionConfirmed && DependenciesMet();
        public void ConfirmActionCompletion() => ConfirmActionCompletion(0);
        public void ConfirmActionCompletion(double observedAt) => ConfirmActionCompletion(observedAt, false);
        // automatic: the app has manual confirmation turned off, so nobody was asked.
        public void ConfirmActionCompletion(double observedAt, bool automatic)
        {
            if (!CanConfirmActionCompletion)
                throw new InvalidOperationException("This Action is not ready for manual completion.");
            if (!Procedure.linear_execution) Invalidate();
            ActionCompletionConfirmed = true;
            double verificationTime = HasStaticChecks && !double.IsNegativeInfinity(LastResultTime) &&
                !_posts.Any(q => _manual.Contains(q.requirement_id)) ? LastResultTime : observedAt;
            UpdateCandidate(verificationTime);
            RetireIfReady();
            var items = ManualConfirmationItems;
            if (automatic) Add("action_completion_confirmed", "", Yes, "auto_confirmation",
                "Manual confirmation is turned off; confirmed automatically at the end of the attempt.");
            else Add("action_completion_confirmed", "", Yes, "human_confirmation", items.Length == 0
                ? "Operator confirmed the Action; no image completion claim was generated."
                : "Operator confirmed: " + string.Join(" | ", items));
        }
        void SetApplicability(string value, string source, string reason)
        {
            if (value == Unknown) return;
            _pending.Clear();
            Applicability = value;
            Add("applicability_confirmed", "", value, source, reason);
            Phase = value == NotApplicable ? ActionCheckPhase.Completion : HasPreconditions ? ActionCheckPhase.Preconditions : MonitoringPhase;
            Revision++;
        }
        void ProgressPreconditions()
        {
            if (Phase != ActionCheckPhase.Preconditions || CheckingApplicability || !DependenciesMet() || !CurrentChecks.All(q => Accepted(Result(q.requirement_id)?.status))) return;
            foreach (var q in CurrentChecks) Add("precondition_confirmed", q.requirement_id, Result(q.requirement_id).status,
                _manual.Contains(q.requirement_id) ? "human_confirmation" : "VLM", Result(q.requirement_id).reason);
            Phase = MonitoringPhase; Revision++; // A fresh subsequent frame is required for the new phase.
        }

        public void Advance()
        {
            if (!CanAdvance) throw new InvalidOperationException("All current checks and dependencies must be confirmed before advancing.");
            string status = Applicability == NotApplicable ? NotApplicable : "completed";
            foreach (var q in DisplayChecks.Where(q => !q.IsViolationOnly && !_manual.Contains(q.requirement_id)))
                Add("requirement_confirmed", q.requirement_id, Result(q.requirement_id).status, "VLM", Result(q.requirement_id).reason);
            _finished[CurrentAction.action_id] = status;
            Add("action_finished", "", status, "session", "Accepted current checks; this records progression, not persistent world state.");
            Invalidate();
            if (_finished.Count == _actions.Length) { Phase = ActionCheckPhase.Completed; return; }
            ActionIndex = Array.FindIndex(_actions, a => !_finished.ContainsKey(a.action_id)); StartAction();
        }

        public void SelectConditionalAction(string id)
        {
            var action = ConditionalActions.FirstOrDefault(a => a.action_id == id) ?? throw new ArgumentException("Not a pending conditional action.");
            if (_localViolations.Count > 0 || _globalViolations.Count > 0) throw new InvalidOperationException("Resolve or explicitly restart the failed attempt before switching.");
            Invalidate(); _finished.Remove(id); ActionIndex = Array.IndexOf(_actions, action); StartAction();
            Add("action_selected", "", Unknown, "human_confirmation", "Selection establishes context, not action completion.");
        }

        public void RetryCurrentAction()
        {
            if (Completed) throw new InvalidOperationException("Restart the completed procedure first.");
            Add("action_restarted", "", Unknown, "human_confirmation", "Previous failures remain in session history.");
            Invalidate(); StartAction(); // Local rule violations reset; global violations remain latched.
        }
        public void ResumeAttempt()
        {
            if (!CanResumeAttempt) throw new InvalidOperationException("Only an ended, unblocked attempt can resume.");
            Invalidate(); ResetFrameScope();
            ClearCorrections();
            foreach (var q in DisplayChecks.Concat(new[] { _end }))
            {
                _results.Remove(q.requirement_id); _manual.Remove(q.requirement_id);
            }
            ActionCompletionConfirmed = false;
            _executionSeen = true;
            Phase = ActionCheckPhase.InProgress;
            Add("attempt_resumed", "", Unknown, "human_confirmation", "The operator is still working on the same attempt.");
        }
        public void Restart()
        {
            Invalidate(); _finished.Clear(); _globalViolations.Clear(); ActionIndex = 0; RunId = Guid.NewGuid().ToString("N");
            Add("procedure_restarted", "", Unknown, "human_confirmation", "A new run was explicitly started.");
            StartAction();
        }
        public void Invalidate()
        {
            Revision++; _pending.Clear(); _windows.Clear(); _processCutoffThrough = null;
            _manualEndTime = null;
        }
        public void RefreshAfterPause()
        {
            Invalidate(); ResetFrameScope(keepResultBoundary: AfterEnd); _reviewableCorrections.Clear();
            bool preserveExecution = AfterEnd || HasLatchedViolation;
            foreach (var id in _results.Keys.Where(id => !preserveExecution || !_execution.Any(q => q.requirement_id == id)).ToArray())
            { _results.Remove(id); _manual.Remove(id); }
            ActionCompletionConfirmed = false;
            // Preserve phase and latched violations: returning to an earlier precondition after
            // performing an action (e.g. an empty tray) would require undoing the user's work.
        }
        void StartAction()
        {
            _results.Clear(); _manual.Clear(); _localViolations.Clear(); ClearCorrections(); ActionCompletionConfirmed = false;
            AttemptId = Guid.NewGuid().ToString("N");
            ResetFrameScope();
            var a = CurrentAction;
            _initiation = _timing[a.action_id].SingleOrDefault(c => c.category == AttemptCondition.Initiation);
            _end = _timing[a.action_id].SingleOrDefault(c => c.category == AttemptCondition.End);
            _activity = _timing[a.action_id].SingleOrDefault(c => c.category == ActiveActionCheck.Activity);
            _release = _timing[a.action_id].SingleOrDefault(c => c.category == ActiveActionCheck.Released);
            _executionSeen = false;
            _posts = a.postconditions.Select(q => Check(q, "postcondition")).ToArray();
            _rules = a.error_criteria.Select(e => Check(e, false))
                .Concat(Procedure.procedure_error_criteria.Where(e => e.relevant_action_ids.Contains(a.action_id)).Select(e => Check(e, true))).ToArray();
            // Both groups share images and a request. Only the two-sided rules require positive confirmation.
            _execution = _rules.Concat(_events[a.action_id]).ToArray();
            Applicability = string.IsNullOrWhiteSpace(CurrentAction.applicability_condition) ? "applies" : Unknown;
            Phase = Applicability == Unknown || HasPreconditions ? ActionCheckPhase.Preconditions : MonitoringPhase;
        }
        void ResetFrameScope(bool keepResultBoundary = false)
        {
            ResetTimingRecovery();
            TemporalThrough = _lastProcessTime = _postconditionResumeAt = double.NegativeInfinity;
            CandidateTime = _processCutoffThrough = null;
            _manualEndTime = null;
            FrameScope = RunId + "/" + CurrentAction.action_id + "/" + AttemptId + "/" + Guid.NewGuid().ToString("N");
            _previousFailures.Clear();
            if (keepResultBoundary)
            {
                ObserveFrom = LastResultTime;
                return;
            }
            ObserveFrom = LastResultTime = double.NegativeInfinity;
            _lastResultFrame = null;
        }
        ActionCheckPhase MonitoringPhase => _initiation != null ? ActionCheckPhase.Ready :
            _end != null ? ActionCheckPhase.InProgress : ActionCheckPhase.Completion;
        bool HasPreconditions => CurrentAction.preconditions.Length > 0 || RequiredSupplies.Count > 0;
        ActionHistoryEvent Add(string type, string id, string status, string source, string reason, string[] frames = null)
        {
            var entry = new ActionHistoryEvent {
                run_id = RunId, attempt_id = AttemptId, at_utc = DateTime.UtcNow.ToString("o"), event_type = type,
                step_id = CurrentStep.step_id, action_id = CurrentAction.action_id, requirement_id = id,
                status = status, source = source, reason = reason,
                frame_ids = (frames ?? Result(id)?.frame_ids)?.ToArray() ?? Array.Empty<string>() };
            _history.Add(entry);
            return entry;
        }
    }
}
