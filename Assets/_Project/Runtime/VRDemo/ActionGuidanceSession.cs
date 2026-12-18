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
        [Tooltip("Only use local models. Turn this off to follow the selected cloud backend for the supply scan and verification.")]
        public bool localOnly = true;
        [Tooltip("Selected at Begin for the entire run. Atomic VQA uses reviewed questions where available.")]
        public ActionVerificationMode verificationMode = ActionVerificationMode.Condition;
        ActionVerificationMode _runMode;
        public ActionVerificationMode PromptMode => Started ? _runMode : verificationMode;
        public string LastPromptUse { get; private set; }
        public bool autoVerify = true;
        [Min(0.1f)] public float verificationInterval = 1f;
        [Tooltip("Advance once ALL current checks, dependencies and any required human confirmation pass. Also advances explicitly inapplicable Actions.")]
        public bool autoAdvance = true;
        [Tooltip("Off: Actions never wait for the patient to confirm manual checks; they are confirmed automatically once the attempt ends.")]
        public bool requireManualConfirmation;
        [Tooltip("Automatically skip a conditional Action once it is explicitly not applicable and progression is allowed. Unknown never skips.")]
        public bool autoSkipNotApplicable;
        [Header("V3 hand interaction verification")]
        [Min(0.1f)] public float roiSampleInterval = 0.5f;
        [Min(0.1f)] public float temporalQueryInterval = 2f;
        [Header("Legacy reviewed timing plans")]
        [Min(0.2f)] public float ruleFrameInterval = 1f;
        [Range(2, 10)] public int maxRuleFrames = 6;
        [Min(160)] public int ruleFrameMaxWidth = 640;
        [Header("Preparation")]
        [Tooltip("Scan all named tools and materials once on the start screen. Begin dismisses the scan.")]
        public bool scanSuppliesOnOpen = true;
        public Material lineMaterial;
        [Header("Care plan from the cloud")]
        [Tooltip("Load the latest plan the nurse saved on the phone. The procedure JSON above is used until it arrives, and when the server and the offline copy are both unavailable.")]
        public bool loadFromCloud;
        public string cloudUrl = "https://care-plan-751280443418.us-east1.run.app";
        [Tooltip("The demo patient. Opens without pairing.")]
        public string patientId = "james";
        [Tooltip("Start with the entry screens: pair this headset with a patient, or try the demo. Off: go straight to the demo.")]
        public bool showEntry = true;
        [Tooltip("Editor only: use this clip as the nurse's recording instead of the microphone.")]
        public AudioClip editorTestRecording;
        public ActionRequirementSession Session { get; private set; }
        public AfterStepCamera CameraSource { get; private set; }
        public HandRoiCapture RoiCapture { get; private set; }
        public string Status { get; private set; }
        public string LoadError { get; private set; }
        public string LastProvider { get; private set; }
        /// <summary>Where the current plan came from, for the panel ("Cloud plan v3", "Bundled: …").</summary>
        public string PlanSource { get; private set; }
        /// <summary>The patient this headset is paired with, while their plan is open. Null in the demo.</summary>
        public PairedPatient Patient { get; private set; }
        public CloudPlan Plan { get; private set; }
        /// <summary>The server ended this headset's pairing; the saved plan has been removed.</summary>
        public event Action Unpaired;
        public string CloudError { get; private set; }
        public bool CloudLoading { get; private set; }
        public string ReportPath { get; private set; }
        public string SkippedActionNotice { get; private set; }
        public string SupplyGuidanceStatus { get; private set; }
        public bool Started { get; private set; }
        public bool Paused { get; private set; }
        public bool InFlight => _locatingItems || _resolvingRoute || Session?.Busy == true;
        bool _resolvingRoute, _authenticationFailed;
        string _runProvider, _runModel;
        double _retryRouteAt;
        readonly Dictionary<ActionVerificationTicket, CancellationTokenSource> _requests = new();
        readonly VerificationPollingSchedule _temporalPolling = new();
        JointHandCrop _jointCrop;
        double _lastRoiSample = double.NegativeInfinity, _reportedGap = double.NaN;
        bool _trackingMissing, _flushWhenReady;
        double TemporalInterval => float.IsNaN(temporalQueryInterval) || float.IsInfinity(temporalQueryInterval)
            ? 2 : Math.Max(0.1, temporalQueryInterval);
        double RoiInterval => float.IsNaN(roiSampleInterval) || float.IsInfinity(roiSampleInterval)
            ? 0.5 : Math.Max(0.1, roiSampleInterval);
        /// <summary>The plan's JSON as loaded, with fields the session ignores (the nurse's "supplies").</summary>
        public string PlanJson { get; private set; }
        /// <summary>Set while the patient view finds an Action's items (camera + bridge): no checks start meanwhile.</summary>
        public bool HoldChecks { get; set; }
        /// <summary>Supplies the start-screen scan located; null until a scan has finished.</summary>
        public string[] LocatedSupplies { get; private set; }
        public event Action Changed;
        readonly VerificationPollingSchedule _polling = new();
        CancellationTokenSource _cancellation;
        int _generation;
        bool _applicationPaused;
        ObjectDetectionGuidance _supplyGuidance;
        object[] _supplyLocations = Array.Empty<object>();
        readonly List<object> _supplyObservations = new();
        public string[] Inventory { get; private set; } = Array.Empty<string>();
        bool _scanPending;
        public bool Scanning => _locatingItems;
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
            : _ruleFrames.Count < 2 ? "Collecting recent views of this action."
            : "Recent observations span " + _ruleFrames.SpanSeconds.ToString("0.0") + " s.";
        bool NeedsRuleWindow => Session?.NeedsRecentFrames == true;
        public bool CanFindItems => !Started && !CloudLoading && !_authenticationFailed && !_applicationPaused && !InFlight &&
            isActiveAndEnabled && Session != null && Inventory.Length > 0;

        void Awake()
        {
            CameraSource = GetComponent<AfterStepCamera>();
            RoiCapture = TryGetComponent<HandRoiCapture>(out var roi) ? roi : gameObject.AddComponent<HandRoiCapture>();
            _supplyGuidance = TryGetComponent<ObjectDetectionGuidance>(out var guidance) ? guidance : gameObject.AddComponent<ObjectDetectionGuidance>();
            var rig = FindAnyObjectByType<OVRCameraRig>();
            var head = rig != null && rig.centerEyeAnchor != null ? rig.centerEyeAnchor : Camera.main != null ? Camera.main.transform : transform;
            _supplyGuidance.Init(CameraSource, lineMaterial, head);
            Load(procedureJson);
            if (loadFromCloud && !showEntry) ReloadFromCloud();
        }

        /// <summary>Opens the James Carter demo: the bundled plan first, then the cloud version.</summary>
        public void OpenDemo()
        {
            Patient = null;
            Load(procedureJson);
            if (loadFromCloud) ReloadFromCloud();
        }

        /// <summary>The server ended this pairing: forget the patient and the saved plan.</summary>
        public void ForgetPairing()
        {
            HeadsetPairing.Clear();
            Patient = null;
            LoadText(null, null);
            Unpaired?.Invoke();
        }

        /// <summary>Opens the paired patient's plan. The bundled demo plan is never used for a real patient.</summary>
        public void OpenPatient(PairedPatient paired)
        {
            Patient = paired;
            LoadText(null, null);
            ReloadFromCloud();
        }
        void OnDisable()
        {
            if (_locatingItems) _scanPending = scanSuppliesOnOpen;
            Cancel(); ResetRuleFrames(); _polling.Stop(); Save(); ClearSupplyGuidance();
            if (Started) Session?.RefreshAfterPause();
        }
        void OnDestroy() { _cancellation?.Cancel(); _cancellation?.Dispose(); _historyCancellation?.Cancel(); _historyCancellation?.Dispose(); }
        void OnApplicationPause(bool paused)
        {
            _applicationPaused = paused;
            if (!Started)
            {
                if (paused && _locatingItems) { Cancel(); ClearSupplyGuidance(); _scanPending = scanSuppliesOnOpen; }
                return;
            }
            if (Session == null || Session.Completed) return;
            Cancel(); ResetRuleFrames(); _polling.Stop();
            if (paused) { Session.RefreshAfterPause(); Status = "Application paused; current checks will be refreshed on return."; Save(); }
            else { Status = PhaseHint(); _polling.Start(Time.realtimeSinceStartupAsDouble, Interval); }
            Changed?.Invoke();
        }
        public void Load(TextAsset asset)
        {
            if (Patient != null) return; // the bundled cases belong to the demo
            procedureJson = asset;
            CloudLoading = false; CloudError = null;
            _cloudRequest++; // a pending cloud reply must not replace a case picked by hand
            LoadText(asset == null ? null : asset.text, asset == null ? null : "Bundled: " + asset.name);
        }

        void LoadText(string json, string source)
        {
            Cancel(); ResetRuleFrames(); ClearSupplyGuidance(); Started = false; Paused = false; _polling.Stop();
            _supplyObservations.Clear(); _verificationWindows.Clear();
            Inventory = Array.Empty<string>(); _scanPending = false;
            Session = null; LoadError = null; ReportPath = null; SkippedActionNotice = null; PlanSource = source; Plan = null; PlanJson = json;
            LocatedSupplies = null;
            LastPromptUse = LastProvider = null;
            try
            {
                if (json == null && Patient != null) throw new ArgumentException("The care plan has not loaded yet.");
                if (json == null) throw new ArgumentException("Assign an Action-flow procedure JSON.");
                Session = new ActionRequirementSession(ActionProcedureJson.Parse(json), splitVerification: true);
                PrepareInventory();
                Status = "Ready. Begin starts the procedure.";
            }
            catch (Exception e) { LoadError = e.Message; Status = "Could not load the Action procedure: " + e.Message; }
            Changed?.Invoke();
        }

        int _cloudRequest;

        /// <summary>Fetches the latest plan from the care-plan server and uses it if no session has started yet.</summary>
        public async void ReloadFromCloud()
        {
            if (Started) return;
            Cancel(); ClearSupplyGuidance();
            _scanPending = scanSuppliesOnOpen;
            int request = ++_cloudRequest;
            var patient = Patient;
            CloudLoading = true; CloudError = null; Changed?.Invoke();
            try
            {
                var plan = await CarePlanCloud.FetchAsync(cloudUrl, patient?.PatientId ?? patientId, patient?.Token ?? CarePlanCloud.LoadToken(), destroyCancellationToken);
                if (request != _cloudRequest || Started || this == null) return;
                LoadText(plan.ProcedureJson, plan.Label);
                Plan = plan;
            }
            catch (OperationCanceledException) { }
            catch (CarePlanServerException e) when (patient != null && e.Code == 401) // only a clear "unpaired", not a wrong URL
            {
                if (request != _cloudRequest || this == null) return;
                ForgetPairing();
            }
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
        public void SelectVerificationMode(ActionVerificationMode mode)
        {
            if (Started) return;
            verificationMode = mode;
            Changed?.Invoke();
        }
        public void Begin()
        {
            if (Session == null || Started || _applicationPaused) return;
            _cloudRequest++; CloudLoading = false;
            _scanPending = false;
            Cancel(); _supplyGuidance.Clear(); SupplyGuidanceStatus = null;
            _runMode = verificationMode;
            _runProvider = _runModel = null;
            _retryRouteAt = 0;
            Session.ConfigureInference(false);
            Started = true; Paused = false;
            string folder = Path.Combine(Application.persistentDataPath, "ActionFlowReports");
            if (Patient != null) folder = Path.Combine(folder, Patient.PatientId); // never in one folder with the demo or another patient
            ReportPath = Path.Combine(folder, DateTime.UtcNow.ToString("yyyyMMdd_HHmmss") + "_" + Session.RunId + ".json");
            _polling.Start(Time.realtimeSinceStartupAsDouble, Interval);
            Status = _authenticationFailed ? "Gemini authentication failed. Exit Play mode and update the API key in AHC > VLM Backend." : PhaseHint();
            Save(); Changed?.Invoke();
        }
        float Interval => float.IsNaN(verificationInterval) || float.IsInfinity(verificationInterval) ? 1f : Mathf.Max(0.1f, verificationInterval);
        // Pin both provider and model for this run. A mid-run route change is rejected by the bridge.
        async void ResolveRoute()
        {
            int generation = _generation;
            _resolvingRoute = true;
            try
            {
                var route = await VerificationBridgeClient.VerificationRouteAsync(bridgeEndpoint, _cancellation.Token);
                if (generation != _generation) return;
                Session.ConfigureInference(route.bounded);
                _runProvider = route.provider;
                _runModel = route.model;
                LastProvider = route.provider + " / " + route.model;
                Status = PhaseHint();
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                if (generation != _generation) return;
                Status = e.Message;
                _retryRouteAt = Time.realtimeSinceStartupAsDouble + 3;
            }
            finally
            {
                if (generation == _generation) { _resolvingRoute = false; Changed?.Invoke(); }
            }
        }

        bool RouteReady => localOnly || _runProvider != null;
        bool HasImageChecks => RouteReady && !_authenticationFailed && Session != null && !Session.Completed && !Session.HasLatchedViolation &&
            (Session.CheckingApplicability || Session.CurrentChecks.Length != 0);
        void Update()
        {
            if (!Started)
            {
                if (_scanPending && CanFindItems) FindItems();
                return;
            }
            if (!_authenticationFailed && !RouteReady && !Paused && !_applicationPaused && !_resolvingRoute &&
                Time.realtimeSinceStartupAsDouble >= _retryRouteAt) ResolveRoute();
            if (Started && !Paused && !_applicationPaused && Session != null &&
                Session.ExpireStaticCandidate(Time.realtimeSinceStartupAsDouble))
            {
                Status = PhaseHint();
                Changed?.Invoke();
            }
            if (!Paused && !_applicationPaused && LimitCompletedProcess()) CancelObsoleteRequests(Session);
            if (!requireManualConfirmation && Started && !Paused && !_applicationPaused && Session?.CanConfirmActionCompletion == true)
            {
                Session.ConfirmActionCompletion(Time.realtimeSinceStartupAsDouble, true);
                CancelObsoleteRequests(Session);
                Status = PhaseHint();
                Save(); Changed?.Invoke();
            }
            if (Started && !Paused && !_applicationPaused && !InFlight && Session?.ShouldAutoAdvance(autoAdvance, autoSkipNotApplicable) == true)
            {
                Next();
                return;
            }
            if (_authenticationFailed) return;
            UpdateRuleSampling();
            if (!Started || Paused || _applicationPaused || !HasImageChecks || !autoVerify || Session.Applicability == ActionRequirementSession.NotApplicable)
            { _polling.Stop(); return; }
            double now = Time.realtimeSinceStartupAsDouble;
            if (!_polling.Running) _polling.Start(now, Interval);
            if (HoldChecks) return; // the patient view is finding items with the camera
            if (Session.SplitMonitoring) DispatchLanes(now, false);
            else if (Session.AwaitingManualRecheck) return; // wait for the patient to request Check again
            else if (Session.ParallelPreparation)
            {
                if (_polling.TakeWhenFree(now, Interval, Session.StateFull)) Verify(VerificationLane.Combined);
            }
            else if ((Session.CanCapturePostconditions(now) || !Session.CurrentChecks.Any(q => q.category == "postcondition")) &&
                _polling.TakeWhenFree(now, Interval, InFlight)) VerifyNow();
        }

        void EnsureRuleScope()
        {
            if (!Started || Paused || _applicationPaused || !NeedsRuleWindow)
            { if (_ruleFrames.ScopeId != null) ResetRuleFrames(); return; }
            if (_ruleFrames.ScopeId == Session.FrameScope) return;
            ResetRuleFrames(); _ruleFrames.Reset(Session.FrameScope);
            if (Session.SplitMonitoring)
            {
                var now = Time.realtimeSinceStartupAsDouble;
                _jointCrop = new JointHandCrop();
                _nextRuleFrameAt = now + RoiInterval;
                _temporalPolling.Start(now, TemporalInterval);
            }
            _historyCancellation = CancellationTokenSource.CreateLinkedTokenSource(destroyCancellationToken);
        }

        void ResetRuleFrames()
        {
            _historyCancellation?.Cancel(); _historyCancellation?.Dispose(); _historyCancellation = null;
            _ruleFrames.Reset(null); _nextRuleFrameAt = 0; _ruleCaptureError = null;
            _temporalPolling.Stop();
            _jointCrop = null; _lastRoiSample = double.NegativeInfinity; _reportedGap = double.NaN;
            _trackingMissing = _flushWhenReady = false;
        }

        void UpdateRuleSampling()
        {
            if (HoldChecks) return;
            EnsureRuleScope();
            double now = Time.realtimeSinceStartupAsDouble;
            if (_ruleFrames.ScopeId == null || _samplingHistory || now < _nextRuleFrameAt ||
                (Session.SplitMonitoring && (Session.CanAdvance || Session.CompletionCutoff.HasValue))) return;
            double interval = float.IsNaN(ruleFrameInterval) || float.IsInfinity(ruleFrameInterval) ? 1 : Math.Max(0.2, ruleFrameInterval);
            if (_jointCrop != null)
            {
                // Anchor capture slots to avoid long-term Update jitter and skip missed slots.
                _nextRuleFrameAt += RoiInterval;
                if (_nextRuleFrameAt <= now) _nextRuleFrameAt = now + RoiInterval;
            }
            else _nextRuleFrameAt = now + interval;
            CaptureRuleFrame(_ruleFrames.ScopeId, _historyCancellation.Token);
        }

        async void CaptureRuleFrame(string scope, CancellationToken cancellation)
        {
            _samplingHistory = true;
            try
            {
                var crop = _jointCrop;
                var frame = await CaptureSessionFrame(cancellation, history: true, crop: crop);
                cancellation.ThrowIfCancellationRequested();
                if (scope != _ruleFrames.ScopeId || !NeedsRuleWindow) return;
                if (crop != null)
                {
                    _lastRoiSample = frame.CapturedAtRealtime;
                    if (frame.JointHandJpeg == null)
                    {
                        if (!_trackingMissing) Session.RecordWindowGap("Missing hand tracking or no bounded interaction crop.");
                        _trackingMissing = true;
                        _ruleCaptureError = "No visible hands and target.";
                        return;
                    }
                    _trackingMissing = false;
                }
                _ruleFrames.Add(Observation(frame, scope, crop != null)); _ruleCaptureError = null;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception e)
            {
                if (scope == _ruleFrames.ScopeId && _ruleCaptureError != e.Message)
                {
                    Session.RecordWindowGap("Camera sample unavailable.");
                    _ruleCaptureError = e.Message;
                    Debug.LogWarning("[ActionFlow] Recent-frame capture: " + e.Message, this);
                }
            }
            finally { _samplingHistory = false; if (this != null) Changed?.Invoke(); }
        }

        async Task<CapturedFrame> CaptureSessionFrame(CancellationToken cancellation, bool history = false, JointHandCrop crop = null)
        {
            await _cameraLock.WaitAsync(cancellation);
            try
            {
                if (crop != null)
                {
                    if (RoiCapture == null || !RoiCapture.isActiveAndEnabled)
                        throw new InvalidOperationException("Hand ROI capture is unavailable.");
                    return await RoiCapture.CaptureAsync(cancellation, includeFullImage: false, jointCrop: crop);
                }
                int width = history ? Mathf.Clamp(ruleFrameMaxWidth, 160, 1280) : 0;
                return RoiCapture != null && RoiCapture.isActiveAndEnabled
                    ? await RoiCapture.CaptureAsync(cancellation, includeFullImage: true, fullImageMaxWidth: width, includeHandRois: false)
                    : await CameraSource.CaptureFrameAsync(cancellation, width);
            }
            finally { _cameraLock.Release(); }
        }

        ActionObservationFrame Observation(CapturedFrame frame, string scope, bool crop = false) => new()
        { FrameId = "f" + Interlocked.Increment(ref _frameSequence), ScopeId = scope, CapturedAtUtc = frame.CapturedAtUtc,
            CapturedAtRealtime = frame.CapturedAtRealtime, Jpeg = crop ? frame.JointHandJpeg : frame.Jpeg,
            VisibleHands = crop ? frame.VisibleHands : null };

        public void VerifyNow()
        {
            if (!Started || Paused || _applicationPaused || InFlight || HoldChecks || !HasImageChecks || Session.Applicability == ActionRequirementSession.NotApplicable) return;
            EnsureRuleScope();
            if (Session.SplitMonitoring) DispatchLanes(Time.realtimeSinceStartupAsDouble, true);
            else Verify(VerificationLane.Combined);
        }

        public string EndActionLabel => Session?.HasStaticChecks == true ? "Check result" : "I finished";

        public void CheckResult()
        {
            if (!Started || Paused || _applicationPaused || Session?.CanRequestResultCheck != true) return;
            double now = Time.realtimeSinceStartupAsDouble;
            Session.RequestResultCheck(now);
            Status = PhaseHint();
            Save();
            Changed?.Invoke();
            if (Session.AfterEnd && Session.HasStaticChecks) CheckEndedResult(now);
        }

        bool LimitCompletedProcess()
        {
            if (_samplingHistory || Session?.CandidateTime is not double cutoff || _ruleFrames.ScopeId != Session.FrameScope) return false;
            // Allow one extra sampling interval for camera jitter. A larger gap leaves the ordinary process gate in place.
            return Session.TryLimitProcessToCompletion(_ruleFrames.LatestAtOrBefore(cutoff), 2 * RoiInterval);
        }

        void CancelObsoleteRequests(ActionRequirementSession session, ActionVerificationTicket accepted = null)
        {
            // Stopping the local read may leave an upstream request occupying a bridge slot.
            foreach (var request in _requests.ToArray())
                if (request.Key != accepted && !session.IsCurrent(request.Key)) request.Value.Cancel();
        }

        void DispatchLanes(double now, bool force)
        {
            if (!Session.SplitMonitoring || (!force && Session.CanAdvance)) return;
            if (!_polling.Running) _polling.Start(now, Interval);
            var retry = Session.RetryWindow;
            if (Session.CanCheckHandWindow && !Session.ProcessFull && !_samplingHistory &&
                (!Session.WaitingForProcess || retry != null) &&
                (!Session.CompletionCutoff.HasValue || Session.NeedsTemporalDrain || retry != null))
            {
                double through = Session.ReservedThrough;
                bool final = Session.NeedsTemporalDrain && !_flushWhenReady &&
                    (Session.CompletionCutoff.HasValue || _lastRoiSample >= Session.CandidateTime.Value);
                if ((retry != null || _lastRoiSample > through) &&
                    _temporalPolling.TakeWhenFree(now, TemporalInterval, false, force || final))
                {
                    bool expired = false;
                    var pending = retry ?? _ruleFrames.Unchecked(now, through, out expired,
                        Session.CompletionCutoff ?? double.PositiveInfinity);
                    if (expired && through != _reportedGap)
                    {
                        Session.RecordWindowGap("Hand samples expired before a temporal request could consume them.");
                        _reportedGap = through;
                    }
                    _flushWhenReady = final;
                    if (pending.Length > 0) Verify(VerificationLane.Temporal, pending);
                    else
                    {
                        Session.MissingHandWindow(_lastRoiSample);
                        Status = Session.CanAdvance ? ReadyHint() : PhaseHint();
                        Changed?.Invoke();
                    }
                }
            }
            // Pin a positive candidate for its final ROI response. A moving cursor would
            // otherwise starve completion when static responses arrive more frequently.
            if (Session.CanCheckStatic && !Session.CompletionCutoff.HasValue && !Session.NeedsTemporalDrain &&
                Session.CanCapturePostconditions(now) && (force || (!Session.CanAdvance && !Session.AwaitingManualRecheck)) &&
                _polling.TakeWhenFree(now, Interval, Session.StateFull, force))
                Verify(VerificationLane.Static);
        }

        async void Verify(VerificationLane lane, ActionObservationFrame[] samples = null)
        {
            var session = Session; int generation = _generation;
            _cancellation ??= new CancellationTokenSource();
            bool temporal = lane == VerificationLane.Temporal;
            if (!temporal && !session.CanCapturePostconditions(Time.realtimeSinceStartupAsDouble) &&
                (lane == VerificationLane.Static || session.CurrentChecks.Any(q => q.category == "postcondition"))) return;
            var ticket = session.BeginVerification(PromptMode, lane);
            using var requestLifetime = CancellationTokenSource.CreateLinkedTokenSource(_cancellation.Token);
            var cancellation = requestLifetime.Token;
            _requests.Add(ticket, requestLifetime);
            Status = session.RecheckingResult ? "Rechecking the result in a new view…" : "Checking " + ticket.Phase + "…";
            Changed?.Invoke();
            try
            {
                EnsureRuleScope();
                var frame = temporal ? null : await CaptureSessionFrame(cancellation);
                cancellation.ThrowIfCancellationRequested();
                if (!session.IsCurrent(ticket)) return;
                var current = temporal ? samples.Last() : Observation(frame, ticket.FrameScope);
                var window = samples ?? Array.Empty<ActionObservationFrame>();
                if (!temporal && ticket.Checks.Any(q => q.UsesRecentFrames))
                {
                    _ruleFrames.Add(current);
                    window = _ruleFrames.Snapshot(current.CapturedAtRealtime, Mathf.Clamp(maxRuleFrames, 2, 10), session.ObserveFrom);
                }
                string request = ActionVerificationProtocol.CreateRequest(session, ticket, current, window);
                double sentAt = Time.realtimeSinceStartupAsDouble;
                string channel = temporal ? "temporal" : lane == VerificationLane.Static || session.ParallelPreparation ? "static" : null;
                string envelope = await VerificationBridgeClient.PostAsync(bridgeEndpoint, request, cancellation,
                    localOnly ? "local" : _runProvider, localOnly ? null : _runModel, lane: channel);
                double roundTripMs = (Time.realtimeSinceStartupAsDouble - sentAt) * 1000;
                cancellation.ThrowIfCancellationRequested();
                if (generation != _generation || session != Session || !isActiveAndEnabled || !session.IsCurrent(ticket)) return;
                var reply = ActionVerificationProtocol.Parse(envelope, ticket);
                double received = Time.realtimeSinceStartupAsDouble;
                if (channel == "static" && received - ticket.CurrentFrameTime > ActionFrameWindow.DurationSeconds)
                    throw new InvalidOperationException("Result view expired. Capturing a fresh image.");
                session.ExpireStaticCandidate(received);
                if (session.Accept(ticket, reply, received))
                {
                    if (!temporal && !session.CanCapturePostconditions(received))
                        _polling.Start(received, ActionRequirementSession.PostconditionRecheckDelay);
                    if (temporal && session.TemporalThrough >= ticket.CurrentFrameTime) _flushWhenReady = false;
                    LimitCompletedProcess();
                    CancelObsoleteRequests(session, ticket);
                    _verificationWindows.Add(new { request_id = ticket.RequestId, action_id = ticket.ActionId, attempt_id = ticket.AttemptId, phase = ticket.Phase,
                        verification_mode = ticket.PromptMode.ToString(), reply.provider, reply.model,
                        lane = channel ?? "combined", bounded_inference = session.BoundedInference,
                        bridge_round_trip_ms = Math.Round(roundTripMs, 1),
                        vqa_ids = ticket.Checks.Where(q => ticket.UsesQuestion(q.requirement_id)).Select(q => q.requirement_id).ToArray(),
                        condition_ids = ticket.Checks.Where(q => !ticket.UsesQuestion(q.requirement_id)).Select(q => q.requirement_id).ToArray(),
                        observed_statuses = ticket.Observations.ToDictionary(pair => pair.Key, pair => pair.Value.status),
                        timing_recovery = ticket.TimingRecovery,
                        recheck_ids = ticket.RecheckIds,
                        correction_observations = ticket.Phase == nameof(ActionCheckPhase.NeedsCorrection)
                            ? ticket.Observations.Values.ToArray() : null,
                        timing_observations = ticket.Checks.Where(q => q.IsTiming || q.IsRecoveryProbe).Select(q => new {
                            q.category, observation = session.Result(q.requirement_id) }).ToArray(),
                        violation_observations = ticket.Checks.Where(q => q.IsViolationOnly && ticket.Observations.ContainsKey(q.requirement_id)).Select(q => new {
                            q.condition, observation = ticket.Observations[q.requirement_id] }).ToArray(),
                        current_frame_id = current.FrameId, frames = window.Concat(new[] { current }).GroupBy(f => f.FrameId).Select(g => g.First())
                            .Select(f => new { frame_id = f.FrameId, captured_at_utc = f.CapturedAtUtc }).ToArray() });
                    LastProvider = (reply.provider ?? "VLM") + " / " + reply.model;
                    LastPromptUse = ticket.PromptMode != ActionVerificationMode.AtomicVQA ? null :
                        ticket.Checks.Length == 0 ? "Last check · applicability" :
                        $"Last check · {ticket.QuestionCount}/{ticket.Checks.Length} used VQA";
                    Status = session.CanAdvance && session.Applicability != ActionRequirementSession.NotApplicable
                        ? ReadyHint() : PhaseHint();
                    if (ticket.Revision != session.Revision || session.Applicability == ActionRequirementSession.NotApplicable) Save();
                    if (temporal && session.TracksAttemptInRoi && session.AfterEnd && session.HasStaticChecks)
                        CheckEndedResult(received);
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception e)
            {
                if (generation == _generation && session == Session && session.IsCurrent(ticket))
                {
                    session.Fail(ticket, e.Message);
                    if (session.HasLatchedViolation) { Status = PhaseHint(); Save(); return; }
                    if (e is UnauthorizedAccessException)
                    {
                        _authenticationFailed = true;
                        Cancel();
                        ResetRuleFrames();
                    }
                    Status = "Check unavailable: " + e.Message + (localOnly ? " Select a local model or clear V3 Local Only in AHC > VLM Backend." : "");
                    Debug.LogWarning("[ActionFlow] " + Status, this);
                    if (temporal && session.TracksAttemptInRoi && session.AfterEnd && !_authenticationFailed)
                    {
                        Status = PhaseHint();
                        Save();
                        if (session.HasStaticChecks) CheckEndedResult(Time.realtimeSinceStartupAsDouble);
                    }
                }
            }
            finally
            {
                _requests.Remove(ticket);
                if (this != null) Changed?.Invoke();
            }
        }

        void CheckEndedResult(double now)
        {
            if (RouteReady && !_authenticationFailed && !HoldChecks)
                DispatchLanes(now, true);
        }

        void PrepareInventory()
        {
            Inventory = NurseSupplies(PlanJson) ?? ActionSupplyChecks.Inventory(Session.Procedure);
            _scanPending = scanSuppliesOnOpen && Inventory.Length > 0;
        }

        /// <summary>The supplies the nurse listed on the phone (the plan's "supplies"), when there are any.</summary>
        static string[] NurseSupplies(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                if (Newtonsoft.Json.Linq.JObject.Parse(json)["supplies"] is not Newtonsoft.Json.Linq.JArray list) return null;
                var names = list.Select(i => (string)i?["displayName"]).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                return names.Length > 0 ? names : null;
            }
            catch (Exception e) { Debug.LogWarning("[ActionFlow] Could not read the plan's supplies: " + e.Message); return null; }
        }

        // All batches use the same image and depth grid. No result enters the action verifier.
        public async void FindItems()
        {
            if (!CanFindItems) return;
            _scanPending = false;
            ClearSupplyGuidance();
            var session = Session;
            int generation = _generation;
            _cancellation ??= new CancellationTokenSource();
            var cancellation = _cancellation.Token;
            _locatingItems = true;
            SupplyGuidanceStatus = "Keep all supplies in view. Capturing one scene…";
            Changed?.Invoke();
            try
            {
                var frame = await CaptureSessionFrame(cancellation);
                cancellation.ThrowIfCancellationRequested();
                var geometry = _supplyGuidance.CaptureGeometry(frame);
                var matches = new List<DetectedObject>();
                int examined = 0;
                foreach (var names in ActionSupplyChecks.InventoryBatches(Inventory, DetectionProtocol.MaxObjects))
                {
                    cancellation.ThrowIfCancellationRequested();
                    SupplyGuidanceStatus = $"Checking supplies {examined + 1}–{examined + names.Length} of {Inventory.Length}…";
                    Changed?.Invoke();
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                    timeout.CancelAfter(TimeSpan.FromSeconds(_supplyGuidance.requestTimeoutSeconds));
                    string request = DetectionProtocol.CreateInventoryRequest(session.Procedure.procedure_title, names, frame.Jpeg);
                    string envelope = await VerificationBridgeClient.PostAsync(bridgeEndpoint, request, timeout.Token, localOnly ? "local" : null);
                    cancellation.ThrowIfCancellationRequested();
                    if (generation != _generation || Started || session != Session || !isActiveAndEnabled) return;
                    var found = DetectionProtocol.InventoryMatches(DetectionProtocol.Parse(envelope, strictBoxes: true), names).ToArray();
                    matches.AddRange(found);
                    examined += names.Length;
                    var provenance = ActionProcedureJson.Object(envelope);
                    _supplyObservations.Add(new { run_id = session.RunId, kind = "preparation_inventory",
                        captured_at_utc = frame.CapturedAtUtc, provider = (string)provenance["provider"], model = (string)provenance["model"],
                        requested = names, items = found.Select(o => new { item = o.query, o.box_2d }).ToArray() });
                }
                _supplyGuidance.ShowBoxes(matches, geometry);
                _supplyLocations = _supplyGuidance.Markers.Select(m => (object)new { item = m.Detection.query,
                    m.Detection.box_2d, captured_at_utc = frame.CapturedAtUtc, depth_source = m.Box.depthSource,
                    position = new[] { m.AnchorPoint.x, m.AnchorPoint.y, m.AnchorPoint.z } }).ToArray();
                LocatedSupplies = Inventory.Intersect(matches.Select(o => o.query), StringComparer.OrdinalIgnoreCase).ToArray();
                var unresolved = Inventory.Except(matches.Select(o => o.query)).ToArray();
                SupplyGuidanceStatus = $"Located {matches.Count} of {Inventory.Length}. " +
                    (unresolved.Length == 0 ? "" : "Unconfirmed: " + string.Join(", ", unresolved) + ". ") +
                    "Check the items yourself. Positions are approximate.";
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception e)
            {
                if (generation != _generation || session != Session || Started) return;
                if (e is UnauthorizedAccessException) _authenticationFailed = true;
                SupplyGuidanceStatus = _authenticationFailed ? e.Message : "Scan unavailable. Check the camera and bridge, then look again or begin manually.";
                Debug.LogWarning("[ActionFlow] Preparation scan: " + e.Message, this);
            }
            finally
            {
                if (generation == _generation) _locatingItems = false;
                if (this != null) Changed?.Invoke();
            }
        }
        string ReadyHint() => Session.HasViolationChecks
            ? "Required checks confirmed. Next is available. Violation monitoring covers sampled views only."
            : "Current checks confirmed. Next is available.";
        string PhaseHint() => Session.HasGlobalViolation ? "This procedure is blocked. Only Restart procedure clears the block for a new run."
            : Session.HasLatchedViolation ? "This attempt is blocked. Retry Action starts a new attempt and keeps the violation on record."
            : Session.Applicability == ActionRequirementSession.NotApplicable ? autoAdvance || autoSkipNotApplicable
                ? "This Action does not apply. Skipping it automatically."
                : "This Action does not apply. Select Skip Action to continue."
            : Session.CheckingApplicability ? "Checking the action condition and preparation in the same view."
            : Session.AwaitingBetterView ? "View unclear. Adjust the view and select Check again."
            : Session.AwaitingCorrectionCheck ? "Correct the result and select Check again."
            : !Session.CanCapturePostconditions(Time.realtimeSinceStartupAsDouble) ? "Result unclear. Adjust the view. Checking again shortly."
            : Session.CandidateTime.HasValue && (Session.NeedsTemporalDrain || Session.PendingViolationCheck)
                ? "Result verified. Checking execution."
            : Session.CompletionCutoff.HasValue && !Session.CanAdvance
                ? "Result verified. Execution could not be confirmed. Select Retry Action to check a new attempt."
            : Session.Phase == ActionCheckPhase.Preconditions ? "Before starting the Action: waiting for its preconditions."
            : Session.ResultCheckRequested ? "Checking the last hand views before verifying the result."
            : Session.TracksAttemptInRoi && Session.Phase == ActionCheckPhase.Ready
                ? $"Watching for visible work. If you have finished, select {EndActionLabel}."
            : Session.TracksAttemptInRoi && Session.Phase == ActionCheckPhase.InProgress
                ? $"Watching the action. If you have finished, select {EndActionLabel}."
            : Session.TimingRecovery && Session.Phase == ActionCheckPhase.Ready
                ? "Start unclear. Checking for active work and possible errors. If you already began, select I started."
            : Session.TimingRecovery && Session.ResultVisibleDuringRecovery
                ? "Result visible. Still checking for a stop. If you stopped, select I stopped."
            : Session.TimingRecovery ? "End unclear. Keep your hands and target in view. If you stopped, select I stopped."
            : Session.Phase == ActionCheckPhase.Ready ? "Watching for the start. If the camera missed it, select I started."
            : Session.Phase == ActionCheckPhase.InProgress && !Session.CheckingResult ? "Watching for the end. If the camera missed it, select I stopped."
            : Session.RecheckingResult && Session.DisplayChecks.Any(q =>
                Session.AssistanceFor(q.requirement_id) != null && Session.CanConfirmRequirement(q.requirement_id))
                ? "New view unclear. Show the result again or confirm only what you can verify yourself."
            : Session.RecheckingResult ? autoVerify
                ? "Keep the result in view for automatic rechecking. Select Still working if the attempt is ongoing."
                : "Show the result and select Recheck. Select Still working if the attempt is ongoing."
            : Session.NeedsRuleConfirmation
                ? "An execution rule was unclear during the attempt. Confirm it only if you witnessed it, or retry."
            : Session.CurrentAction.manual_completion_required ? "This Action has no reliable single-image completion check. Perform it and use Confirm Action completed."
            : Session.AfterEnd ? "Checking the result in a new view. Select Still working if the attempt has not ended."
            : Session.CheckingResult && Session.DisplayChecks.FirstOrDefault(q => q.category == "postcondition" &&
                Session.Result(q.requirement_id)?.status == ActionRequirementSession.No) is ActiveActionCheck pending
                ? "Result still pending · " + pending.condition
            : Session.HasViolationChecks ? "Monitoring the visible result and watching for reviewed events in recent views."
            : "Perform the Action. Keep the result and any hand activity in view.";
        void Cancel()
        {
            _resolvingRoute = _locatingItems = false;
            _requests.Clear();
            _generation++; _cancellation?.Cancel(); _cancellation?.Dispose(); _cancellation = new CancellationTokenSource();
            Session?.Invalidate();
        }
        void ClearSupplyGuidance()
        {
            if (_supplyGuidance != null) _supplyGuidance.Clear();
            SupplyGuidanceStatus = null; _supplyLocations = Array.Empty<object>(); LocatedSupplies = null;
        }
        public void Confirm(string id, bool notApplicable = false)
        {
            if (Paused || _applicationPaused || Session == null || !Session.CanConfirmRequirement(id)) return;
            Cancel(); Session.Confirm(id, notApplicable, Time.realtimeSinceStartupAsDouble);
            Status = Session.CanAdvance ? ReadyHint() : PhaseHint(); Save(); Changed?.Invoke();
        }
        public void ConfirmApplicability(bool applies)
        {
            if (Paused || _applicationPaused || Session?.CheckingApplicability != true) return;
            Cancel(); Session.ConfirmApplicability(applies); Status = PhaseHint(); Save(); Changed?.Invoke();
        }
        public void ConfirmActionCompletion()
        {
            if (Paused || _applicationPaused || Session?.CanConfirmActionCompletion != true) return;
            if (!Session.Procedure.linear_execution) Cancel();
            Session.ConfirmActionCompletion(Time.realtimeSinceStartupAsDouble);
            CancelObsoleteRequests(Session);
            Status = Session.CanAdvance ? "Operator confirmation recorded. Next is available." : PhaseHint();
            Save(); Changed?.Invoke();
        }
        public void Next()
        {
            if (Session == null || !Session.CanAdvance || Paused) return;
            var skipped = Session.Applicability == ActionRequirementSession.NotApplicable ? Session.CurrentAction : null;
            Cancel(); ResetRuleFrames(); Session.Advance();
            SkippedActionNotice = skipped == null ? null : $"Skipped {skipped.action_id}: {skipped.instruction} — its condition does not apply.";
            Status = Session.Completed ? "All Actions finished. Session saved." : PhaseHint();
            _polling.Start(Time.realtimeSinceStartupAsDouble, Interval); Save(); Changed?.Invoke();
        }
        public void Retry()
        { Cancel(); ResetRuleFrames(); Session.RetryCurrentAction(); SkippedActionNotice = null; Status = PhaseHint(); Save(); Changed?.Invoke(); }
        public void ResumeAttempt()
        {
            if (Paused || _applicationPaused || Session?.CanResumeAttempt != true) return;
            Cancel(); ResetRuleFrames(); Session.ResumeAttempt(); Status = PhaseHint(); Save(); Changed?.Invoke();
        }
        public void SelectConditionalAction(string id)
        { Cancel(); ResetRuleFrames(); Session.SelectConditionalAction(id); SkippedActionNotice = null; Status = PhaseHint(); Save(); Changed?.Invoke(); }
        public void Restart()
        {
            Save(); Cancel(); ResetRuleFrames(); ClearSupplyGuidance(); Session.Restart(); Started = false; Paused = false;
            LastPromptUse = LastProvider = null;
            ReportPath = null; SkippedActionNotice = null; _polling.Stop(); Status = "New run ready.";
            _supplyObservations.Clear(); _verificationWindows.Clear();
            PrepareInventory(); Changed?.Invoke();
            if (Patient != null || loadFromCloud && PlanSource != null && PlanSource.StartsWith("Cloud")) ReloadFromCloud(); // pick up the nurse's latest edits
        }
        public void TogglePause()
        { Cancel(); ResetRuleFrames(); Paused = !Paused; if (Paused) Session.RefreshAfterPause(); _polling.Stop(); Status = Paused ? "Paused." : PhaseHint(); Changed?.Invoke(); }
        public void ToggleAutoAdvance() { autoAdvance = !autoAdvance; Changed?.Invoke(); }
        public void Save()
        {
            if (Session == null || string.IsNullOrEmpty(ReportPath)) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ReportPath));
                File.WriteAllText(ReportPath, ActionProcedureJson.Serialize(new { procedure = Session.Procedure, plan_source = PlanSource,
                    demo = Patient == null, patient_id = Patient?.PatientId ?? (Plan != null ? patientId : null), plan_version = Plan?.Version,
                    verification_mode = PromptMode.ToString(),
                    run_id = Session.RunId, attempt_id = Session.AttemptId, phase = Session.Phase.ToString(), current_action_id = Session.CurrentAction.action_id,
                    manual_completion_confirmed = Session.ActionCompletionConfirmed,
                    provider = LastProvider, history = Session.History.Where(h => h.run_id == Session.RunId).ToArray(),
                    inventory = Inventory, required_supplies = Session.RequiredSupplies, supply_locations = _supplyLocations,
                    supply_observations = _supplyObservations.ToArray(),
                    verification_windows = _verificationWindows.ToArray(), auto_advance = autoAdvance,
                    active_assistance = Session.AssistanceChecks.Select(q => new { q.requirement_id, q.category, q.condition, q.is_global,
                            trigger = Session.AssistanceFor(q.requirement_id) }).ToArray(),
                    current_results = Session.DisplayChecks.Select(q => new { q.requirement_id, q.category, q.condition,
                        result = Session.Result(q.requirement_id), human_confirmed = Session.IsHumanConfirmed(q.requirement_id) }).ToArray() }));
            }
            catch (IOException e) { Debug.LogWarning("[ActionFlow] Could not save session: " + e.Message, this); }
        }
    }
}
