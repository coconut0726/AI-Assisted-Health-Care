using System;
using System.Threading;
using System.Threading.Tasks;
using HomeCare.Procedures.Actions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace AHC.VR
{
    /// <summary>
    /// The nurse records an instruction for the paired patient (Figma XR page, VR1–VR5): speak, check the words, and the
    /// server makes a draft plan. The plan in use changes only when the nurse accepts the draft on the phone.
    /// </summary>
    public sealed class NurseRecordingFlow : IDisposable
    {
        enum View { Ready, Recording, Reading, Check, Making, Sent, Failed }
        const int PageLength = 520;

        readonly ActionGuidanceSession _care;
        readonly Action _changed, _close;
        readonly NurseRecorder _recorder = new();
        CancellationTokenSource _run;
        View _view;
        string _error, _transcript, _title, _draft;
        Action _retry;
        int _page;
        float _waitingSince;
        TextMeshProUGUI _timer, _hint;
        readonly RectTransform[] _bars = new RectTransform[15];
        readonly float[] _levels = new float[15];
        float _nextBar;

        public NurseRecordingFlow(ActionGuidanceSession care, Action changed, Action close)
        {
            _care = care; _changed = changed; _close = close;
        }

        public void Dispose() { _run?.Cancel(); _run?.Dispose(); _run = null; _recorder.Cancel(); }

        public void Open() { Dispose(); _transcript = _title = _draft = null; Show(View.Ready); }

        public string LayoutKey => "rec:" + _view + ":" + _error + ":" + _page;

        void Show(View view) { _view = view; if (view != View.Failed) _error = null; _changed(); }

        void Fail(string message, Action retry) { _error = message; _retry = retry; Show(View.Failed); }

        void Close() { Dispose(); _close(); }

        void StartRecording()
        {
            NurseRecorder.RequestPermission(allowed =>
            {
                if (!allowed) { Fail("The microphone is not allowed. Allow it for this app in the headset's settings.", Open); return; }
                try
                {
#if UNITY_EDITOR
                    _recorder.testClip = _care.editorTestRecording;
#endif
                    _recorder.Start();
                    Array.Clear(_levels, 0, _levels.Length);
                    Show(View.Recording);
                }
                catch (Exception e) { Fail(e.Message, Open); }
            });
        }

        void Finish()
        {
            byte[] wav;
            try { wav = _recorder.Finish(); }
            catch (Exception e) { Fail(e.Message, Open); return; }
            Read(wav);
        }

        async void Read(byte[] wav)
        {
            var token = Begin(View.Reading);
            try
            {
                var reply = JObject.Parse(await CarePlanCloud.SendAsync("POST", _care.cloudUrl, Path("/transcribe"), _care.Patient?.Token, wav, "audio/wav", 180, token));
                if (token.IsCancellationRequested) return;
                _transcript = (string)reply["transcript"]; _title = (string)reply["title"]; _page = 0;
                Show(View.Check);
            }
            catch (Exception e) { Problem(e, token, () => Read(wav)); }
        }

        async void Make()
        {
            var token = Begin(View.Making);
            try
            {
                var body = new JObject { ["transcript"] = _transcript, ["title"] = _title }.ToString(Formatting.None);
                var reply = JObject.Parse(await CarePlanCloud.SendAsync("POST", _care.cloudUrl, Path("/drafts"), _care.Patient?.Token,
                    System.Text.Encoding.UTF8.GetBytes(body), "application/json", 540, token));
                if (token.IsCancellationRequested) return;
                _draft = (string)reply["procedure_title"] + "\n" + (int)reply["steps"] + " steps · " + (int)reply["actions"] + " actions";
                Show(View.Sent);
            }
            catch (Exception e) { Problem(e, token, Make); }
        }

        CancellationToken Begin(View view)
        {
            _run?.Cancel(); _run?.Dispose();
            _run = CancellationTokenSource.CreateLinkedTokenSource(_care.destroyCancellationToken);
            _waitingSince = Time.realtimeSinceStartup;
            Show(view);
            return _run.Token;
        }

        void Problem(Exception e, CancellationToken token, Action retry)
        {
            if (e is OperationCanceledException || token.IsCancellationRequested) return;
            if (e is CarePlanServerException { Code: 401 }) { Dispose(); _care.ForgetPairing(); return; }
            // With no words heard, sending the same recording again cannot help.
            Fail(e.Message, e is CarePlanServerException { Code: 400 or 422 } ? Open : retry);
        }

        string Path(string end) => "/api/patients/" + Uri.EscapeDataString(_care.Patient?.PatientId ?? "") + end;

        static string Clock(float seconds) => $"{(int)seconds / 60}:{(int)seconds % 60:00}";

        public void Tick()
        {
            if (_view == View.Making || _view == View.Reading)
            {
                if (_timer != null) _timer.text = Clock(Time.realtimeSinceStartup - _waitingSince);
                return;
            }
            if (_view != View.Recording || _timer == null) return;
            float level = _recorder.Tick();
            if (_recorder.Ended) { Finish(); return; }
            float seconds = _recorder.Seconds;
            _timer.text = Clock(seconds);
            if (Time.realtimeSinceStartup < _nextBar) return;
            _nextBar = Time.realtimeSinceStartup + 0.08f;
            Array.Copy(_levels, 1, _levels, 0, _levels.Length - 1);
            _levels[^1] = level;
            float loudest = 0;
            for (int i = 0; i < _bars.Length; i++)
            {
                if (_bars[i] != null) _bars[i].localScale = new Vector3(1, 0.12f + 0.88f * _levels[i], 1);
                loudest = Mathf.Max(loudest, _levels[i]);
            }
            _hint.text = (loudest > 0.08f ? "I can hear you" : seconds > 3 ? "I can’t hear you. Speak a little louder." : "Listening…") +
                         " · " + Clock(NurseRecorder.MaxSeconds - seconds) + " left";
        }

        // ---- panels ----

        public void Build(Transform p)
        {
            _timer = _hint = null;
            switch (_view)
            {
                case View.Ready: BuildReady(p); break;
                case View.Recording: BuildRecording(p); break;
                case View.Reading: BuildWaiting(p, "Reading your words…", "This takes a few seconds."); break;
                case View.Check: BuildCheck(p); break;
                case View.Making: BuildWaiting(p, "Making the care plan…", "The AI breaks your words into steps and checks. This takes about two minutes."); break;
                case View.Sent: BuildSent(p); break;
                default: BuildFailed(p); break;
            }
        }

        string PatientName => _care.Patient?.Name ?? "";

        void BuildReady(Transform p)
        {
            Ui.PillRow(p, "For the nurse", Theme.Primary, Theme.PrimaryBg);
            Ui.Text(p, "Record a care instruction", 34, Theme.Text, true);
            Ui.Text(p, "Show the procedure and explain each step out loud, up to 5 minutes.", 18, Theme.Muted);
            Ui.Details(p, new (string, string, Color?)[]
            {
                ("Patient", PatientName, null),
                ("Current plan", _care.Session != null ? _care.Session.Procedure.procedure_title : _care.Patient?.ProcedureTitle ?? "", null),
            });
            Ui.Note(p, "Say conditions and warnings out loud. Your words are turned into text and a draft plan. Nothing changes until you approve it on your phone.", Theme.PrimaryDark, Theme.PrimaryBg);
            Ui.Button(p, "Start recording", true, StartRecording);
            ActionEntryFlow.Secondary(p, "Back", Close);
        }

        void BuildRecording(Transform p)
        {
            var row = Ui.Row(p, "Status", 10);
            var dot = Ui.Image(row.transform, "Rec dot", Theme.Red, Sprites.Circle());
            Ui.Fixed(dot.gameObject, 16, 16);
            dot.gameObject.AddComponent<Pulse>().amount = 0.25f;
            Ui.Text(row.transform, "Recording", 18, Theme.Red, bold: true);
            _timer = Ui.Text(p, "0:00", 72, Theme.Text, true, wrap: false);
            _timer.alignment = TextAlignmentOptions.Center;
            var bars = Ui.Row(p, "Voice level", 8, TextAnchor.MiddleCenter);
            Ui.Fixed(bars.gameObject, -1, 64);
            for (int i = 0; i < _bars.Length; i++)
            {
                var bar = Ui.Image(bars.transform, "Bar", Theme.HeroTop);
                Ui.Fixed(bar.gameObject, 14, 60);
                _bars[i] = bar.rectTransform;
                _bars[i].localScale = new Vector3(1, 0.12f, 1);
            }
            _hint = Ui.Text(p, "Listening…", 18, Theme.Muted);
            _hint.alignment = TextAlignmentOptions.Center;
            Ui.Button(p, "Finish", true, Finish);
            ActionEntryFlow.Secondary(p, "Cancel", Open);
        }

        void BuildWaiting(Transform p, string title, string text)
        {
            Ui.PillRow(p, "Please wait", Theme.Lav, Theme.LavBg);
            Ui.Text(p, title, 34, Theme.Text, true);
            Ui.Text(p, text, 18, Theme.Muted);
            var box = Ui.Details(p, new (string, string, Color?)[] { ("Patient", PatientName, null), ("Time", "0:00", null) });
            var texts = box.GetComponentsInChildren<TextMeshProUGUI>();
            _timer = texts[^1];
            ActionEntryFlow.Secondary(p, "Cancel", Open);
        }

        void BuildCheck(Transform p)
        {
            Ui.PillRow(p, "Check the words", Theme.Primary, Theme.PrimaryBg);
            Ui.Text(p, "Is this what you said?", 34, Theme.Text, true);
            int pages = Mathf.Max(1, Mathf.CeilToInt(_transcript.Length / (float)PageLength));
            string part = _transcript.Substring(_page * PageLength, Mathf.Min(PageLength, _transcript.Length - _page * PageLength));
            var box = Ui.Image(p, "Transcript", Theme.Surface, Sprites.Rounded(22));
            Ui.VStack(box.gameObject, new RectOffset(20, 20, 16, 16), 6);
            Ui.Text(box.transform, (_page == 0 ? "“" : "…") + part + (_page == pages - 1 ? "”" : "…"), 19, Theme.Text).richText = false;
            if (pages > 1) Ui.Text(box.transform, $"Part {_page + 1} of {pages}", 15, Theme.Muted);
            Ui.Note(p, "You can correct details on your phone later.", Theme.Lav, Theme.LavBg);
            // The whole text has to be seen before it can be used.
            if (_page < pages - 1) Ui.Button(p, "Read on", true, () => { _page++; _changed(); });
            else Ui.Button(p, "Yes, make the plan", true, Make);
            ActionEntryFlow.Secondary(p, "Record again", Open);
        }

        void BuildSent(Transform p)
        {
            var lines = _draft.Split('\n');
            Ui.PillRow(p, "Draft saved", Theme.PrimaryDark, Theme.PrimaryBg);
            Ui.Text(p, "Review it on your phone", 34, Theme.Text, true);
            Ui.Text(p, "The plan in use has not changed yet.", 18, Theme.Muted);
            Ui.Details(p, new (string, string, Color?)[] { ("Patient", PatientName, null), ("Draft", lines[0], null), ("Content", lines[^1], null) });
            Ui.Note(p, "On your phone, open " + PatientName + " and choose Review.", Theme.Lav, Theme.LavBg);
            Ui.Button(p, "Done", true, Close);
        }

        void BuildFailed(Transform p)
        {
            Ui.PillRow(p, "Not done", Theme.Amber, Theme.AmberBg);
            Ui.Text(p, "That didn’t work", 34, Theme.Text, true);
            Ui.Note(p, _error ?? "", Theme.Red, Theme.RedBg);
            Ui.Button(p, "Try again", true, () => _retry?.Invoke());
            ActionEntryFlow.Secondary(p, "Back", Close);
        }
    }
}
