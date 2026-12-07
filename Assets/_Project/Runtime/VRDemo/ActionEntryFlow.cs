using System;
using System.Threading;
using System.Threading.Tasks;
using HomeCare.Procedures.Actions;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace AHC.VR
{
    /// <summary>
    /// Entry screens before V3 care guidance (Figma XR page, VE1–VE4): pair this headset with a patient, confirm the
    /// patient before every session, or open the James Carter demo without pairing.
    /// </summary>
    public sealed class ActionEntryFlow : IDisposable
    {
        enum View { Welcome, Code, Confirm, Wrong, Record, Done }
        const float PollSeconds = 2;

        readonly ActionGuidanceSession _care;
        readonly Action _changed;
        readonly CancellationTokenSource _lifetime = new();
        CancellationTokenSource _pairingRun;
        HeadsetPairing _pairing;
        readonly NurseRecordingFlow _recording;
        View _view;
        string _notice, _error;
        TextMeshProUGUI _countdown;

        public bool Active => _view != View.Done;

        public ActionEntryFlow(ActionGuidanceSession care, Action changed)
        {
            _care = care; _changed = changed;
            _recording = new NurseRecordingFlow(care, changed, () => { if (_care.Patient != null) Confirm(_care.Patient); else Show(View.Welcome); });
            _care.Unpaired += OnUnpaired;
            if (!care.showEntry) { _view = View.Done; return; }
            var paired = HeadsetPairing.Load();
            if (paired != null) Confirm(paired);
        }

        public void Dispose()
        {
            _care.Unpaired -= OnUnpaired;
            StopPairing();
            _recording.Dispose();
            _lifetime.Cancel(); _lifetime.Dispose();
        }

        /// <summary>After a finished session: a real patient is confirmed again before the next one.</summary>
        public void NewRun()
        {
            _care.Restart();
            if (_care.Patient != null) Show(View.Confirm);
        }

        public void GoToStart()
        {
            if (_care.Started) return;
            StopPairing();
            _notice = null;
            Show(View.Welcome);
        }

        public string LayoutKey => "entry:" + _view + ":" + _notice + ":" + _error + ":" + _pairing?.Code + ":" + _care.Session?.RunId + ":" +
                                   (_view == View.Record ? _recording.LayoutKey : "") + ":" + _care.Plan?.Version + ":" + _care.Plan?.FromCache + ":" + _care.CloudLoading + ":" + _care.CloudError;

        public void Tick()
        {
            if (_view == View.Record) { _recording.Tick(); return; }
            if (_view != View.Code || _countdown == null || _pairing?.Code == null) return;
            int left = Mathf.Max(0, (int)(_pairing.ExpiresAt - DateTime.UtcNow).TotalSeconds);
            _countdown.text = left > 0 ? $"Expires in {left / 60}:{left % 60:00}" : "This code has expired. Choose New code.";
        }

        void Show(View view) { _view = view; _error = null; _changed(); }

        void OpenDemo() { StopPairing(); _care.OpenDemo(); Show(View.Done); }

        // The recording demo is its own scene. In the Editor (Quest Link) it opens even when it is not in the build list.
#if UNITY_EDITOR
        static bool CanOpenNurseDemo => System.IO.File.Exists(NurseDemoPath);
        static void OpenNurseDemo() => UnityEditor.SceneManagement.EditorSceneManager.LoadSceneInPlayMode(NurseDemoPath, new LoadSceneParameters(LoadSceneMode.Single));
        const string NurseDemoPath = "Assets/_Project/Scenes/VRGuidanceDemo.unity";
#else
        const string NurseDemoScene = "VRGuidanceDemo";
        static bool CanOpenNurseDemo => Application.CanStreamedLevelBeLoaded(NurseDemoScene);
        static void OpenNurseDemo() => SceneManager.LoadScene(NurseDemoScene);
#endif

        void Confirm(PairedPatient paired) { _care.OpenPatient(paired); Show(View.Confirm); }

        void OnUnpaired()
        {
            StopPairing();
            _recording.Dispose();
            _notice = "This headset is no longer paired. The saved care plan was removed.";
            Show(View.Welcome);
        }

        void StopPairing()
        {
            _pairingRun?.Cancel(); _pairingRun?.Dispose(); _pairingRun = null;
            _pairing = null;
        }

        async void StartPairing()
        {
            StopPairing();
            _notice = null;
            var run = _pairingRun = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            var token = run.Token;
            var pairing = _pairing = new HeadsetPairing();
            Show(View.Code);
            try
            {
                await pairing.StartAsync(_care.cloudUrl, token);
                if (token.IsCancellationRequested) return;
                _changed();
                while (pairing.ExpiresAt > DateTime.UtcNow)
                {
                    await Task.Delay(TimeSpan.FromSeconds(PollSeconds), token);
                    string status;
                    try { status = await pairing.PollAsync(_care.cloudUrl, token); }
                    catch (InvalidOperationException) { continue; } // a short network problem: keep waiting
                    if (token.IsCancellationRequested) return;
                    if (status == "paired") { StopPairing(); Confirm(HeadsetPairing.Load()); return; }
                    if (status == "expired") return;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                if (token.IsCancellationRequested) return;
                _error = e.Message;
                _changed();
            }
        }

        // ---- panels ----

        // A white button disappears on the white panel, so secondary buttons get a light fill.
        internal static void Secondary(Transform parent, string label, UnityEngine.Events.UnityAction onClick) =>
            Ui.Button(parent, label, false, onClick, stretch: true).GetComponent<HomeCare.Guidance.HandPokeButton>().SetBaseColor(Theme.Border);

        public void Build(RectTransform hud)
        {
            _countdown = null;
            var panel = Ui.Card(hud, "Entry", 720, Theme.Panel, new RectOffset(36, 36, 36, 36), 18);
            Ui.Place(panel.rectTransform, new Vector2(0.5f, 0.5f), Vector2.zero, 720);
            var p = panel.transform;
            if (_view == View.Code) BuildCode(p);
            else if (_view == View.Confirm) BuildConfirm(p);
            else if (_view == View.Wrong) BuildWrong(p);
            else if (_view == View.Record) _recording.Build(p);
            else BuildWelcome(p);
        }

        void BuildWelcome(Transform p)
        {
            Ui.PillRow(p, "Welcome", Theme.Primary, Theme.PrimaryBg);
            Ui.Text(p, "Who is this headset for?", 34, Theme.Text, true);
            if (_notice != null) Ui.Note(p, _notice, Theme.Amber, Theme.AmberBg);
            var paired = HeadsetPairing.Load();
            if (paired != null) Ui.Button(p, "Continue with " + paired.Name, true, () => Confirm(paired));
            else Ui.Text(p, "Pair it once with a patient. After that it opens their care plan by itself.", 18, Theme.Muted);
            if (paired != null) Secondary(p, "Pair with someone else", StartPairing);
            else Ui.Button(p, "Pair this headset", true, StartPairing);

            var box = Ui.Image(p, "Demo", Theme.Surface, Sprites.Rounded(22));
            Ui.VStack(box.gameObject, new RectOffset(20, 20, 16, 16), 12);
            var head = Ui.Row(box.transform, "Head", 8);
            Ui.Text(head.transform, "Try the demo", 20, Theme.Text, true);
            Ui.Pill(head.transform, "Demo data", Theme.Lav, Theme.LavBg);
            Ui.Text(box.transform, "James Carter · Burn Dressing Change. No pairing needed.", 16, Theme.Muted);
            var roles = Ui.Row(box.transform, "Roles", 12);
            if (CanOpenNurseDemo) Ui.Button(roles.transform, "Nurse", false, OpenNurseDemo, stretch: true);
            Ui.Button(roles.transform, "Caregiver / patient", false, OpenDemo, stretch: true);
        }

        void BuildCode(Transform p)
        {
            Ui.PillRow(p, "Pair this headset", Theme.Primary, Theme.PrimaryBg);
            Ui.Text(p, "Enter this code on the nurse’s phone", 34, Theme.Text, true);
            Ui.Text(p, "On the patient’s page, open Devices and choose Pair headset.", 18, Theme.Muted);
            if (_error != null) Ui.Note(p, "Could not get a code. " + _error, Theme.Red, Theme.RedBg);
            else
            {
                var box = Ui.Image(p, "Code", Theme.Surface, Sprites.Rounded(22));
                Ui.VStack(box.gameObject, new RectOffset(20, 20, 26, 26), 8);
                string code = _pairing?.Code;
                var digits = Ui.Text(box.transform, code == null ? "…" : code.Substring(0, 3) + " " + code.Substring(3), 84, Theme.PrimaryDark, true, wrap: false);
                digits.alignment = TextAlignmentOptions.Center;
                _countdown = Ui.Text(box.transform, "", 17, Theme.Muted);
                _countdown.alignment = TextAlignmentOptions.Center;
                Tick();
                Ui.Note(p, "Waiting for the nurse…", Theme.Lav, Theme.LavBg);
            }
            var row = Ui.Row(p, "Actions", 12);
            Secondary(row.transform, "Back", GoToStart);
            Secondary(row.transform, "New code", StartPairing);
        }

        void BuildConfirm(Transform p)
        {
            var patient = _care.Patient;
            if (patient == null) { BuildWelcome(p); return; }
            var plan = _care.Plan;
            Ui.PillRow(p, "Paired", Theme.PrimaryDark, Theme.PrimaryBg);
            Ui.Text(p, "Is this the right patient?", 34, Theme.Text, true);
            Ui.Text(p, "Check before every session.", 18, Theme.Muted);
            string version = plan == null ? (_care.CloudLoading ? "Loading…" : "Not available")
                : "v" + plan.Version + (plan.UpdatedBy == "nurse" ? " · checked by a nurse" : " · not checked by a nurse yet") + (plan.FromCache ? " · offline copy" : "");
            Ui.Details(p, new (string, string, Color?)[]
            {
                ("Patient", patient.Name, null),
                ("Care plan", _care.Session != null ? _care.Session.Procedure.procedure_title : patient.ProcedureTitle, null),
                ("Nurse", patient.NurseName, null),
                ("Version", version, plan != null && plan.UpdatedBy != "nurse" ? Theme.Amber : null),
            });
            if (_care.Session == null && !_care.CloudLoading)
                Ui.Note(p, "The care plan could not be loaded. " + (_care.CloudError ?? _care.LoadError), Theme.Red, Theme.RedBg);
            if (_care.Session != null) Ui.Button(p, "Yes, continue", true, () => Show(View.Done));
            else if (!_care.CloudLoading) Ui.Button(p, "Try again", true, _care.ReloadFromCloud);
            Secondary(p, "No, someone else", () => Show(View.Wrong));
            Secondary(p, "I’m the nurse: record an instruction", () => { _recording.Open(); Show(View.Record); });
        }

        void BuildWrong(Transform p)
        {
            Ui.PillRow(p, "Stopped", Theme.Amber, Theme.AmberBg);
            Ui.Text(p, "Don’t start with this headset", 34, Theme.Text, true);
            Ui.Text(p, "It is paired with another patient. Ask your nurse to pair it again.", 18, Theme.Muted);
            Ui.Note(p, "Nothing was recorded or saved.", Theme.PrimaryDark, Theme.PrimaryBg);
            Ui.Button(p, "Pair again", true, StartPairing);
            Secondary(p, "Go to start", GoToStart);
        }
    }
}
