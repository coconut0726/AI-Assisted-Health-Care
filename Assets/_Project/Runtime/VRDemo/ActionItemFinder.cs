using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HomeCare.AR;
using HomeCare.Guidance;
using HomeCare.Procedures;
using HomeCare.Procedures.Actions;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace AHC.VR
{
    /// <summary>
    /// Item detection for the V3 patient view, as in the earlier caregiver flow (<see cref="RealCareSession"/>):
    /// on the start screen it looks for every supply on the table; during the care it boxes the items the current
    /// Action uses and gives a short guidance line. It uses the same camera and bridge as the Action checks, so the
    /// periodic checks wait (<see cref="ActionGuidanceSession.HoldChecks"/>) while it looks.
    /// </summary>
    [RequireComponent(typeof(ActionGuidanceSession))]
    public sealed class ActionItemFinder : MonoBehaviour
    {
        [Tooltip("Look for the supplies when the start screen opens.")]
        public bool checkSuppliesOnOpen = true;
        [Tooltip("Look for the Action's items each time an Action starts.")]
        public bool findOnNewAction = true;
        [Tooltip("Item detection uses Gemini (boxes and names are far better than the local 4B model). " +
                 "The Action checks stay local. The bridge uses the gemini_model in Tools/local-vlm.json.")]
        public string detectionProvider = "gemini";

        public event Action Changed;
        /// <summary>A line for the guide to say (where the items are, what to do with them).</summary>
        public event Action<string> Spoke;

        public readonly List<SupplyCheck> SupplyChecks = new();
        public readonly List<SupplyCheck> ActionItems = new();
        public bool CheckingSupplies { get; private set; }
        public bool Detecting => _detector != null && _detector.Busy;
        public string Status { get; private set; } = "";
        public string Guidance { get; private set; } = "";
        public string Caution { get; private set; } = "";

        ActionGuidanceSession _care;
        ObjectDetectionGuidance _detector;
        CancellationTokenSource _run;
        string _planJson, _actionKey;

        void Awake()
        {
            _care = GetComponent<ActionGuidanceSession>();
            _detector = TryGetComponent<ObjectDetectionGuidance>(out var d) ? d : gameObject.AddComponent<ObjectDetectionGuidance>();
        }

        public void Init(Transform head) => _detector.Init(_care.CameraSource, _care.lineMaterial, head);

        void OnDisable() => Stop();
        void OnApplicationPause(bool paused) { if (paused) Stop(); }

        /// <summary>Stops looking and removes the boxes from the room.</summary>
        public void Stop()
        {
            _run?.Cancel(); _run?.Dispose(); _run = null;
            CheckingSupplies = false;
            if (_care != null) _care.HoldChecks = false;
            _detector?.Clear();
        }

        /// <summary>Keeps the supply list and the current Action's items in step with the open plan.</summary>
        public void Sync()
        {
            if (_care.PlanJson != _planJson)
            {
                _planJson = _care.PlanJson;
                Stop();
                SupplyChecks.Clear();
                foreach (var item in SuppliesOf(_planJson, _care.Session?.Procedure)) SupplyChecks.Add(new SupplyCheck { Item = item });
                Status = Guidance = Caution = "";
                _actionKey = null;
                Notify();
            }
            var s = _care.Session;
            string key = s == null || !_care.Started || s.Completed ? null : s.RunId + ":" + s.CurrentAction.action_id;
            if (key == _actionKey) return;
            _actionKey = key;
            Stop();
            ActionItems.Clear();
            Guidance = Caution = Status = "";
            Notify();
            if (key == null) return;
            foreach (var name in ItemsOf(s.CurrentAction))
                ActionItems.Add(new SupplyCheck { Item = new ItemVocabulary { itemId = name, displayName = Capital(name), keywords = new[] { name } } });
            if (findOnNewAction && ActionItems.Count > 0) FindItems();
        }

        // ------------------------------------------------------------------ supplies on the start screen

        public async void CheckSupplies()
        {
            if (_care.Session == null || _care.Started || CheckingSupplies || SupplyChecks.Count == 0 || !isActiveAndEnabled) return;
            var token = Begin();
            foreach (var s in SupplyChecks) s.Found = null;
            CheckingSupplies = true;
            Status = "Looking for your supplies. Keep the table in view.";
            Notify();
            try
            {
                var procedure = Legacy(_care.Session.Procedure);
                foreach (var batch in SupplyChecks.Select((s, i) => (s, i)).GroupBy(x => x.i / DetectionProtocol.MaxObjects, x => x.s))
                {
                    var names = batch.Select(s => s.Item.displayName).ToList();
                    var outcome = await Detect(string.Join(", ", names), procedure, procedure.steps[0], names, token, boxesOnly: true);
                    if (token.IsCancellationRequested) return;
                    if (outcome == null) { Status = "Could not look for supplies. Check the camera and the PC bridge, then press Look again."; return; }
                    foreach (var s in batch) s.Found = Seen(outcome.Result, s.Item);
                    Notify();
                }
                int missing = SupplyChecks.Count(s => s.Found == false);
                Status = missing == 0 ? "All supplies found." : $"{missing} not found yet. Put them on the table, then press Look again.";
            }
            finally { if (!token.IsCancellationRequested) End(); }
        }

        // ------------------------------------------------------------------ items for the current Action

        /// <summary>Boxes the Action's items (or <paramref name="request"/>) in the room, with a short guidance line.</summary>
        public async void FindItems(string request = null)
        {
            var s = _care.Session;
            if (s == null || !_care.Started || s.Completed || Detecting || !isActiveAndEnabled) return;
            var action = s.CurrentAction;
            var names = ActionItems.Select(i => i.Item.displayName).ToList();
            if (string.IsNullOrWhiteSpace(request))
                request = names.Count > 0 ? string.Join(", ", names) : "the things needed to " + action.instruction;
            var token = Begin();
            Status = "Looking for " + request + "… Keep the work area in view.";
            Notify();
            try
            {
                var procedure = Legacy(s.Procedure);
                var step = procedure.steps.First(x => x.id == action.action_id);
                var outcome = await Detect(request, procedure, step, names, token);
                if (token.IsCancellationRequested || s != _care.Session || action != s.CurrentAction) return;
                if (outcome == null) { Status = "Could not look for items. Check the camera and the PC bridge, then press Find items."; return; }
                var r = outcome.Result;
                foreach (var item in ActionItems) item.Found = Seen(r, item.Item);
                Guidance = r.guidance_text ?? "";
                Caution = r.caution ?? "";
                Status = r.objects.Count == 0 ? "Nothing found. Look at the table and press Find items." : "";
                Notify();
                if (!string.IsNullOrWhiteSpace(Guidance)) Spoke?.Invoke(Guidance);
            }
            finally { if (!token.IsCancellationRequested) End(); }
        }

        CancellationToken Begin()
        {
            _run?.Cancel(); _run?.Dispose();
            _run = CancellationTokenSource.CreateLinkedTokenSource(destroyCancellationToken);
            CheckingSupplies = false;
            _care.HoldChecks = true; // the bridge looks at one picture at a time
            return _run.Token;
        }

        void End()
        {
            CheckingSupplies = false;
            _care.HoldChecks = false;
            Notify();
        }

        async Task<DetectionOutcome> Detect(string request, ProcedureRequirements procedure, ProcedureStep step, List<string> names,
            CancellationToken token, bool boxesOnly = false)
        {
            // A check already on its way finishes first.
            while (_care.InFlight && !token.IsCancellationRequested) await Task.Yield();
            if (token.IsCancellationRequested) return null;
            try
            {
                var outcome = await _detector.FindAsync(request, procedure, step, names, _care.bridgeEndpoint, "gemini", token, boxesOnly,
                    string.IsNullOrWhiteSpace(detectionProvider) ? null : detectionProvider);
                return outcome == null || outcome.Superseded ? null : outcome;
            }
            catch (Exception e)
            {
                if (!token.IsCancellationRequested) Debug.LogWarning("[AHC] Item detection failed: " + e.Message, this);
                return null;
            }
        }

        void Notify() { if (this != null) Changed?.Invoke(); }

        // ------------------------------------------------------------------ plan helpers

        /// <summary>The plan's "supplies" (written on the phone), else every tool and material its Actions name.</summary>
        static IEnumerable<ItemVocabulary> SuppliesOf(string json, ActionProcedure procedure)
        {
            if (!string.IsNullOrEmpty(json))
            {
                try
                {
                    if (JObject.Parse(json)["supplies"] is JArray list && list.Count > 0)
                        return list.ToObject<ItemVocabulary[]>().Where(i => i != null && !string.IsNullOrWhiteSpace(i.displayName));
                }
                catch (Exception e) { Debug.LogWarning("[AHC] Could not read the plan's supplies: " + e.Message); }
            }
            if (procedure == null) return Array.Empty<ItemVocabulary>();
            return procedure.steps.SelectMany(s => s.actions).SelectMany(ItemsOf).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(n => new ItemVocabulary { itemId = n, displayName = Capital(n), keywords = new[] { n } });
        }

        static IEnumerable<string> ItemsOf(ProcedureAction a) => (a.tools ?? Array.Empty<string>()).Concat(a.materials ?? Array.Empty<string>())
            .Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).Distinct(StringComparer.OrdinalIgnoreCase);

        static string Capital(string s) => string.IsNullOrEmpty(s) ? s : char.ToUpperInvariant(s[0]) + s.Substring(1);

        /// <summary>The detection prompt takes the older step format: one step per Action.</summary>
        static ProcedureRequirements Legacy(ActionProcedure p) => new()
        {
            procedure_title = p.procedure_title,
            instruction = p.instruction,
            steps = p.steps.SelectMany(s => s.actions.Select(a => new ProcedureStep
            {
                id = a.action_id, title = s.step_name, instruction = a.instruction, requirements = Array.Empty<Requirement>(),
            })).ToArray(),
        };

        static bool Seen(DetectionResult result, ItemVocabulary item) =>
            result.objects.Any(o => o.found && (KeywordMatcher.Matches(o.query + " " + o.label, item.keywords) ||
                                                KeywordMatcher.Matches(item.displayName, new[] { o.label })));
    }
}
