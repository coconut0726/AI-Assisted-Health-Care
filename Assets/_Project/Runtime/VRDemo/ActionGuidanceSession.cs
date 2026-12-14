using System;
using System.IO;
using System.Linq;
using System.Threading;
using HomeCare.AR;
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
        [Tooltip("Automatically skip a conditional Action once it is explicitly not applicable and progression is allowed. Unknown never skips.")]
        public bool autoSkipNotApplicable;
        public Material lineMaterial;
        [Header("Care plan from the cloud")]
        [Tooltip("Load the latest plan the nurse saved on the phone. The procedure JSON above is used until it arrives, and when the server and the offline copy are both unavailable.")]
        public bool loadFromCloud = true;
        public string cloudUrl = "https://care-plan-751280443418.us-east1.run.app";
        [Tooltip("The demo patient. Opens without pairing.")]
        public string patientId = "james";
        [Tooltip("Start with the entry screens: pair this headset with a patient, or try the demo. Off: go straight to the demo.")]
        public bool showEntry = true;
        [Tooltip("Editor only: use this clip as the nurse's recording instead of the microphone.")]
        public AudioClip editorTestRecording;
        public ActionRequirementSession Session { get; private set; }
        public AfterStepCamera CameraSource { get; private set; }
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
        public bool Started { get; private set; }
        public bool Paused { get; private set; }
        public bool InFlight { get; private set; }
        /// <summary>The plan's JSON as loaded, with fields the session ignores (the patient view reads "supplies").</summary>
        public string PlanJson { get; private set; }
        /// <summary>Set while something else uses the camera and the bridge (finding items): no checks start.</summary>
        public bool HoldChecks { get; set; }
        public event Action Changed;
        readonly VerificationPollingSchedule _polling = new();
        CancellationTokenSource _cancellation;
        int _generation;
        bool _applicationPaused;

        void Awake()
        {
            CameraSource = GetComponent<AfterStepCamera>();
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
        void OnDisable() { Cancel(); Session?.RefreshAfterPause(); _polling.Stop(); Save(); }
        void OnDestroy() { _cancellation?.Cancel(); _cancellation?.Dispose(); }
        void OnApplicationPause(bool paused)
        {
            _applicationPaused = paused;
            if (!Started || Session == null || Session.Completed) return;
            Cancel(); _polling.Stop();
            if (paused) { Session.RefreshAfterPause(); Status = "Application paused; current checks will be refreshed on return."; Save(); }
            else { Status = PhaseHint(); _polling.Start(Time.realtimeSinceStartupAsDouble, Interval); }
            Changed?.Invoke();
        }
        public void Load(TextAsset asset)
        {
            if (Patient != null) return; // the bundled cases belong to the demo
            procedureJson = asset;
            _cloudRequest++; // a pending cloud reply must not replace a case picked by hand
            LoadText(asset == null ? null : asset.text, asset == null ? null : "Bundled: " + asset.name);
        }

        void LoadText(string json, string source)
        {
            Cancel(); Started = false; Paused = false; _polling.Stop();
            Session = null; LoadError = null; ReportPath = null; SkippedActionNotice = null; PlanSource = source; Plan = null; PlanJson = json;
            try
            {
                if (json == null && Patient != null) throw new ArgumentException("The care plan has not loaded yet.");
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
        public void Begin()
        {
            if (Session == null) return;
            Started = true; Paused = false;
            string folder = Path.Combine(Application.persistentDataPath, "ActionFlowReports");
            if (Patient != null) folder = Path.Combine(folder, Patient.PatientId); // never in one folder with the demo or another patient
            ReportPath = Path.Combine(folder, DateTime.UtcNow.ToString("yyyyMMdd_HHmmss") + "_" + Session.RunId + ".json");
            _polling.Start(Time.realtimeSinceStartupAsDouble, Interval);
            Status = PhaseHint(); Save(); Changed?.Invoke();
        }
        float Interval => float.IsNaN(verificationInterval) || float.IsInfinity(verificationInterval) ? 1f : Mathf.Max(0.1f, verificationInterval);
        bool HasImageChecks => Session != null && !Session.Completed &&
            (Session.Phase == ActionCheckPhase.Applicability || Session.CurrentChecks.Length != 0);
        void Update()
        {
            if (Started && !Paused && !_applicationPaused && !InFlight && autoSkipNotApplicable &&
                Session?.CanAdvance == true && Session.Applicability == ActionRequirementSession.NotApplicable)
            {
                Next();
                return;
            }
            if (!Started || Paused || _applicationPaused || !HasImageChecks || !autoVerify || Session.Applicability == ActionRequirementSession.NotApplicable)
            { _polling.Stop(); return; }
            double now = Time.realtimeSinceStartupAsDouble;
            if (!_polling.Running) _polling.Start(now, Interval);
            if (_polling.TryConsumeTick(now, Interval, !InFlight && !HoldChecks)) VerifyNow();
        }
        public async void VerifyNow()
        {
            if (!Started || Paused || _applicationPaused || InFlight || HoldChecks || !HasImageChecks || Session.Applicability == ActionRequirementSession.NotApplicable) return;
            var session = Session; int generation = _generation;
            _cancellation ??= new CancellationTokenSource();
            var cancellation = _cancellation.Token;
            var ticket = session.BeginVerification();
            InFlight = true; Status = "Checking " + ticket.Phase + "…"; Changed?.Invoke();
            try
            {
                byte[] jpeg = await CameraSource.CaptureJpegAsync(cancellation);
                cancellation.ThrowIfCancellationRequested();
                string request = ActionVerificationProtocol.CreateRequest(session, ticket, jpeg, DateTime.UtcNow.ToString("o"));
                string envelope = await VerificationBridgeClient.PostAsync(bridgeEndpoint, request, cancellation, localOnly ? "ollama" : null);
                cancellation.ThrowIfCancellationRequested();
                if (generation != _generation || session != Session || !isActiveAndEnabled) return;
                var reply = ActionVerificationProtocol.Parse(envelope);
                if (session.Accept(ticket, reply))
                {
                    LastProvider = (reply.provider ?? "VLM") + " / " + reply.model;
                    Status = session.HasLatchedViolation ? "A rule violation was recorded. Retry this action; a global violation requires a new run."
                        : session.Applicability == ActionRequirementSession.NotApplicable ? PhaseHint()
                        : session.CanAdvance ? "Current checks confirmed. Next is available; monitoring continues until you advance." : PhaseHint();
                    if (session.Applicability == ActionRequirementSession.NotApplicable) Save();
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception e)
            {
                if (generation == _generation && session == Session)
                {
                    session.Fail(ticket, e.Message);
                    Status = "Check unavailable: " + e.Message + (localOnly ? " Select Qwen in AHC > VLM Backend." : "");
                    Debug.LogWarning("[ActionFlow] " + Status, this);
                }
            }
            finally { InFlight = false; if (this != null && generation == _generation) Changed?.Invoke(); }
        }
        string PhaseHint() => Session.HasLatchedViolation ? "A rule violation is recorded. Retry the Action; a global violation requires restarting the procedure."
            : Session.Applicability == ActionRequirementSession.NotApplicable ? autoSkipNotApplicable
                ? "This Action does not apply. Skipping it automatically."
                : "This Action does not apply. Select Skip Action to continue."
            : Session.Phase == ActionCheckPhase.Applicability ? "Confirm whether this Action's condition applies. Unknown does not mean skip."
            : Session.Phase == ActionCheckPhase.Preconditions ? "Before starting the Action: waiting for its preconditions."
            : Session.CurrentAction.manual_completion_required ? "This Action has no reliable single-image completion check. Perform it and use Confirm Action completed."
            : "Perform the Action. Current visible results and spatial rules are checked together. Unknown does not pass.";
        void Cancel()
        {
            _generation++; _cancellation?.Cancel(); _cancellation?.Dispose(); _cancellation = new CancellationTokenSource();
            Session?.Invalidate();
        }
        public void Confirm(string id, bool notApplicable = false)
        { Cancel(); Session.Confirm(id, notApplicable); Status = PhaseHint(); Save(); Changed?.Invoke(); }
        public void ConfirmApplicability(bool applies)
        { Cancel(); Session.ConfirmApplicability(applies); Status = PhaseHint(); Save(); Changed?.Invoke(); }
        public void ConfirmActionCompletion()
        {
            if (Paused || _applicationPaused || Session == null) return;
            Cancel(); Session.ConfirmActionCompletion();
            Status = Session.CanAdvance ? "Action completed by operator confirmation. Next is available." : PhaseHint();
            Save(); Changed?.Invoke();
        }
        public void Next()
        {
            if (Session == null || !Session.CanAdvance || Paused) return;
            var skipped = Session.Applicability == ActionRequirementSession.NotApplicable ? Session.CurrentAction : null;
            Cancel(); Session.Advance();
            SkippedActionNotice = skipped == null ? null : $"Skipped {skipped.action_id}: {skipped.instruction} — its condition does not apply.";
            Status = Session.Completed ? "All Actions finished. Session saved." : PhaseHint();
            _polling.Start(Time.realtimeSinceStartupAsDouble, Interval); Save(); Changed?.Invoke();
        }
        public void Retry()
        { Cancel(); Session.RetryCurrentAction(); SkippedActionNotice = null; Status = PhaseHint(); Save(); Changed?.Invoke(); }
        public void SelectConditionalAction(string id)
        { Cancel(); Session.SelectConditionalAction(id); SkippedActionNotice = null; Status = PhaseHint(); Save(); Changed?.Invoke(); }
        public void Restart()
        {
            Save(); Cancel(); Session.Restart(); Started = false; Paused = false; ReportPath = null; SkippedActionNotice = null; _polling.Stop(); Status = "New run ready."; Changed?.Invoke();
            if (Patient != null || loadFromCloud && PlanSource != null && PlanSource.StartsWith("Cloud")) ReloadFromCloud(); // pick up the nurse's latest edits
        }
        public void TogglePause()
        { Cancel(); Paused = !Paused; if (Paused) Session.RefreshAfterPause(); _polling.Stop(); Status = Paused ? "Paused." : PhaseHint(); Changed?.Invoke(); }
        public void Save()
        {
            if (Session == null || string.IsNullOrEmpty(ReportPath)) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ReportPath));
                File.WriteAllText(ReportPath, ActionProcedureJson.Serialize(new { procedure = Session.Procedure, plan_source = PlanSource,
                    demo = Patient == null, patient_id = Patient?.PatientId ?? (Plan != null ? patientId : null), plan_version = Plan?.Version,
                    run_id = Session.RunId, phase = Session.Phase.ToString(), current_action_id = Session.CurrentAction.action_id,
                    manual_completion_confirmed = Session.ActionCompletionConfirmed,
                    provider = LastProvider, history = Session.History.Where(h => h.run_id == Session.RunId).ToArray(),
                    current_results = Session.CurrentChecks.Select(q => new { q.requirement_id, q.category, q.condition,
                        result = Session.Result(q.requirement_id), human_confirmed = Session.IsHumanConfirmed(q.requirement_id) }).ToArray() }));
            }
            catch (IOException e) { Debug.LogWarning("[ActionFlow] Could not save session: " + e.Message, this); }
        }
    }
}
