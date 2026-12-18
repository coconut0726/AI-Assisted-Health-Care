using System.Collections.Generic;
using System.Linq;
using HomeCare.Guidance;
using HomeCare.Procedures.Actions;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.UI;
using UnityEngine.UI;

namespace AHC.VR
{
    /// <summary>
    /// The V3 headset UI. Patients and caregivers see <see cref="ActionPatientView"/> (the earlier caregiver screens, the
    /// guide character and its voice, item boxes). The developer panel shows the Action checks in full: requirement ids,
    /// phases, provider, operator confirmations. Toggle it with Y on the left controller or F1 in the Editor.
    /// </summary>
    [RequireComponent(typeof(ActionGuidanceSession))]
    public sealed class ActionGuidanceController : MonoBehaviour
    {
        public float hudDistance = 1f, hudHeight = 0.08f;
        [Tooltip("Show the developer panel (requirement ids, phases, provider, operator tools) instead of the patient screens. Y on the left controller or F1 switches at run time.")]
        public bool developerPanel;
        [Tooltip("The guide character (Assets/_Project/Art/Ghost/Ghost.fbx). It appears in front of the first view and speaks the instructions; without it a voice bar shows them.")]
        public GameObject ghostModel;
        ActionGuidanceSession _care;
        Transform _head;
        RectTransform _hud;
        TextMeshProUGUI _status;
        TextMeshProUGUI _supplies;
        Button _next, _completeManually, _checkNow, _findItems, _resumeAttempt;
        string _layoutKey;
        bool _dirty = true;
        bool _shownAutoAdvance;
        ActionVerificationMode _shownMode;
        GameObject _preview;
        Transform _pad, _block, _strap;
        float _previewSince;
        readonly Dictionary<string, TextMeshProUGUI> _labels = new();
        readonly List<(string id, Button button)> _confirmationButtons = new();
        readonly List<Button> _conditionalButtons = new();
        ActionEntryFlow _entry;
        ActionPatientView _patient;
        ActionItemFinder _items;
        VoiceGuide _voice;
        GhostCompanion _ghost;
        string _lastLine = "";

        void Start()
        {
            _care = GetComponent<ActionGuidanceSession>(); _care.Changed += MarkDirty;
            _entry = new ActionEntryFlow(_care, MarkDirty);
            var rig = FindAnyObjectByType<OVRCameraRig>();
            _head = rig != null && rig.centerEyeAnchor != null ? rig.centerEyeAnchor : Camera.main != null ? Camera.main.transform : transform;
#if UNITY_EDITOR
            if (_care.CameraSource.captureViewCameraInEditor && !UnityEngine.XR.XRSettings.isDeviceActive && _head.position.y < 0.5f)
            {
                // No headset pose: keep the virtual tabletop above the copied room's floor.
                var origin = rig != null ? rig.transform : _head;
                origin.position += Vector3.up * (1.6f - _head.position.y);
            }
#endif
            var camera = _head.TryGetComponent<Camera>(out var headCamera) ? headCamera : Camera.main;
            if (FindAnyObjectByType<EventSystem>() == null) new GameObject("EventSystem", typeof(EventSystem), typeof(InputSystemUIInputModule));
            var hands = TryGetComponent<HandTracking>(out var trackedHands) ? trackedHands : gameObject.AddComponent<HandTracking>();
            if (rig != null) hands.trackingSpace = rig.trackingSpace;
            hands.viewCamera = camera;
            var pointer = TryGetComponent<HandPointer>(out var handPointer) ? handPointer : gameObject.AddComponent<HandPointer>();
            pointer.head = _head; pointer.material = _care.lineMaterial;
            var follow = new GameObject("Action Flow HUD").AddComponent<LazyFollow>();
            follow.transform.SetParent(transform, false); follow.head = _head; follow.distance = hudDistance; follow.heightOffset = hudHeight;
            follow.onWall = true; follow.panelHeight = 900 * 0.001f;
            follow.gameObject.layer = LayerMask.NameToLayer("UI");
            var canvas = Ui.WorldCanvas("Action Requirements", follow.transform, new Vector2(1440, 1000), 0.001f, camera);
            canvas.gameObject.AddComponent<GraphicRaycaster>(); _hud = (RectTransform)canvas.transform;

            _items = TryGetComponent<ActionItemFinder>(out var finder) ? finder : gameObject.AddComponent<ActionItemFinder>();
            _items.Init(_head);
            _items.Changed += MarkDirty;
            _items.Spoke += Say;
            if (TryGetComponent(out _voice) && _voice.enabled)
            {
                _voice.Heard += text => { if (!_entry.Active && !developerPanel) _patient.OnHeard(text); };
                _voice.FeedbackHeard += (context, text) =>
                {
                    if (!isActiveAndEnabled || _entry.Active || developerPanel || context != _patient.FeedbackListeningContext) return;
                    _patient.OnHeard(text, feedbackOnly: true);
                    _voice.ListenForFeedback(_patient.FeedbackListeningContext);
                };
                _voice.Changed += MarkDirty;
            }
            else _voice = null;
            if (ghostModel != null) _ghost = GhostCompanion.Spawn(ghostModel, transform, _head); // appears in the first view, then stays
            _patient = new ActionPatientView(_care, _items, _voice, _ghost != null, Say, Repeat, _entry.GoToStart, _entry.NewRun);
            Refresh();
        }
        void OnDisable() => _voice?.ListenForFeedback(null);
        void OnDestroy() { if (_care != null) _care.Changed -= MarkDirty; _entry?.Dispose(); }
        void MarkDirty() => _dirty = true;

        /// <summary>The guide says a line: in the character's bubble and aloud.</summary>
        void Say(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            _lastLine = line;
            if (_ghost != null) _ghost.Say(line);
            if (_voice != null) _voice.Speak(line);
        }

        void Repeat()
        {
            if (_ghost != null) _ghost.Repeat();
            if (_voice != null) _voice.Speak(_lastLine);
        }

        static bool KeyDown(Key k) => Keyboard.current != null && Keyboard.current[k].wasPressedThisFrame;

        void Update()
        {
            if (_care == null) return;
            if (OVRInput.GetDown(OVRInput.Button.Four) || KeyDown(Key.F1)) { developerPanel = !developerPanel; _layoutKey = null; _dirty = true; }
            _items.Sync();
            if (_entry.Active || developerPanel) _voice?.ListenForFeedback(null);
            if (_entry.Active)
            {
                _entry.Tick();
                if (_dirty) Refresh();
                return;
            }
            if (!developerPanel)
            {
                _patient.Tick();
                if (OVRInput.GetDown(OVRInput.Button.One) || KeyDown(Key.Space) || KeyDown(Key.Enter)) _patient.Primary();
                else if (OVRInput.GetDown(OVRInput.Button.Three) || KeyDown(Key.X)) _patient.Find();
                else if (OVRInput.GetDown(OVRInput.Button.Two) || KeyDown(Key.B)) _patient.SkipCheck();
                else if (OVRInput.GetDown(OVRInput.Button.PrimaryThumbstick) || KeyDown(Key.V)) { if (_voice != null) _voice.ToggleListening(); }
                else if (KeyDown(Key.R)) Repeat();
                _voice?.ListenForFeedback(_entry.Active ? null : _patient.FeedbackListeningContext);
                if (_dirty) Refresh();
                return;
            }
            if (_shownAutoAdvance != _care.autoAdvance || _shownMode != _care.PromptMode) _dirty = true;
            var kb = Keyboard.current;
            if (OVRInput.GetDown(OVRInput.Button.One) || (kb != null && kb.spaceKey.wasPressedThisFrame))
            { if (!_care.Started) _care.Begin(); else if (_care.Session?.CanAdvance == true) _care.Next(); else _care.VerifyNow(); }
            if (kb != null && kb.pKey.wasPressedThisFrame && _care.Started) _care.TogglePause();
            if (kb != null && kb.rKey.wasPressedThisFrame && _care.Started && _care.Session?.Completed == false) _care.Retry();
            if (!_care.Started && kb != null && kb.fKey.wasPressedThisFrame) _care.FindItems();
            if (Application.isEditor && _care.CameraSource.captureViewCameraInEditor && _care.Session?.Procedure.procedure_title == "Tabletop requirement flow")
            {
                if (_preview == null && HeadPose.Ready(_head, _previewSince)) BuildPreview();
            }
            else if (_preview != null) { Destroy(_preview); _preview = null; }
            if (_dirty) Refresh();
        }
        void Refresh()
        {
            _dirty = false;
            _shownAutoAdvance = _care.autoAdvance;
            _shownMode = _care.PromptMode;
            var session = _care.Session;
            if (_entry.Active)
            {
                string entryKey = _entry.LayoutKey;
                if (entryKey == _layoutKey) return;
                _layoutKey = entryKey; _status = null; ClearPanel();
                _entry.Build(_hud);
                return;
            }
            if (!developerPanel)
            {
                string patientKey = _patient.LayoutKey;
                if (patientKey == _layoutKey) return;
                _layoutKey = patientKey; _status = null; ClearPanel();
                _patient.Build(_hud);
                return;
            }
            string key = session == null ? _care.LoadError : session.RunId + ":" + session.ActionIndex + ":" + session.Phase + ":" + _care.Started + ":" + session.Applicability + ":" + _care.SkippedActionNotice + ":" + _care.autoSkipNotApplicable + ":" + _care.autoAdvance;
            key += ":" + _shownMode;
            if (session?.TracksAttemptInRoi == true) key += ":" + session.ResultCheckRequested;
            if (!_care.Started) key += ":" + _care.CloudLoading + ":" + _care.CloudError + ":" + _care.Scanning;
            if (session?.HasAssistance == true)
                key += ":" + session.AttemptId + ":" + string.Join(",", session.AssistanceChecks.Select(q => q.requirement_id));
            if (key != _layoutKey || _status == null) { _layoutKey = key; Build(); }
            if (_status == null) return;
            if (_supplies != null)
                _supplies.text = _care.SupplyGuidanceStatus ?? "Keep the supplies in view. You can also check them manually.";
            _status.text = (_care.Paused ? "PAUSED · " : "") + _care.Status + "\n" + (_care.LastProvider ?? "Qwen / selected project backend") +
                (_care.LastPromptUse == null ? "" : " · " + _care.LastPromptUse) +
                (Application.isEditor && _care.CameraSource.editorTestImage != null ? " · EDITOR TEST IMAGE" :
                 _care.CameraSource.captureViewCameraInEditor && Application.isEditor ? " · EDITOR VIRTUAL CAMERA" : " · HEADSET RGB") +
                (_care.RuleWindowStatus == null ? "" : "\n" + _care.RuleWindowStatus);
            if (_next != null) _next.interactable = !_care.Paused && session?.CanAdvance == true;
            if (_completeManually != null) _completeManually.interactable = !_care.Paused && session.CanConfirmActionCompletion;
            if (_checkNow != null) _checkNow.interactable = !_care.Paused && !_care.InFlight && !session.HasLatchedViolation &&
                session.Applicability != ActionRequirementSession.NotApplicable &&
                (session.CheckingApplicability || session.CurrentChecks.Length > 0);
            if (_findItems != null) _findItems.interactable = _care.CanFindItems;
            if (_resumeAttempt != null) _resumeAttempt.interactable = !_care.Paused && session.CanResumeAttempt;
            foreach (var item in _confirmationButtons)
                item.button.interactable = !_care.Paused && session.CanConfirmRequirement(item.id) &&
                    (!(session.UsesTiming || session.HasViolationChecks) || session.DependenciesMet());
            foreach (var button in _conditionalButtons) button.interactable = !session.HasLatchedViolation;
            var displayChecks = session.DisplayChecks;
            foreach (var pair in _labels)
            {
                var result = session.Result(pair.Key);
                var check = displayChecks.FirstOrDefault(q => q.requirement_id == pair.Key);
                if (check?.IsViolationOnly == true && result?.status == null)
                {
                    pair.Value.text = "—";
                    pair.Value.color = Theme.Muted;
                    continue;
                }
                bool waiting = result?.status == ActionRequirementSession.No && check?.IsTiming == true;
                string status = result?.status switch
                {
                    ActionRequirementSession.Observed => "Violation observed",
                    ActionRequirementSession.NotObserved => "Not seen in these views",
                    _ => waiting ? "waiting" : result?.status ?? (check?.IsProcess == true ? "Awaiting observation" : "unknown")
                };
                pair.Value.text = status + (_care.Session.IsHumanConfirmed(pair.Key) ? " · operator confirmed" : "") +
                    (string.IsNullOrEmpty(result?.reason) ? "" : " — " + result.reason);
                bool alert = result?.status == ActionRequirementSession.Observed || (!waiting && result?.status == ActionRequirementSession.No);
                pair.Value.color = alert ? Theme.Red : result?.status == ActionRequirementSession.Yes ? Theme.PrimaryDark : Theme.Muted;
            }
        }
        void ClearPanel() { Ui.Clear(_hud); _labels.Clear(); _confirmationButtons.Clear(); _conditionalButtons.Clear(); _next = _completeManually = _checkNow = _findItems = _resumeAttempt = null; _supplies = null; }
        void Build()
        {
            _status = null; ClearPanel();
            var panel = Ui.Card(_hud, "Phase-aware guidance", 1020, Theme.Panel, new RectOffset(28, 28, 24, 24), 10);
            Ui.Place(panel.rectTransform, new Vector2(0.5f, 0.5f), Vector2.zero, 1020);
            bool atomic = _care.PromptMode == ActionVerificationMode.AtomicVQA;
            Ui.PillRow(panel.transform, "ACTION REQUIREMENTS · " + (atomic ? "ATOMIC VQA" : "CONDITION") +
                $" · {_care.verificationInterval:0.##} s polling slots", Theme.PrimaryDark, Theme.PrimaryBg);
            if (_care.Session == null)
            {
                _status = Ui.Text(panel.transform, _care.LoadError, 20, Theme.Red);
                if (_care.showEntry) Ui.Button(panel.transform, "Start screen", false, _entry.GoToStart);
                return;
            }
            var s = _care.Session;
            Ui.Text(panel.transform, (_care.Patient != null ? _care.Patient.Name + " · " : "") + s.Procedure.procedure_title, 26, Theme.Text, true);
            if (!s.Completed) Ui.Button(panel.transform, _care.autoAdvance ? "Auto advance: On" : "Auto advance: Off", false, _care.ToggleAutoAdvance);
            if (!string.IsNullOrEmpty(_care.SkippedActionNotice))
                Ui.Note(panel.transform, _care.SkippedActionNotice, Theme.PrimaryDark, Theme.PrimaryBg);
            if (!_care.Started)
            {
                Ui.Text(panel.transform, (_care.PlanSource ?? "") + (_care.CloudLoading ? " · checking the cloud…" : ""), 15, Theme.Muted);
                if (!string.IsNullOrEmpty(_care.CloudError))
                    Ui.Note(panel.transform, (_care.Patient != null ? "Care plan not refreshed: " : "Cloud plan unavailable, using the bundled plan: ") + _care.CloudError, Theme.Amber, Theme.AmberBg);
                Ui.Text(panel.transform, $"{s.Procedure.steps.Length} steps · {s.ActionCount} actions · Simulation", 19, Theme.Text);
                if (!string.IsNullOrWhiteSpace(s.Procedure.task_goal) && s.Procedure.task_goal != s.Procedure.procedure_title)
                    Ui.Text(panel.transform, s.Procedure.task_goal, 17, Theme.Text);
                if (_care.Inventory.Length > 0)
                {
                    Ui.Text(panel.transform, "Supplies for this procedure", 19, Theme.Text, true);
                    Ui.Text(panel.transform, string.Join(" · ", _care.Inventory), 17, Theme.Text);
                    _supplies = Ui.Text(panel.transform, "", 17, Theme.Muted);
                }
                var modes = Ui.Row(panel.transform, "Verification mode for this run", 10);
                Ui.Button(modes.transform, "Condition", !atomic, () => _care.SelectVerificationMode(ActionVerificationMode.Condition));
                Ui.Button(modes.transform, "Atomic VQA", atomic, () => _care.SelectVerificationMode(ActionVerificationMode.AtomicVQA));
                string modeHint = !atomic ? "Use the original conditions for this run." :
                    s.ReviewedQuestionCount == 0 ? "No reviewed questions are available. This run will use original conditions." :
                    $"{s.ReviewedQuestionCount} reviewed questions available. Other checks use their original wording.";
                Ui.Text(panel.transform, modeHint, 16, atomic && s.ReviewedQuestionCount == 0 ? Theme.Amber : Theme.Muted);
                var cases = Ui.Row(panel.transform, "Examples", 8);
                foreach (var asset in _care.examples.Where(a => a != null && _care.Patient == null))
                {
                    var local = asset;
                    var label = asset.name == "burn_care_action_requirements" ? "Burn Care (4)" :
                        asset.name == "burn_action_requirements" ? "Burn (actions)" : asset.name.Replace("_action_requirements", "").Replace("_", " ");
                    Ui.Button(cases.transform, label, local == _care.procedureJson && _care.PlanSource?.StartsWith("Bundled:") == true, () => _care.Load(local));
                }
                if (_care.loadFromCloud && !string.IsNullOrWhiteSpace(_care.cloudUrl))
                    Ui.Button(cases.transform, "Cloud plan", false, _care.ReloadFromCloud).interactable = !_care.CloudLoading;
                if (_care.showEntry) Ui.Button(cases.transform, "Start screen", false, _entry.GoToStart);
                var start = Ui.Row(panel.transform, "Preparation", 10);
                if (_care.Inventory.Length > 0)
                    _findItems = Ui.Button(start.transform, "Look again", false, _care.FindItems, "F");
                Ui.Button(start.transform, _care.Scanning ? "Skip scan and begin" : "Begin", true, _care.Begin, "A");
            }
            else if (s.Completed)
            {
                Ui.Note(panel.transform, "All Actions finished. Model confirmations and operator confirmations remain distinguishable in the history.", Theme.PrimaryDark, Theme.PrimaryBg);
                if (!string.IsNullOrWhiteSpace(s.Procedure.completion_note))
                    Ui.Note(panel.transform, s.Procedure.completion_note, Theme.Red, Theme.RedBg);
                Ui.Text(panel.transform, _care.ReportPath ?? "", 14, Theme.Muted);
                Ui.Button(panel.transform, "New run", true, _entry.NewRun);
            }
            else
            {
                Ui.Text(panel.transform, $"Step {s.StepIndex + 1}/{s.Procedure.steps.Length}: {s.CurrentStep.step_name} · Action {s.ActionIndex + 1}/{s.ActionCount}", 17, Theme.Muted);
                Ui.Text(panel.transform, s.CurrentAction.instruction, 23, Theme.Text, true);
                bool notApplicable = s.Applicability == ActionRequirementSession.NotApplicable;
                var title = s.Phase switch
                {
                    ActionCheckPhase.Ready => "READY · WAITING FOR START",
                    ActionCheckPhase.InProgress => "MONITORING ACTION",
                    ActionCheckPhase.AttemptEnded => "ATTEMPT ENDED · CHECK RESULT",
                    ActionCheckPhase.NeedsCorrection => "RECHECK RESULT",
                    ActionCheckPhase.Preconditions => "BEFORE THE ACTION",
                    _ => notApplicable ? "NOT APPLICABLE" : s.CurrentAction.manual_completion_required ? "MANUAL COMPLETION" : s.HasTemporalChecks ? "RESULT AND PROCESS CHECKS" : "RESULT CHECK"
                };
                if (s.HasAssistance) ShowAssistance(panel.transform, s);
                else Ui.PillRow(panel.transform, title, Theme.Lav, Theme.LavBg);
                if (notApplicable)
                    Ui.Note(panel.transform, "This conditional Action does not apply: " + s.CurrentAction.applicability_condition +
                        (_care.autoAdvance || _care.autoSkipNotApplicable ? "\nIt will be skipped automatically when progression is allowed." : "\nYou can skip this Action. Select Skip Action to continue."), Theme.PrimaryDark, Theme.PrimaryBg);
                if (s.ConditionalActions.Any(a => a.action_id != s.CurrentAction.action_id))
                {
                    var conditional = Ui.Row(panel.transform, "Conditional Actions", 8);
                    foreach (var a in s.ConditionalActions.Where(a => a.action_id != s.CurrentAction.action_id))
                    {
                        string id = a.action_id;
                        _conditionalButtons.Add(Ui.Button(conditional.transform, id + " · " + a.instruction.Substring(0, Mathf.Min(26, a.instruction.Length)), false,
                            () => _care.SelectConditionalAction(id)));
                    }
                }
                if (s.CheckingApplicability)
                {
                    Ui.Text(panel.transform, s.CurrentAction.applicability_condition, 19, Theme.Text);
                    var row = Ui.Row(panel.transform, "Applicability", 12);
                    Ui.Button(row.transform, "Condition applies", false, () => _care.ConfirmApplicability(true));
                    Ui.Button(row.transform, "Does not apply", false, () => _care.ConfirmApplicability(false));
                }
                var checks = s.DisplayChecks.OrderByDescending(q => s.AssistanceFor(q.requirement_id) != null).ToArray();
                Transform checksParent = RequirementsArea(panel.transform, checks.Length, s.HasAssistance);
                string previousCategory = null;
                foreach (var q in checks)
                {
                    if (q.category != "precondition" && q.category != previousCategory)
                        Ui.Text(checksParent, q.IsViolationOnly ? "Watch for violations · sampled views only" :
                            q.IsTiming ? "Timing · change between views" : q.category == "error_compliance"
                            ? s.AfterEnd ? "Execution rules · recorded during this attempt" : "Execution rules · recent views (up to 5 s)"
                            : "Completion · latest view", 16, Theme.Text, true);
                    previousCategory = q.category;
                    bool highlighted = s.AssistanceFor(q.requirement_id) != null;
                    var color = highlighted ? s.HasLatchedViolation ? Theme.RedBg : Theme.AmberBg : Theme.Surface;
                    var row = Ui.Card(checksParent, q.requirement_id, 0, color, new RectOffset(12, 12, 8, 8), 4, 12);
                    Ui.Text(row.transform, q.category + " · " + q.requirement_id + (q.requires_expert_review ? " · author review required" : ""), 13, Theme.Muted);
                    Ui.Text(row.transform, q.condition, 18, Theme.Text);
                    _labels[q.requirement_id] = Ui.Text(row.transform, q.IsProcess ? "Awaiting observation" : "unknown", 14, Theme.Muted);
                    _labels[q.requirement_id].richText = false;
                    if (q.IsViolationOnly || s.HasLatchedViolation) continue;
                    string id = q.requirement_id;
                    var buttons = Ui.Row(row.transform, "Operator confirmation", 10);
                    string label = q.category == AttemptCondition.Initiation ? "I started" : q.category == AttemptCondition.End ? "I stopped" : "Confirm myself";
                    _confirmationButtons.Add((id, Ui.Button(buttons.transform, label, false, () => _care.Confirm(id))));
                    if (!string.IsNullOrWhiteSpace(q.applicability_condition))
                        _confirmationButtons.Add((id, Ui.Button(buttons.transform, "Not applicable", false, () => _care.Confirm(id, true))));
                }
                if (!s.DependenciesMet() && s.Applicability != ActionRequirementSession.NotApplicable)
                    Ui.Note(panel.transform, "A graph prerequisite has not been confirmed. The session will not infer it from the goal or a missing observation.", Theme.Amber, Theme.AmberBg);
                if (s.AfterEnd) _resumeAttempt = Ui.Button(panel.transform, "Still working", false, _care.ResumeAttempt);
                if (s.CheckingResult && !s.HasLatchedViolation && s.Applicability != ActionRequirementSession.NotApplicable && s.RequiresManualConfirmation)
                {
                    var items = s.ManualConfirmationItems;
                    string note = items.Length == 0
                        ? "No reliable completion claim can be judged from one image. Perform the instruction, then explicitly confirm completion."
                        : "Confirm these items yourself:\n" + string.Join("\n", items.Select(item => "• " + item));
                    var confirmation = Ui.Note(panel.transform, note, Theme.Amber, Theme.AmberBg);
                    confirmation.GetComponentInChildren<TextMeshProUGUI>().richText = false;
                    _completeManually = Ui.Button(panel.transform, s.HasStaticChecks ? "Confirm manual checks" : "Confirm Action completed",
                        false, _care.ConfirmActionCompletion);
                }
                var controls = Ui.Row(panel.transform, "Controls", 10);
                if (!notApplicable && !s.HasLatchedViolation)
                    _checkNow = Ui.Button(controls.transform, s.RecheckingResult ? "Recheck" : "Check now", false, _care.VerifyNow);
                if (s.CanRequestResultCheck) Ui.Button(controls.transform, _care.EndActionLabel, false, _care.CheckResult);
                Ui.Button(controls.transform, notApplicable ? "Recheck condition" : "Retry Action", false, _care.Retry, "R");
                Ui.Button(controls.transform, "Pause / resume", false, _care.TogglePause, "P");
                _next = Ui.Button(controls.transform, notApplicable ? "Skip Action" : "Next Action", true, _care.Next, "A");
                Ui.Button(panel.transform, "Restart procedure", false, _care.Restart);
                if (Application.isEditor && _care.CameraSource.captureViewCameraInEditor && s.Procedure.procedure_title == "Tabletop requirement flow")
                    Ui.Button(panel.transform, "Editor: simulate current Action (camera must still verify)", false, Simulate);
            }
            _status = Ui.Text(panel.transform, "", 15, Theme.Muted);
        }

        static void ShowAssistance(Transform parent, ActionRequirementSession session)
        {
            var items = session.AssistanceChecks;
            var first = items[0];
            var issue = session.AssistanceFor(first.requirement_id);
            bool blocked = session.HasLatchedViolation;
            var card = Ui.Card(parent, "Error assistance", 0, blocked ? Theme.RedBg : Theme.AmberBg,
                new RectOffset(14, 14, 10, 10), 4, 12);
            string title = first.is_global ? "PROCEDURE BLOCKED" : blocked ? "ATTEMPT BLOCKED" : "CHECK THE RESULT";
            string count = items.Length > 1 ? $" · {items.Length} highlighted items" : "";
            Ui.Text(card.transform, title + " · " + first.requirement_id + count, 16, blocked ? Theme.Red : Theme.Amber, true).richText = false;
            string target = first.IsViolationOnly ? "Recorded violation" : blocked ? "Plan requirement" : "Match this plan requirement";
            Ui.Text(card.transform, target + " · " + first.condition, 19, Theme.Text, true).richText = false;
            Ui.Text(card.transform, "Earlier observation · " + issue.reason, 16, Theme.Text).richText = false;
        }

        Transform RequirementsArea(Transform parent, int count, bool assistance)
        {
            if (count <= (assistance ? 1 : 2)) return parent;
            var navigation = Ui.Row(parent, "Scroll requirements", 12);
            var viewport = Ui.Rect("Requirements viewport", parent);
            Ui.Fixed(viewport.gameObject, -1, assistance ? 270 : 400);
            var background = viewport.gameObject.AddComponent<Image>(); background.color = Theme.Surface;
            viewport.gameObject.AddComponent<RectMask2D>();
            var content = Ui.Rect("Requirements content", viewport);
            content.anchorMin = new Vector2(0, 1); content.anchorMax = new Vector2(1, 1); content.pivot = new Vector2(0.5f, 1); content.sizeDelta = Vector2.zero;
            Ui.VStack(content.gameObject, new RectOffset(), 8);
            content.gameObject.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            var scroll = viewport.gameObject.AddComponent<ScrollRect>();
            scroll.viewport = viewport; scroll.content = content; scroll.horizontal = false; scroll.vertical = true;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            Ui.Button(navigation.transform, "Requirements ↑", false, () => scroll.verticalNormalizedPosition = Mathf.Clamp01(scroll.verticalNormalizedPosition + 0.4f));
            Ui.Button(navigation.transform, "Requirements ↓", false, () => scroll.verticalNormalizedPosition = Mathf.Clamp01(scroll.verticalNormalizedPosition - 0.4f));
            return content;
        }

        void BuildPreview()
        {
            _preview = new GameObject("Action Flow Editor Props");
            Vector3 forward = Vector3.ProjectOnPlane(_head.forward, Vector3.up).normalized;
            if (forward.sqrMagnitude < 0.01f) forward = Vector3.forward;
            _preview.transform.SetPositionAndRotation(_head.position + forward * 0.75f + Vector3.down * 0.22f, Quaternion.LookRotation(forward));
            Make("Tray", new Vector3(0, 0, 0), new Vector3(0.36f, 0.02f, 0.25f), new Color(0.72f, 0.72f, 0.72f));
            _pad = Make("Blue pad", new Vector3(-0.27f, 0.02f, 0), new Vector3(0.16f, 0.012f, 0.14f), Color.blue);
            _block = Make("Red block", new Vector3(0.27f, 0.04f, 0), new Vector3(0.07f, 0.07f, 0.07f), Color.red);
            _strap = new GameObject("Yellow strap").transform; _strap.SetParent(_preview.transform, false);
            _strap.localPosition = new Vector3(0, 0.03f, 0.2f);
            var band = Make("Strap length", Vector3.zero, new Vector3(0.1f, 0.005f, 0.016f), Color.yellow);
            band.SetParent(_strap, false);
        }
        Transform Make(string name, Vector3 position, Vector3 scale, Color color)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube); go.name = name; go.transform.SetParent(_preview.transform, false);
            go.transform.localPosition = position; go.transform.localScale = scale;
            go.GetComponent<Renderer>().material.color = color; return go.transform;
        }
        void Simulate()
        {
            if (_preview == null) BuildPreview();
            switch (_care.Session.CurrentAction.action_id)
            {
                case "A1": _pad.localPosition = new Vector3(0, 0.016f, 0); break;
                case "A2": _block.localPosition = new Vector3(0, 0.057f, 0); break;
                case "A3":
                    _strap.localPosition = Vector3.zero;
                    foreach (Transform child in _strap) Destroy(child.gameObject);
                    foreach (float side in new[] { -1f, 1f })
                    {
                        var band = Make("Wrapped strap", new Vector3(side * 0.037f, 0.057f, 0), new Vector3(0.006f, 0.08f, 0.018f), Color.yellow);
                        band.SetParent(_strap, true);
                    }
                    var top = Make("Strap over block", new Vector3(0, 0.096f, 0), new Vector3(0.08f, 0.006f, 0.018f), Color.yellow);
                    top.SetParent(_strap, true);
                    break;
            }
            // Simulation changes only the rendered objects. It never writes a verification result.
        }
    }
}
