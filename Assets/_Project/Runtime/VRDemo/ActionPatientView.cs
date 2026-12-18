using System;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using HomeCare.Procedures.Actions;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace AHC.VR
{
    /// <summary>
    /// What the patient or caregiver sees in V3: the screens of the earlier caregiver flow (Figma XR page, VP1–VP5:
    /// supplies, step card with progress and "Done when", controls at the bottom right, done screen), driven by the
    /// Action session. Steps move on by themselves once the checks pass. Requirement ids, phases, polling, providers
    /// and operator tools stay in the developer panel (<see cref="ActionGuidanceController.developerPanel"/>).
    /// </summary>
    public sealed class ActionPatientView
    {
        readonly ActionGuidanceSession _care;
        readonly ActionItemFinder _items;
        readonly VoiceGuide _voice;
        readonly Action<string> _say;
        readonly Action _repeat, _home, _newRun;
        readonly bool _hasGhost;
        float _startedAt;
        string _spoken, _heard = "", _lastViolation;
        RectTransform _hud;

        public ActionPatientView(ActionGuidanceSession care, ActionItemFinder items, VoiceGuide voice, bool hasGhost,
            Action<string> say, Action repeat, Action home, Action newRun)
        {
            _care = care; _items = items; _voice = voice; _hasGhost = hasGhost;
            _say = say; _repeat = repeat; _home = home; _newRun = newRun;
        }

        ActionRequirementSession S => _care.Session;
        bool OnStep => S != null && _care.Started && !S.Completed;
        bool ManualDone => S.CanConfirmActionCompletion;
        string ManualLabel => S.HasStaticChecks ? "Confirm manual checks" : "I’ve done it";

        public string FeedbackListeningContext
        {
            get
            {
                if (!OnStep || _care.Paused || _care.InFlight || _care.HoldChecks || S.HasGlobalViolation) return null;
                if (S.HasLatchedViolation) return S.AttemptId + "/retry";
                return S.AwaitingManualRecheck && S.CanCapturePostconditions(Time.realtimeSinceStartupAsDouble)
                    ? S.AttemptId + "/recheck" : null;
            }
        }

        /// <summary>Everything the screen shows. The panel is rebuilt only when this changes.</summary>
        public string LayoutKey
        {
            get
            {
                var k = new StringBuilder("patient:");
                if (_voice != null && _voice.CanListen) k.Append(_voice.Listening).Append(_voice.Partial).Append(_heard).Append(':');
                if (S == null) return k.Append("none:").Append(_care.LoadError).Append(_care.CloudLoading).Append(_care.CloudError).ToString();
                k.Append(S.RunId).Append(':').Append(_care.Started).Append(':').Append(_care.PlanSource).Append(':');
                if (!_care.Started)
                {
                    k.Append(_care.CloudLoading).Append(_care.Scanning).Append(_care.SupplyGuidanceStatus);
                    foreach (var name in _care.Inventory) k.Append(name).Append(Located(name));
                    return k.ToString();
                }
                if (S.Completed) return k.Append("done").ToString();
                k.Append(S.ActionIndex).Append(S.Phase).Append(S.Applicability).Append(S.HasLatchedViolation).Append(S.ActionCompletionConfirmed)
                 .Append(S.CanAdvance).Append(S.ResultCheckRequested).Append(ManualDone).Append(_care.autoAdvance).Append(_care.autoVerify)
                 .Append(_care.Paused).Append(_items.Detecting).Append(_items.Status).Append(_items.Guidance).Append(_items.Caution);
                if (S.AwaitingManualRecheck) k.Append(_care.InFlight);
                if (S.HasLatchedViolation) k.Append(Violation());
                foreach (var i in _items.ActionItems) k.Append(i.Item.displayName).Append(i.Found);
                foreach (var q in S.CurrentChecks)
                {
                    var r = S.Result(q.requirement_id);
                    k.Append(q.requirement_id).Append(r?.status);
                    if (r != null && r.status != ActionRequirementSession.Yes) k.Append(r.reason);
                }
                return k.ToString();
            }
        }

        // ------------------------------------------------------------------ speech and progress

        /// <summary>Says each new screen once and announces a newly recorded violation.</summary>
        public void Tick()
        {
            string key = S == null ? null : !_care.Started ? "start:" + S.RunId : S.Completed ? "done:" + S.RunId
                : S.RunId + ":" + S.ActionIndex + ":" + S.CheckingApplicability;
            if (key != null && key != _spoken)
            {
                _spoken = key;
                _say(Line()); // the session scans the supplies itself when the start screen opens
            }

            if (OnStep && S.HasLatchedViolation)
            {
                string reason = Violation();
                if (reason != _lastViolation)
                {
                    _lastViolation = reason;
                    if (reason != null) _say("Careful. " + reason + RetryVoiceInstruction);
                }
            }
            else _lastViolation = null;

            // A result that needs correcting is spoken once too, so the patient hears what to fix.
            if (OnStep && S.RecheckingResult && !S.AwaitingBetterView)
            {
                string reason = Correction();
                if (reason != _lastCorrection)
                {
                    _lastCorrection = reason;
                    if (reason != null)
                        _say("Not quite. " + reason + (S.AwaitingCorrectionCheck ? " " + CheckAgainInstruction : ""));
                }
            }
            else _lastCorrection = null;

            // An unclear view is spoken once per new hint; the patient then selects Check again.
            if (OnStep && S.AwaitingBetterView)
            {
                string hint = ViewHint();
                if (hint != _lastViewHint) { _lastViewHint = hint; _say("I can't see that clearly. " + hint + " " + CheckAgainInstruction); }
            }
            else _lastViewHint = null;
        }

        string _lastViewHint;
        string CheckAgainInstruction => _voice?.CanListen == true
            ? "Then say “check again” or select Check again."
            : "Then select Check again.";
        string RetryVoiceInstruction => _voice?.CanListen == true && !S.HasGlobalViolation
            ? " When you are ready, say “retry action”." : "";

        string ViewHint()
        {
            var unclear = S.UnclearViewChecks.FirstOrDefault();
            var reason = unclear == null ? null : S.Result(unclear.requirement_id)?.reason;
            return string.IsNullOrWhiteSpace(reason) ? "Turn your head so the work area is in the middle of your view and hold still." : reason.Trim();
        }

        string _lastCorrection;
        string Correction()
        {
            var failed = S.AssistanceChecks.FirstOrDefault(q => !q.IsProcess);
            if (failed == null) return null;
            var reason = S.AssistanceFor(failed.requirement_id)?.reason;
            return string.IsNullOrWhiteSpace(reason) ? failed.condition : reason;
        }

        string Line()
        {
            if (!_care.Started)
                return $"Today: {S.Procedure.procedure_title}." + (_care.Inventory.Length > 0 ? " First, check that your supplies are in view." : " Press Start when you are ready.");
            if (S.Completed) return "All steps are complete. Well done!";
            var a = S.CurrentAction;
            return S.CheckingApplicability ? "Does this apply to you? " + a.applicability_condition : a.instruction;
        }

        public void Repeat() { if (S != null) _say(Line()); }

        string Violation()
        {
            var failed = S.AssistanceChecks.FirstOrDefault(q => q.IsProcess);
            if (failed == null) return null;
            var reason = S.AssistanceFor(failed.requirement_id)?.reason;
            return string.IsNullOrWhiteSpace(reason) ? failed.condition : reason;
        }

        // ------------------------------------------------------------------ actions

        public void Begin()
        {
            if (S == null || _care.Started) return;
            _items.Stop();
            _startedAt = Time.time;
            _care.Begin();
        }

        /// <summary>The A button / main action of the current screen.</summary>
        public void Primary()
        {
            if (S == null) return;
            if (!_care.Started) { Begin(); return; }
            if (S.Completed) { _newRun(); return; }
            if (S.Applicability == ActionRequirementSession.NotApplicable) { _care.Next(); return; }
            if (S.HasLatchedViolation) { _care.Retry(); return; }
            if (S.AwaitingManualRecheck) { _care.VerifyNow(); return; }
            if (ManualDone) { _care.ConfirmActionCompletion(); return; }
            if (S.CanAdvance) { _care.Next(); return; }
            if (S.CanRequestResultCheck) { _care.CheckResult(); return; }
            if (S.ResultCheckRequested) return;
            _care.VerifyNow();
        }

        public void Find()
        {
            if (S == null) return;
            if (!_care.Started) _care.FindItems();
            else if (OnStep) _items.FindItems();
        }

        void ConfirmApplies(bool applies)
        {
            if (!OnStep || !S.CheckingApplicability || _care.Paused) return;
            _care.ConfirmApplicability(applies);
            if (!applies && S.Applicability == ActionRequirementSession.NotApplicable) _care.Next();
        }

        /// <summary>Handles the secondary controller button and legacy manual overrides.</summary>
        public void SkipCheck()
        {
            if (!OnStep || _care.Paused) return;
            if (S.CheckingApplicability) { ConfirmApplies(false); return; }
            if (S.Applicability == ActionRequirementSession.NotApplicable) { _care.Retry(); return; }
            if (S.TracksAttemptInRoi && S.CanResumeAttempt && !S.CanAdvance) { _care.ResumeAttempt(); return; }
            if (!CanSkipCheck) return;
            // Rules that were seen broken are not skipped (they latch); unconfirmed ones are confirmed with the rest.
            var open = S.CurrentChecks.Where(q => S.Result(q.requirement_id)?.status is not (ActionRequirementSession.Yes or ActionRequirementSession.NotApplicable))
                .Select(q => q.requirement_id).ToArray();
            foreach (var id in open)
                if (S.CurrentChecks.Any(q => q.requirement_id == id)) _care.Confirm(id); // the last one may move "before" on to "done when"
            if (ManualDone) _care.ConfirmActionCompletion();
        }

        bool CanSkipCheck => OnStep && !S.Procedure.linear_execution && S.Applicability == "applies" && !S.HasLatchedViolation &&
                             S.CurrentChecks.Any(q => S.Result(q.requirement_id) is { } r && r.status is not (ActionRequirementSession.Yes or ActionRequirementSession.NotApplicable));

        // ------------------------------------------------------------------ voice commands

        const string VoiceHelp = "Say “next”, “check”, “find the gloves” or “repeat”.";

        public void OnHeard(string text, bool feedbackOnly = false)
        {
            _heard = text;
            string t = Regex.Replace(Regex.Replace(text.ToLowerInvariant(), @"[^\w\s'-]", " "), @"\s+", " ").Trim();
            string command = Regex.Replace(t, @"^(?:(?:please|can you|could you)\s+)+|\s+please$", "");
            if (FeedbackListeningContext != null)
            {
                if (S.HasLatchedViolation && (command is "retry action" or "retry the action" or "retry" or "try again"))
                { _care.Retry(); return; }
                if (S.AwaitingManualRecheck && (command is "check again" or "check again now" or "recheck"))
                { _care.VerifyNow(); return; }
                if (feedbackOnly && (command is "repeat" or "say that again" or "what went wrong" or "what can't you see"))
                    _repeat();
            }
            if (feedbackOnly) return;

            var find = Regex.Match(t, @"^(?:(?:please|can you|could you|help me)\s+)*(?:find|where is|where's|where are|look for|show me|locate)\s+(?:(?:the|my|a|an|some)\s+)?(.*)$");
            if (Has(t, "repeat", "say again", "say that again", "one more time")) _repeat();
            else if (find.Success)
            {
                string what = find.Groups[1].Value.Trim();
                if (what is "" or "items" or "supplies" or "everything" or "things" or "it") what = null;
                if (OnStep) _items.FindItems(what);
                else if (S != null && !_care.Started) _care.FindItems();
            }
            else if (OnStep && S.CheckingApplicability && Has(t, "no", "it doesn't", "it does not")) ConfirmApplies(false);
            else if (OnStep && S.CheckingApplicability && Has(t, "yes", "it does")) ConfirmApplies(true);
            else if (OnStep && S.Applicability == ActionRequirementSession.NotApplicable && Has(t, "skip")) _care.Next();
            else if (Has(t, "skip")) SkipCheck();
            else if (Has(t, "home", "main menu")) _home();
            else if (OnStep && ManualDone && Has(t, "done", "finished", "confirm manual checks")) _care.ConfirmActionCompletion();
            else if (OnStep && S.CanRequestResultCheck && Has(t, "check result", "i finished")) _care.CheckResult();
            else if (OnStep && S.TracksAttemptInRoi && S.CanResumeAttempt && !S.CanAdvance && Has(t, "still working")) _care.ResumeAttempt();
            else if (OnStep && Has(t, "check", "check now")) _care.VerifyNow();
            else if (Has(t, "next", "continue", "check", "done", "finished", "start", "ready", "go ahead"))
            {
                if (OnStep && ManualDone) _say("Please confirm the manual checks shown on the screen.");
                else Primary();
            }
            else _say("Sorry, I didn't catch a command. " + VoiceHelp);
        }

        static bool Has(string text, params string[] words) => words.Any(w => Regex.IsMatch(text, @"\b" + Regex.Escape(w) + @"\b"));

        // ------------------------------------------------------------------ screens

        public void Build(RectTransform hud)
        {
            _hud = hud;
            if (S == null) BuildUnavailable();
            else if (!_care.Started) BuildStart();
            else if (S.Completed) BuildComplete();
            else BuildStep();
            LayoutRebuilder.ForceRebuildLayoutImmediate(hud);
        }

        Image CenterPanel()
        {
            var p = Ui.Card(_hud, "Panel", 560, Theme.Panel, new RectOffset(36, 36, 34, 34), 18, 32);
            Ui.Place(p.rectTransform, new Vector2(0.5f, 0.5f), Vector2.zero, 560);
            return p;
        }

        static void Title(Transform parent, string text) => Ui.Text(parent, text, 34, Theme.Text, bold: true);
        static void Sub(Transform parent, string text) => Ui.Text(parent, text, 18, Theme.Muted);

        void BuildUnavailable()
        {
            var p = CenterPanel();
            Ui.PillRow(p.transform, "Today's care", Theme.PrimaryDark, Theme.PrimaryBg);
            Title(p.transform, _care.CloudLoading ? "Getting your care plan…" : "Care plan unavailable");
            if (!_care.CloudLoading) Ui.Note(p.transform, _care.CloudError ?? _care.LoadError ?? "No care plan is loaded.", Theme.Red, Theme.RedBg);
            var row = Ui.Row(p.transform, "Actions", 12);
            if (_care.showEntry) Ui.Button(row.transform, "Back", false, () => _home(), null, stretch: true);
            if (_care.loadFromCloud && !_care.CloudLoading) Ui.Button(row.transform, "Try again", true, _care.ReloadFromCloud, null, stretch: true);
        }

        /// <summary>Whether the start-screen scan located this supply; null before a scan has finished.</summary>
        bool? Located(string name) => _care.LocatedSupplies?.Contains(name, StringComparer.OrdinalIgnoreCase);
        static string Capital(string s) => string.IsNullOrEmpty(s) ? s : char.ToUpperInvariant(s[0]) + s.Substring(1);

        void BuildStart()
        {
            var p = CenterPanel();
            Ui.PillRow(p.transform, "Today's care", Theme.PrimaryDark, Theme.PrimaryBg);
            Title(p.transform, S.Procedure.procedure_title);
            string from = _care.Patient != null && !string.IsNullOrWhiteSpace(_care.Patient.NurseName) ? " · from " + _care.Patient.NurseName : "";
            Sub(p.transform, $"{S.Procedure.steps.Length} steps{from}" + (_care.CloudLoading ? " · getting the latest plan…" : ""));

            if (_care.Inventory.Length > 0)
            {
                var box = Ui.Image(p.transform, "Supplies", Theme.Surface, Sprites.Rounded(22));
                Ui.VStack(box.gameObject, new RectOffset(20, 20, 16, 16), 10);
                Ui.Text(box.transform, "SUPPLIES ON THE TABLE", 13, Theme.Primary, bold: true).characterSpacing = 8;
                foreach (var name in _care.Inventory)
                {
                    var r = Ui.Row(box.transform, name, 10);
                    Ui.Text(r.transform, Capital(name), 17, Theme.Text, bold: true);
                    FoundPill(r.transform, Located(name), _care.Scanning);
                }
            }
            if (!string.IsNullOrEmpty(_care.SupplyGuidanceStatus)) Sub(p.transform, _care.SupplyGuidanceStatus);
            VoiceRow(p.transform);
            var row = Ui.Row(p.transform, "Actions", 12);
            if (_care.showEntry) ActionEntryFlow.Secondary(row.transform, "Back", () => _home());
            if (_care.Inventory.Length > 0) Ui.Button(row.transform, _care.Scanning ? "Looking…" : "Look again", false, Find, "X", stretch: true);
            Ui.Button(row.transform, "Start", true, Begin, "A", stretch: true);
        }

        void BuildStep()
        {
            var action = S.CurrentAction;
            var step = S.CurrentStep;
            int si = S.StepIndex, count = S.Procedure.steps.Length;

            var panel = Ui.Card(_hud, "Step panel", 460, Theme.Panel, new RectOffset(26, 26, 24, 24), 12, 28);
            Ui.Place(panel.rectTransform, new Vector2(0, 1), new Vector2(40, -40), 460);
            var head = Ui.Row(panel.transform, "Head", 10);
            Ui.Text(head.transform, $"STEP {si + 1} OF {count}", 13, Theme.Primary, bold: true, wrap: false).characterSpacing = 8;
            if (_care.Paused) Ui.Pill(head.transform, "Paused", Theme.Amber, Theme.AmberBg, 13);
            Ui.Text(panel.transform, step.step_name, 28, Theme.Text, bold: true);
            var progress = Ui.Row(panel.transform, "Progress", 6);
            for (int i = 0; i < count; i++)
            {
                var seg = Ui.Image(progress.transform, "Seg", i <= si ? Theme.Primary : Theme.Border, Sprites.Rounded(4));
                Ui.Fixed(seg.gameObject, -1, 7);
                Ui.Flexible(seg.gameObject);
            }

            int current = Array.IndexOf(step.actions, action);
            for (int i = 0; i < step.actions.Length; i++)
            {
                var row = Ui.Row(panel.transform, "Action", 12);
                StateIcon(row.transform, i < current ? 0 : i == current ? 1 : 2);
                Ui.Text(row.transform, step.actions[i].instruction, 19, i == current ? Theme.Text : Theme.Muted, bold: i == current);
            }

            if (_items.ActionItems.Count > 0)
            {
                var items = Ui.Row(panel.transform, "Items", 8);
                foreach (var item in _items.ActionItems)
                {
                    var (fg, bg) = item.Found == true ? (Theme.PrimaryDark, Theme.PrimaryBg)
                                 : item.Found == false ? (Theme.Amber, Theme.AmberBg) : (Theme.Muted, Theme.Surface);
                    Ui.Pill(items.transform, item.Found == false ? item.Item.displayName + " · not seen" : item.Item.displayName, fg, bg, 13);
                }
            }
            if (!string.IsNullOrWhiteSpace(_items.Guidance)) Ui.Note(panel.transform, _items.Guidance, Theme.PrimaryDark, Theme.PrimaryBg);
            if (!string.IsNullOrWhiteSpace(_items.Caution)) Ui.Note(panel.transform, "Caution: " + _items.Caution, Theme.Red, Theme.RedBg);

            Ui.Divider(panel.transform);
            bool notApplicable = S.Applicability == ActionRequirementSession.NotApplicable;
            if (S.CheckingApplicability)
            {
                Ui.Text(panel.transform, "DOES THIS APPLY TO YOU?", 13, Theme.Primary, bold: true).characterSpacing = 8;
                Ui.Text(panel.transform, action.applicability_condition, 19, Theme.Text).richText = false;
                var options = Ui.Row(panel.transform, "Applicability", 8);
                Ui.Button(options.transform, "Yes, it applies", false, () => ConfirmApplies(true));
                Ui.Button(options.transform, "No, skip", false, () => ConfirmApplies(false), "B");
            }
            if (notApplicable)
                Ui.Note(panel.transform, "This doesn’t seem to apply to you right now: " + action.applicability_condition, Theme.PrimaryDark, Theme.PrimaryBg);
            else BuildChecks(panel.transform);

            if (S.HasLatchedViolation)
                Ui.Note(panel.transform, "Careful: " + (Violation() ?? "something went wrong.") + " Please do this again." + RetryVoiceInstruction,
                    Theme.Red, Theme.RedBg);
            else if (S.ResultCheckRequested)
                Ui.Note(panel.transform, "Checking the last hand views before verifying the result.", Theme.PrimaryDark, Theme.PrimaryBg);
            else if (S.CanRequestResultCheck)
                Ui.Text(panel.transform, S.Phase == ActionCheckPhase.Ready
                    ? $"Waiting to see you start. Select {_care.EndActionLabel} if you have already finished."
                    : $"Watching your work. Select {_care.EndActionLabel} if you have already finished.", 15, Theme.Muted);
            else if (S.AwaitingBetterView)
                Ui.Note(panel.transform, "I can't see this clearly. " + ViewHint() + "\n" + CheckAgainInstruction, Theme.Amber, Theme.AmberBg);
            else if (S.AwaitingCorrectionCheck)
                Ui.Note(panel.transform, "Correct the result using the checklist above.\n" + CheckAgainInstruction, Theme.Amber, Theme.AmberBg);
            else if (ManualDone)
            {
                var manual = S.ManualConfirmationItems;
                string text = manual.Length == 0 ? "Confirm when you have completed this action."
                    : "Confirm these yourself:\n" + string.Join("\n", manual.Select(item => "• " + item));
                Ui.Text(panel.transform, text, 16, Theme.Text).richText = false;
            }
            else if (!notApplicable && !S.CanAdvance && _care.autoVerify)
                Ui.Text(panel.transform, "Checking automatically. Keep the work area in view.", 15, Theme.Muted);
            if (!string.IsNullOrEmpty(_items.Status)) Ui.Text(panel.transform, _items.Status, 16, Theme.Muted);
            VoiceRow(panel.transform);

            if (!_hasGhost) BuildVoiceBar(Line()); // otherwise the guide says it
            string find = _items.Detecting ? "Finding…" : "Find items";
            if (notApplicable)
                BuildControls(("Check again", false, _care.Retry, "B"), ("Skip", true, _care.Next, "A"));
            else if (S.HasLatchedViolation)
                BuildControls((find, false, Find, "X"), ("Try again", true, _care.Retry, "A"));
            else if (S.AwaitingManualRecheck)
            {
                var recheck = (_care.InFlight ? "Checking…" : "Check again", true, (UnityAction)_care.VerifyNow, "A");
                if (S.CanResumeAttempt)
                    BuildControls(("Still working", false, _care.ResumeAttempt, "B"), recheck);
                else BuildControls((find, false, Find, "X"), recheck);
            }
            else if (ManualDone)
            {
                if (S.TracksAttemptInRoi && S.CanResumeAttempt && S.HasStaticChecks)
                    BuildControls(("Still working", false, _care.ResumeAttempt, "B"), ("Check now", false, _care.VerifyNow, null),
                        (ManualLabel, true, _care.ConfirmActionCompletion, "A"));
                else if (S.TracksAttemptInRoi && S.CanResumeAttempt)
                    BuildControls(("Still working", false, _care.ResumeAttempt, "B"), (find, false, Find, "X"), (ManualLabel, true, _care.ConfirmActionCompletion, "A"));
                else if (S.HasStaticChecks)
                    BuildControls((find, false, Find, "X"), ("Check now", false, _care.VerifyNow, null), (ManualLabel, true, _care.ConfirmActionCompletion, "A"));
                else BuildControls((find, false, Find, "X"), (ManualLabel, true, _care.ConfirmActionCompletion, "A"));
            }
            else if (S.CanAdvance)
                BuildControls(("Next", true, _care.Next, "A"));
            else if (S.ResultCheckRequested)
                BuildControls((find, false, Find, "X"));
            else if (S.CanRequestResultCheck)
                BuildControls((find, false, Find, "X"), (_care.EndActionLabel, true, _care.CheckResult, "A"));
            else if (S.TracksAttemptInRoi && S.CanResumeAttempt)
                BuildControls(("Still working", false, _care.ResumeAttempt, "B"), ("Check now", true, _care.VerifyNow, "A"));
            else if (CanSkipCheck)
                BuildControls(("Skip", false, SkipCheck, "B"), (find, false, Find, "X"), ("Check now", true, _care.VerifyNow, "A"));
            else
                BuildControls((find, false, Find, "X"), ("Check now", true, _care.VerifyNow, "A"));
        }

        /// <summary>"Before you start" / "Done when": what the camera checks, in the plan's words. Rules show only when broken.</summary>
        void BuildChecks(Transform panel)
        {
            var checks = (S.TracksAttemptInRoi ? S.DisplayChecks : S.CurrentChecks).Where(q => !q.IsProcess).ToArray();
            if (checks.Length > 0)
                Ui.Text(panel, S.Phase == ActionCheckPhase.Preconditions ? "BEFORE YOU START" : "DONE WHEN", 13, Theme.Primary, bold: true).characterSpacing = 8;
            foreach (var q in checks)
            {
                var result = S.Result(q.requirement_id);
                var row = Ui.Row(panel, "Check", 10);
                if (result != null && result.status != ActionRequirementSession.Unknown || S.IsHumanConfirmed(q.requirement_id))
                {
                    bool pass = result?.status is ActionRequirementSession.Yes or ActionRequirementSession.NotApplicable;
                    bool fail = result?.status == ActionRequirementSession.No;
                    Ui.Pill(row.transform, pass ? "Pass" : fail ? "Not yet" : "Not sure", pass ? Theme.PrimaryDark : fail ? Theme.Red : Theme.Amber,
                        pass ? Theme.PrimaryBg : fail ? Theme.RedBg : Theme.AmberBg, 13);
                }
                else StateIcon(row.transform, 2);
                Ui.Text(row.transform, q.condition, 17, Theme.Text);
            }
            // One hint at a time: the first thing the camera did not see.
            var first = checks.Select(q => S.Result(q.requirement_id)).FirstOrDefault(r => r != null &&
                r.status is ActionRequirementSession.No or ActionRequirementSession.Unknown && !string.IsNullOrWhiteSpace(r.reason));
            if (first != null) Ui.Text(panel, first.reason, 15, Theme.Muted);
        }

        void BuildComplete()
        {
            var p = CenterPanel();
            DoneIcon(p.transform);
            Title(p.transform, $"All {S.Procedure.steps.Length} steps done");
            Sub(p.transform, "This session was saved for your nurse's review.");
            int minutes = Mathf.Max(1, Mathf.RoundToInt((Time.time - _startedAt) / 60f));
            Ui.Details(p.transform, new (string, string, Color?)[] { ("Time today", $"{minutes} min", null) });
            if (!string.IsNullOrWhiteSpace(S.Procedure.completion_note))
                Ui.Note(p.transform, S.Procedure.completion_note, Theme.Red, Theme.RedBg)
                    .GetComponentInChildren<TextMeshProUGUI>().richText = false;
            Ui.Button(p.transform, "Done", true, () => _newRun(), "A");
        }

        void VoiceRow(Transform parent)
        {
            if (_voice == null || !_voice.CanListen) return;
            var row = Ui.Row(parent, "Voice", 12);
            Ui.Button(row.transform, _voice.Listening ? "Listening…" : "Talk", false, _voice.ToggleListening, "V");
            string line = _voice.Listening ? (string.IsNullOrEmpty(_voice.Partial) ? "I'm listening… " + VoiceHelp : $"“{_voice.Partial}”")
                        : !string.IsNullOrEmpty(_heard) ? $"Heard: “{_heard}”" : VoiceHelp;
            Ui.Text(row.transform, line, 15, _voice.Listening ? Theme.PrimaryDark : Theme.Muted);
        }

        static void FoundPill(Transform parent, bool? found, bool busy)
        {
            if (found == true) Ui.Pill(parent, "Found", Theme.PrimaryDark, Theme.PrimaryBg, 13);
            else if (found == false) Ui.Pill(parent, "Not found yet", Theme.Amber, Theme.AmberBg, 13);
            else Ui.Pill(parent, busy ? "Looking…" : "Not checked", Theme.Muted, Theme.Surface, 13);
        }

        static void StateIcon(Transform parent, int state) // 0 done, 1 current, 2 to do
        {
            var icon = Ui.Image(parent, "State", state == 2 ? Theme.Placeholder : Theme.Primary, state == 0 ? Sprites.Circle() : Sprites.Ring(0.14f));
            Ui.Fixed(icon.gameObject, 26, 26);
            if (state == 0)
            {
                var c = Ui.Image(icon.transform, "Check", Theme.White, Sprites.Check());
                Ui.Stretch(c.rectTransform);
            }
            else if (state == 1)
            {
                var dot = Ui.Image(icon.transform, "Dot", Theme.Primary, Sprites.Circle());
                Ui.Stretch(dot.rectTransform);
                dot.rectTransform.offsetMin = new Vector2(8, 8);
                dot.rectTransform.offsetMax = new Vector2(-8, -8);
            }
        }

        static void DoneIcon(Transform parent)
        {
            var row = Ui.Row(parent, "Icon row", 0);
            var c = Ui.Image(row.transform, "Done icon", Theme.PrimaryBg, Sprites.Circle());
            Ui.Fixed(c.gameObject, 60, 60);
            var check = Ui.Image(c.transform, "Check", Theme.Primary, Sprites.Check());
            Ui.Stretch(check.rectTransform);
            check.rectTransform.offsetMin = new Vector2(12, 12);
            check.rectTransform.offsetMax = new Vector2(-12, -12);
        }

        void BuildVoiceBar(string text)
        {
            var bar = Ui.Image(_hud, "Voice instruction", Theme.White, Sprites.Rounded(36));
            bar.gameObject.AddComponent<VerticalGradient>();
            var h = bar.gameObject.AddComponent<HorizontalLayoutGroup>();
            h.padding = new RectOffset(28, 28, 20, 20);
            h.spacing = 18;
            h.childAlignment = TextAnchor.MiddleLeft;
            h.childControlWidth = h.childControlHeight = true;
            h.childForceExpandWidth = h.childForceExpandHeight = false;
            bar.gameObject.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            Ui.Place(bar.rectTransform, new Vector2(0.5f, 0), new Vector2(-200, 48), 640);
            var wave = Ui.Row(bar.transform, "Speaker", 4, TextAnchor.MiddleCenter);
            foreach (var hgt in new[] { 12, 24, 16, 28, 14 })
                Ui.Fixed(Ui.Image(wave.transform, "Bar", Theme.White, Sprites.Rounded(4)).gameObject, 5, hgt);
            Ui.Text(bar.transform, $"“{text}”", 22, Theme.White, bold: true);
        }

        void BuildControls(params (string label, bool primary, UnityAction action, string hint)[] buttons)
        {
            var row = Ui.Row(_hud, "Controls", 12, TextAnchor.MiddleRight);
            var fit = row.gameObject.AddComponent<ContentSizeFitter>();
            fit.horizontalFit = fit.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            Ui.Place((RectTransform)row.transform, new Vector2(1, 0), new Vector2(-40, 56));
            foreach (var b in buttons) Ui.Button(row.transform, b.label, b.primary, b.action, b.hint);
        }
    }
}
