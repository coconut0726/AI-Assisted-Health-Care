using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HomeCare.AR;
using HomeCare.Guidance;
using HomeCare.Procedures;
using HomeCare.Procedures.Actions;
using UnityEngine;

namespace AHC.VR
{
    [RequireComponent(typeof(AfterStepCamera))]
    public sealed class ActionGuidanceSession : MonoBehaviour
    {
        public TextAsset procedureJson;
        public TextAsset[] examples = Array.Empty<TextAsset>();
        public string bridgeEndpoint = "http://127.0.0.1:8765/verify";
        [Tooltip("Require the bridge to be routed to Qwen/Ollama; an accidental cloud selection is rejected before forwarding.")]
        public bool localOnly = true;
        public bool autoVerify = true;
        [Min(0.1f)] public float verificationInterval = 1f;
        [Tooltip("Advance once ALL current checks, dependencies and any required human confirmation pass. Also advances explicitly inapplicable Actions.")]
        public bool autoAdvance;
        [Tooltip("Automatically skip a conditional Action once it is explicitly not applicable and progression is allowed. Unknown never skips.")]
        public bool autoSkipNotApplicable;
        [Header("Recent frames for execution rules")]
        [Min(0.2f)] public float ruleFrameInterval = 1f;
        [Range(2, 10)] public int maxRuleFrames = 6;
        [Min(160)] public int ruleFrameMaxWidth = 640;
        [Header("Objects and spatial guidance")]
        [Tooltip("Locate named items/targets once after preparation. Find items refreshes their positions manually. This adds one VLM request per Action.")]
        public bool autoLocateItems = true;
        public Material lineMaterial;
        [Header("Care plan from the cloud")]
        [Tooltip("Load the latest plan the nurse saved on the phone. The procedure JSON above is used until it arrives, and when the server and the offline copy are both unavailable.")]
        public bool loadFromCloud = true;
        public string cloudUrl = "https://care-plan-751280443418.us-east1.run.app";
        public string patientId = "james";
        public ActionRequirementSession Session { get; private set; }
        public AfterStepCamera CameraSource { get; private set; }
        public HandRoiCapture RoiCapture { get; private set; }
        public string Status { get; private set; }
        public string LoadError { get; private set; }
        public string LastProvider { get; private set; }
        /// <summary>Where the current plan came from, for the panel ("Cloud plan v3", "Bundled: …").</summary>
        public string PlanSource { get; private set; }
        public string CloudError { get; private set; }
        public bool CloudLoading { get; private set; }
        public string ReportPath { get; private set; }
        public string SkippedActionNotice { get; private set; }
        public string SupplyGuidanceStatus { get; private set; }
        public bool Started { get; private set; }
        public bool Paused { get; private set; }
        public bool InFlight { get; private set; }
        public event Action Changed;
        readonly VerificationPollingSchedule _polling = new();
        CancellationTokenSource _cancellation;
        int _generation;
        bool _applicationPaused;
        ObjectDetectionGuidance _supplyGuidance;
        object[] _supplyLocations = Array.Empty<object>();
        readonly List<object> _supplyObservations = new();
        string _locatedAction;
        bool _locatingItems;
        readonly ActionFrameWindow _ruleFrames = new();
        readonly SemaphoreSlim _cameraLock = new(1, 1);
        readonly List<object> _verificationWindows = new();
        CancellationTokenSource _historyCancellation;
        bool _samplingHistory;
        double _nextRuleFrameAt;
        string _ruleCaptureError;
        int _frameSequence;
        public string RuleWindowStatus => !NeedsRuleWindow ? null : _ruleCaptureError != null ? "Recent-view capture is unavailable."
            : _ruleFrames.Count < 2 ? "Collecting recent views for the execution-rule check."
            : "Execution-rule observations span " + _ruleFrames.SpanSeconds.ToString("0.0") + " s.";
        bool NeedsRuleWindow => Session != null && !Session.Completed && Session.Phase == ActionCheckPhase.Completion &&
            Session.Applicability == "applies" && Session.CurrentChecks.Any(q => q.category == "error_compliance");
        public bool CanFindItems => Started && !Paused && !_applicationPaused && !InFlight && Session != null && !Session.Completed &&
            Session.Phase == ActionCheckPhase.Completion && Session.Applicability == "applies" &&
            !Session.HasLatchedViolation && Session.DependenciesMet();

        void Awake()
        {
            CameraSource = GetComponent<AfterStepCamera>();
            RoiCapture = TryGetComponent<HandRoiCapture>(out var roi) ? roi : gameObject.AddComponent<HandRoiCapture>();
            _supplyGuidance = TryGetComponent<ObjectDetectionGuidance>(out var guidance) ? guidance : gameObject.AddComponent<ObjectDetectionGuidance>();
            var rig = FindAnyObjectByType<OVRCameraRig>();
            var head = rig != null && rig.centerEyeAnchor != null ? rig.centerEyeAnchor : Camera.main != null ? Camera.main.transform : transform;
            _supplyGuidance.Init(CameraSource, lineMaterial, head);
            Load(procedureJson);
            if (loadFromCloud) ReloadFromCloud();
        }
        void OnDisable() { Cancel(); ResetRuleFrames(); ClearSupplyGuidance(); Session?.RefreshAfterPause(); _polling.Stop(); Save(); }
        void OnDestroy() { _cancellation?.Cancel(); _cancellation?.Dispose(); _historyCancellation?.Cancel(); _historyCancellation?.Dispose(); }
        void OnApplicationPause(bool paused)
        {
            _applicationPaused = paused;
            if (!Started || Session == null || Session.Completed) return;
            Cancel(); ResetRuleFrames(); ClearSupplyGuidance(); _polling.Stop();
            if (paused) { Session.RefreshAfterPause(); Status = "Application paused; current checks will be refreshed on return."; Save(); }
            else { Status = PhaseHint(); _polling.Start(Time.realtimeSinceStartupAsDouble, Interval); }
            Changed?.Invoke();
        }
        public void Load(TextAsset asset)
        {
            procedureJson = asset;
            _cloudRequest++; // a pending cloud reply must not replace a case picked by hand
            LoadText(asset == null ? null : asset.text, asset == null ? null : "Bundled: " + asset.name);
        }

        void LoadText(string json, string source)
        {
            Cancel(); ResetRuleFrames(); ClearSupplyGuidance(); Started = false; Paused = false; _polling.Stop();
            _supplyObservations.Clear(); _verificationWindows.Clear();
            Session = null; LoadError = null; ReportPath = null; SkippedActionNotice = null; PlanSource = source;
            try
            {
                if (json == null) throw new ArgumentException("Assign an Action-flow procedure JSON.");
                Session = new ActionRequirementSession(ActionProcedureJson.Parse(json));
                Status = "Ready. Begin the procedure to start phase-aware checks.";
            }
            catch (Exception e) { LoadError = e.Message; Status = "Could not load the Action procedure: " + e.Message; }
            Changed?.Invoke();
        }

        int _cloudRequest;

        /// <summary>Fetches the latest plan from the care-plan server and uses it if no session has started yet.</summary>
        public async void ReloadFromCloud()
        {
            if (Started) return;
            int request = ++_cloudRequest;
            CloudLoading = true; CloudError = null; Changed?.Invoke();
            try
            {
                var plan = await CarePlanCloud.FetchAsync(cloudUrl, patientId, CarePlanCloud.LoadToken(), destroyCancellationToken);
                if (request != _cloudRequest || Started || this == null) return;
                LoadText(plan.ProcedureJson, plan.Label);
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                if (request != _cloudRequest || this == null) return;
                CloudError = e.Message;
                Debug.LogWarning("Could not load the care plan from the cloud: " + e.Message);
            }
            finally
            {
                if (request == _cloudRequest && this != null) { CloudLoading = false; Changed?.Invoke(); }
            }
        }
        public void Begin()
        {
            if (Session == null) return;
            Started = true; Paused = false;
            ReportPath = Path.Combine(Application.persistentDataPath, "ActionFlowReports", DateTime.UtcNow.ToString("yyyyMMdd_HHmmss") + "_" + Session.RunId + ".json");
            _polling.Start(Time.realtimeSinceStartupAsDouble, Interval);
            Status = PhaseHint(); Save(); Changed?.Invoke();
        }
        float Interval => float.IsNaN(verificationInterval) || float.IsInfinity(verificationInterval) ? 1f : Mathf.Max(0.1f, verificationInterval);
        bool HasImageChecks => Session != null && !Session.Completed &&
            (Session.Phase == ActionCheckPhase.Applicability || Session.CurrentChecks.Length != 0);
        void Update()
        {
            if (Started && !Paused && !_applicationPaused && !InFlight && Session?.ShouldAutoAdvance(autoAdvance, autoSkipNotApplicable) == true)
            {
                Next();
                return;
            }
            UpdateRuleSampling();
            if (autoLocateItems && CanFindItems && !Session.CanAdvance && _locatedAction != Session.RunId + ":" + Session.CurrentAction.action_id &&
                new ActionObjectGuidance(Session.CurrentAction).HasNamedObjects)
            {
                FindItems();
                return;
            }
            if (!Started || Paused || _applicationPaused || !HasImageChecks || !autoVerify || Session.Applicability == ActionRequirementSession.NotApplicable)
            { _polling.Stop(); return; }
            double now = Time.realtimeSinceStartupAsDouble;
            if (!_polling.Running) _polling.Start(now, Interval);
            if (_polling.TryConsumeTick(now, Interval, !InFlight)) VerifyNow();
        }

        void EnsureRuleScope()
        {
            if (!Started || Paused || _applicationPaused || !NeedsRuleWindow)
            { if (_ruleFrames.ScopeId != null) ResetRuleFrames(); return; }
            string prefix = Session.RunId + "/" + Session.CurrentAction.action_id + "/";
            if (_ruleFrames.ScopeId != null && _ruleFrames.ScopeId.StartsWith(prefix, StringComparison.Ordinal)) return;
            ResetRuleFrames(); _ruleFrames.Reset(prefix + Guid.NewGuid().ToString("N"));
            _historyCancellation = CancellationTokenSource.CreateLinkedTokenSource(destroyCancellationToken);
        }

        void ResetRuleFrames()
        {
            _historyCancellation?.Cancel(); _historyCancellation?.Dispose(); _historyCancellation = null;
            _ruleFrames.Reset(null); _nextRuleFrameAt = 0; _ruleCaptureError = null;
        }

        void UpdateRuleSampling()
        {
            EnsureRuleScope();
            double now = Time.realtimeSinceStartupAsDouble;
            if (_ruleFrames.ScopeId == null || _samplingHistory || now < _nextRuleFrameAt) return;
            double interval = float.IsNaN(ruleFrameInterval) || float.IsInfinity(ruleFrameInterval) ? 1 : Math.Max(0.2, ruleFrameInterval);
            _nextRuleFrameAt = now + interval;
            CaptureRuleFrame(_ruleFrames.ScopeId, _historyCancellation.Token);
        }

        async void CaptureRuleFrame(string scope, CancellationToken cancellation)
        {
            _samplingHistory = true;
            try
            {
                var frame = await CaptureSessionFrame(cancellation, history: true);
                cancellation.ThrowIfCancellationRequested();
                if (scope != _ruleFrames.ScopeId || !NeedsRuleWindow) return;
                _ruleFrames.Add(Observation(frame, scope)); _ruleCaptureError = null;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception e)
            {
                if (scope == _ruleFrames.ScopeId && _ruleCaptureError != e.Message)
                { _ruleCaptureError = e.Message; Debug.LogWarning("[ActionFlow] Recent-frame capture: " + e.Message, this); }
            }
            finally { _samplingHistory = false; if (this != null) Changed?.Invoke(); }
        }

        async Task<CapturedFrame> CaptureSessionFrame(CancellationToken cancellation, bool history = false)
        {
            await _cameraLock.WaitAsync(cancellation);
            try
            {
                int width = history ? Mathf.Clamp(ruleFrameMaxWidth, 160, 1280) : 0;
                return RoiCapture != null && RoiCapture.isActiveAndEnabled
                    ? await RoiCapture.CaptureAsync(cancellation, includeFullImage: true, fullImageMaxWidth: width, includeHandRois: !history)
                    : await CameraSource.CaptureFrameAsync(cancellation, width);
            }
            finally { _cameraLock.Release(); }
        }

        ActionObservationFrame Observation(CapturedFrame frame, string scope) => new()
        { FrameId = "f" + Interlocked.Increment(ref _frameSequence), ScopeId = scope, CapturedAtUtc = frame.CapturedAtUtc,
            CapturedAtRealtime = frame.CapturedAtRealtime, Jpeg = frame.Jpeg };

        public async void VerifyNow()
        {
            if (!Started || Paused || _applicationPaused || InFlight || !HasImageChecks || Session.Applicability == ActionRequirementSession.NotApplicable) return;
            var session = Session; int generation = _generation;
            _cancellation ??= new CancellationTokenSource();
            var cancellation = _cancellation.Token;
            var ticket = session.BeginVerification();
            InFlight = true; Status = "Checking " + ticket.Phase + "…"; Changed?.Invoke();
            try
            {
                // The verifier still receives the full image; hand crops are available separately for HOI.
                EnsureRuleScope();
                var frame = await CaptureSessionFrame(cancellation);
                cancellation.ThrowIfCancellationRequested();
                var supplies = ActionSupplyChecks.Supplies(ticket);
                // Sample against this frame's camera pose before waiting for model inference.
                var geometry = supplies.Length > 0 ? _supplyGuidance.CaptureGeometry(frame) : null;
                bool hasRules = ticket.Checks.Any(q => q.category == "error_compliance");
                string scope = hasRules ? _ruleFrames.ScopeId : session.RunId + "/" + ticket.ActionId + "/current";
                var current = Observation(frame, scope);
                if (hasRules) _ruleFrames.Add(current);
                var window = hasRules ? _ruleFrames.Snapshot(current.CapturedAtRealtime, Mathf.Clamp(maxRuleFrames, 2, 10)) : Array.Empty<ActionObservationFrame>();
                string request = ActionVerificationProtocol.CreateRequest(session, ticket, current, window);
                string envelope = await VerificationBridgeClient.PostAsync(bridgeEndpoint, request, cancellation, localOnly ? "local" : null);
                cancellation.ThrowIfCancellationRequested();
                if (generation != _generation || session != Session || !isActiveAndEnabled) return;
                var reply = ActionVerificationProtocol.Parse(envelope);
                if (session.Accept(ticket, reply))
                {
                    _verificationWindows.Add(new { request_id = ticket.RequestId, action_id = ticket.ActionId, phase = ticket.Phase,
                        current_frame_id = current.FrameId, frames = window.Concat(new[] { current }).GroupBy(f => f.FrameId).Select(g => g.First())
                            .Select(f => new { frame_id = f.FrameId, captured_at_utc = f.CapturedAtUtc }).ToArray() });
                    if (supplies.Length > 0)
                    {
                        ClearSupplyGuidance();
                        if (reply.supply_boxes.Length > 0 && session.RequiredSupplies.All(q => session.Result(q.requirement_id)?.status == ActionRequirementSession.Yes))
                        {
                            var names = supplies.ToDictionary(q => q.requirement_id, q => q.object_query);
                            _supplyGuidance.ShowActionGuidance(new DetectionResult { visual_type = "highlight",
                                objects = reply.supply_boxes.Select(b => new DetectedObject { query = names[b.requirement_id],
                                    label = names[b.requirement_id], found = true, box_2d = b.box_2d, role = "use" }).ToList() },
                                geometry, new ActionObjectGuidance(session.CurrentAction));
                            _supplyLocations = _supplyGuidance.Markers.Select(m => (object)new { item = m.Detection.query,
                                m.Detection.box_2d, captured_at_utc = frame.CapturedAtUtc, depth_source = m.Box.depthSource,
                                position = new[] { m.AnchorPoint.x, m.AnchorPoint.y, m.AnchorPoint.z } }).ToArray();
                            bool approximate = _supplyGuidance.Markers.Any(m => m.Box.depthSource == "default_distance");
                            SupplyGuidanceStatus = supplies.Length + " required item(s) located. " +
                                (approximate ? "Depth unavailable for some items; their markers use an approximate distance." : "Markers show the captured item positions.");
                            _supplyObservations.Add(new { run_id = session.RunId, action_id = ticket.ActionId,
                                captured_at_utc = frame.CapturedAtUtc, provider = reply.provider, model = reply.model, items = _supplyLocations });
                        }
                    }
                    if (session.CanAdvance || session.HasLatchedViolation) _supplyGuidance.HideArrow();
                    LastProvider = (reply.provider ?? "VLM") + " / " + reply.model;
                    Status = session.HasLatchedViolation ? "A rule violation was recorded. Retry this action; a global violation requires a new run."
                        : session.Applicability == ActionRequirementSession.NotApplicable ? PhaseHint()
                        : session.CanAdvance ? "Current checks confirmed. Next is available; monitoring continues until you advance." : PhaseHint();
                    if (supplies.Length > 0 || session.Applicability == ActionRequirementSession.NotApplicable) Save();
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception e)
            {
                if (generation == _generation && session == Session)
                {
                    session.Fail(ticket, e.Message);
                    if (ActionSupplyChecks.Supplies(ticket).Length > 0) ClearSupplyGuidance();
                    Status = "Check unavailable: " + e.Message + (localOnly ? " Select a local model in AHC > VLM Backend." : "");
                    Debug.LogWarning("[ActionFlow] " + Status, this);
                }
            }
            finally { InFlight = false; if (this != null) Changed?.Invoke(); }
        }

        /// <summary>Refresh object cues without changing any execution result or phase.</summary>
        public async void FindItems()
        {
            if (!CanFindItems) return;
            var session = Session; int generation = _generation;
            var action = new ActionObjectGuidance(session.CurrentAction);
            _locatedAction = session.RunId + ":" + action.ActionId; // one automatic attempt; a button can explicitly retry
            _cancellation ??= new CancellationTokenSource();
            var cancellation = _cancellation.Token;
            InFlight = true; _locatingItems = true; SupplyGuidanceStatus = "Looking for this action's items and target… Keep the work area in view.";
            _supplyGuidance.HideArrow();
            Changed?.Invoke();
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                timeout.CancelAfter(TimeSpan.FromSeconds(_supplyGuidance.requestTimeoutSeconds));
                var locating = timeout.Token;
                var frame = await CaptureSessionFrame(locating);
                locating.ThrowIfCancellationRequested();
                var geometry = _supplyGuidance.CaptureGeometry(frame);
                var step = new ProcedureStep { id = action.ActionId, title = session.CurrentStep.step_name, instruction = action.Instruction };
                string request = DetectionProtocol.CreateRequest(new ProcedureRequirements { procedure_title = session.Procedure.procedure_title },
                    step, action.Request, action.Names, frame.Jpeg, "project-backend", actionGuidance: true);
                string envelope = await VerificationBridgeClient.PostAsync(bridgeEndpoint, request, locating, localOnly ? "local" : null);
                locating.ThrowIfCancellationRequested();
                if (generation != _generation || session != Session || !isActiveAndEnabled) return;
                var result = _supplyGuidance.ShowActionGuidance(DetectionProtocol.Parse(envelope, strictBoxes: true), geometry, action);
                if (session.CanAdvance || session.HasLatchedViolation) _supplyGuidance.HideArrow();
                _supplyLocations = _supplyGuidance.Markers.Select(m => (object)new { item = m.Detection.query, role = m.Detection.role,
                    m.Detection.box_2d, captured_at_utc = frame.CapturedAtUtc, depth_source = m.Box.depthSource,
                    position = new[] { m.AnchorPoint.x, m.AnchorPoint.y, m.AnchorPoint.z } }).ToArray();
                var provenance = ActionProcedureJson.Object(envelope);
                _supplyObservations.Add(new { run_id = session.RunId, action_id = action.ActionId, kind = "spatial_guidance",
                    captured_at_utc = frame.CapturedAtUtc, provider = (string)provenance["provider"], model = (string)provenance["model"],
                    items = _supplyLocations, visual_type = result.visual_type, hint = result.hint, arrow_visible = _supplyGuidance.ArrowVisible });
                bool approximate = _supplyGuidance.Markers.Any(m => m.Box.depthSource == "default_distance");
                bool partial = action.Names.Any(name => !result.objects.Any(o => string.Equals(name, o.query, StringComparison.OrdinalIgnoreCase)));
                SupplyGuidanceStatus = _supplyGuidance.Markers.Count == 0
                    ? "No named items were clearly located. Keep them in view and select Find items again."
                    : _supplyGuidance.Markers.Count + " object(s) marked. " + (_supplyGuidance.ArrowVisible ? "The arrow points from the item to its target. " : "") +
                        (partial ? "Some items or targets are not clearly located. " : "") +
                        (approximate ? "Some marker distances are approximate. " : "") + "Select Find items to update moved objects.";
                Save();
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception e)
            {
                if (generation == _generation && session == Session)
                {
                    SupplyGuidanceStatus = "Could not update object cues. Select Find items to retry. " + e.Message;
                    Debug.LogWarning("[ActionFlow] Object guidance: " + e.Message, this);
                }
            }
            finally
            {
                InFlight = false; _locatingItems = false;
                if (this != null)
                {
                    if (generation == _generation && Started && !Paused && !_applicationPaused)
                        _polling.Start(Time.realtimeSinceStartupAsDouble, Interval);
                    Changed?.Invoke();
                }
            }
        }
        string PhaseHint() => Session.HasLatchedViolation ? "A rule violation is recorded. Retry the Action; a global violation requires restarting the procedure."
            : Session.Applicability == ActionRequirementSession.NotApplicable ? autoAdvance || autoSkipNotApplicable
                ? "This Action does not apply. Skipping it automatically."
                : "This Action does not apply. Select Skip Action to continue."
            : Session.Phase == ActionCheckPhase.Applicability ? "Confirm whether this Action's condition applies. Unknown does not mean skip."
            : Session.Phase == ActionCheckPhase.Preconditions ? "Before starting the Action: waiting for its preconditions."
            : Session.CurrentAction.manual_completion_required ? "This Action has no reliable single-image completion check. Perform it and use Confirm Action completed."
            : "Perform the Action. Current visible results and spatial rules are checked together. Unknown does not pass.";
        void Cancel()
        {
            if (_locatingItems) SupplyGuidanceStatus = "Object search stopped. Select Find items to update the locations.";
            _generation++; _cancellation?.Cancel(); _cancellation?.Dispose(); _cancellation = new CancellationTokenSource();
            Session?.Invalidate();
        }
        void ClearSupplyGuidance()
        {
            if (_supplyGuidance != null) _supplyGuidance.Clear();
            SupplyGuidanceStatus = null; _supplyLocations = Array.Empty<object>();
            _locatedAction = null;
        }
        public void Confirm(string id, bool notApplicable = false)
        {
            Cancel(); Session.Confirm(id, notApplicable);
            if (Session.CanAdvance || Session.HasLatchedViolation) _supplyGuidance.HideArrow();
            Status = PhaseHint(); Save(); Changed?.Invoke();
        }
        public void ConfirmApplicability(bool applies)
        { Cancel(); Session.ConfirmApplicability(applies); Status = PhaseHint(); Save(); Changed?.Invoke(); }
        public void ConfirmActionCompletion()
        {
            if (Paused || _applicationPaused || Session == null) return;
            Cancel(); Session.ConfirmActionCompletion();
            if (Session.CanAdvance) _supplyGuidance.HideArrow();
            Status = Session.CanAdvance ? "Action completed by operator confirmation. Next is available." : PhaseHint();
            Save(); Changed?.Invoke();
        }
        public void Next()
        {
            if (Session == null || !Session.CanAdvance || Paused) return;
            var skipped = Session.Applicability == ActionRequirementSession.NotApplicable ? Session.CurrentAction : null;
            Cancel(); ResetRuleFrames(); ClearSupplyGuidance(); Session.Advance();
            SkippedActionNotice = skipped == null ? null : $"Skipped {skipped.action_id}: {skipped.instruction} — its condition does not apply.";
            Status = Session.Completed ? "All Actions finished. Session saved." : PhaseHint();
            _polling.Start(Time.realtimeSinceStartupAsDouble, Interval); Save(); Changed?.Invoke();
        }
        public void Retry()
        { Cancel(); ResetRuleFrames(); ClearSupplyGuidance(); Session.RetryCurrentAction(); SkippedActionNotice = null; Status = PhaseHint(); Save(); Changed?.Invoke(); }
        public void SelectConditionalAction(string id)
        { Cancel(); ResetRuleFrames(); ClearSupplyGuidance(); Session.SelectConditionalAction(id); SkippedActionNotice = null; Status = PhaseHint(); Save(); Changed?.Invoke(); }
        public void Restart()
        {
            Save(); Cancel(); ResetRuleFrames(); ClearSupplyGuidance(); Session.Restart(); Started = false; Paused = false; ReportPath = null; SkippedActionNotice = null; _polling.Stop(); Status = "New run ready."; Changed?.Invoke();
            _supplyObservations.Clear(); _verificationWindows.Clear();
            if (loadFromCloud && PlanSource != null && PlanSource.StartsWith("Cloud")) ReloadFromCloud(); // pick up the nurse's latest edits
        }
        public void TogglePause()
        { Cancel(); ResetRuleFrames(); ClearSupplyGuidance(); Paused = !Paused; if (Paused) Session.RefreshAfterPause(); _polling.Stop(); Status = Paused ? "Paused." : PhaseHint(); Changed?.Invoke(); }
        public void ToggleAutoAdvance() { autoAdvance = !autoAdvance; Changed?.Invoke(); }
        public void Save()
        {
            if (Session == null || string.IsNullOrEmpty(ReportPath)) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ReportPath));
                File.WriteAllText(ReportPath, ActionProcedureJson.Serialize(new { procedure = Session.Procedure, plan_source = PlanSource,
                    run_id = Session.RunId, phase = Session.Phase.ToString(), current_action_id = Session.CurrentAction.action_id,
                    manual_completion_confirmed = Session.ActionCompletionConfirmed,
                    provider = LastProvider, history = Session.History.Where(h => h.run_id == Session.RunId).ToArray(),
                    required_supplies = Session.RequiredSupplies, supply_locations = _supplyLocations,
                    supply_observations = _supplyObservations.ToArray(),
                    verification_windows = _verificationWindows.ToArray(), auto_advance = autoAdvance,
                    current_results = Session.CurrentChecks.Select(q => new { q.requirement_id, q.category, q.condition,
                        result = Session.Result(q.requirement_id), human_confirmed = Session.IsHumanConfirmed(q.requirement_id) }).ToArray() }));
            }
            catch (IOException e) { Debug.LogWarning("[ActionFlow] Could not save session: " + e.Message, this); }
        }
    }
}
