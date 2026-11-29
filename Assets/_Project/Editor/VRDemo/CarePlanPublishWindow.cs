using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using HomeCare.Authoring;
using HomeCare.Procedures.Actions;
using UnityEditor;
using UnityEngine;

namespace AHC.VR.EditorTools
{
    public sealed class CarePlanPublishWindow : EditorWindow
    {
        [SerializeField] TextAsset _file;
        [SerializeField] string _url = "https://care-plan-751280443418.us-east1.run.app", _patientId = "james";
        PublishedCarePlan _server;
        string _message = "", _error = "";
        bool _busy;
        CancellationTokenSource _lifetime;
        HttpClient _http;

        [MenuItem("AHC/Cloud Plan/Publish JSON…")]
        public static void Open() => Open(null);

        public static void Open(string assetPath)
        {
            var window = GetWindow<CarePlanPublishWindow>("Publish care plan");
            window.minSize = new Vector2(540, 430);
            if (!window._busy)
            {
                var session = UnityEngine.Object.FindFirstObjectByType<ActionGuidanceSession>(FindObjectsInactive.Include);
                if (session != null) { window._url = session.cloudUrl; window._patientId = session.patientId; }
                if (!string.IsNullOrEmpty(assetPath)) window._file = AssetDatabase.LoadAssetAtPath<TextAsset>(assetPath);
                else if (window._file == null && session != null) window._file = session.procedureJson;
                window._server = null;
            }
            window.Show();
        }

        void OnEnable()
        {
            _lifetime = new CancellationTokenSource();
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        }
        void OnDisable() { _lifetime?.Cancel(); _http?.Dispose(); _lifetime?.Dispose(); }

        void OnGUI()
        {
            EditorGUILayout.LabelField("Publish saved Action requirements", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox("Publishes the whole saved JSON as a new version of this patient's server plan. " +
                "The nurse sees Before / Done when / Watch out after reloading the plan. Review flags are preserved.", MessageType.Info);
            using (new EditorGUI.DisabledScope(_busy))
            {
                EditorGUI.BeginChangeCheck();
                _url = EditorGUILayout.TextField("Care-plan server URL", _url);
                _patientId = EditorGUILayout.TextField("Patient ID", _patientId);
                if (EditorGUI.EndChangeCheck()) { _server = null; _message = ""; _error = ""; }
                _file = (TextAsset)EditorGUILayout.ObjectField("Saved procedure JSON", _file, typeof(TextAsset), false);
                if (GUILayout.Button("Set Access Token…")) CloudPlanTokenWindow.Open();
                bool valid = Preview();
                if (GUILayout.Button("1. Check server version")) Transfer(false);
                if (_server != null)
                    EditorGUILayout.HelpBox($"Target: {_patientId} · v{_server.Version} · {_server.Title}\n" +
                        $"Last saved: {_server.UpdatedAt} ({_server.UpdatedBy})\nPublishing replaces this plan with the selected file.", MessageType.Info);
                using (new EditorGUI.DisabledScope(!valid || _server == null))
                    if (GUILayout.Button("2. Publish saved JSON", GUILayout.Height(32))) Transfer(true);
            }
            if (_busy) EditorGUILayout.LabelField("Contacting care-plan server…");
            if (!string.IsNullOrEmpty(_message)) EditorGUILayout.HelpBox(_message, MessageType.Info);
            if (!string.IsNullOrEmpty(_error)) EditorGUILayout.HelpBox(_error, MessageType.Error);
        }

        bool Preview()
        {
            if (_file == null) { EditorGUILayout.HelpBox("Select a saved action_requirements_v1 JSON file.", MessageType.Info); return false; }
            try
            {
                var plan = ActionProcedureJson.Parse(ReadSavedFile());
                var actions = plan.steps.SelectMany(s => s.actions).ToArray();
                int reviews = actions.SelectMany(a => a.preconditions.Concat(a.postconditions)).Count(q => q.requires_expert_review) +
                    actions.SelectMany(a => a.error_criteria).Concat(plan.procedure_error_criteria).Count(e => e.requires_expert_review);
                EditorGUILayout.LabelField(plan.procedure_title, EditorStyles.boldLabel);
                EditorGUILayout.LabelField($"{plan.steps.Length} steps / {actions.Length} actions · " +
                    $"Before: {actions.Sum(a => a.preconditions.Length)} · Done when: {actions.Sum(a => a.postconditions.Length)} · " +
                    $"Watch out: {actions.Sum(a => a.error_criteria.Length)} · Shared rules: {plan.procedure_error_criteria.Length}", EditorStyles.wordWrappedLabel);
                if (reviews > 0) EditorGUILayout.HelpBox($"{reviews} checks still need expert review. Publishing keeps these flags.", MessageType.Warning);
                return true;
            }
            catch (Exception e) { EditorGUILayout.HelpBox("Cannot publish: " + e.Message, MessageType.Error); return false; }
        }

        string ReadSavedFile() => File.ReadAllText(AssetDatabase.GetAssetPath(_file));

        async void Transfer(bool publish)
        {
            _busy = true; _error = ""; _message = "";
            var cancellation = _lifetime.Token;
            try
            {
                var client = new CarePlanPublisher(_http);
                string token = CarePlanCloud.LoadToken();
                var record = publish
                    ? await client.PublishAsync(_url.Trim(), _patientId.Trim(), token, _server.Version, ReadSavedFile(), cancellation)
                    : await client.CheckAsync(_url.Trim(), _patientId.Trim(), token, cancellation);
                if (cancellation.IsCancellationRequested) return;
                _server = record;
                if (publish)
                {
                    _message = $"Published to {_patientId}, v{record.Version}. Reload this patient's plan on the nurse phone. " +
                        "In V3, use the same server/patient and select Cloud plan before Begin to load it.";
                    if (record.UpdatedBy != "ai") _message += " This server labels PC uploads as nurse edits; update CarePlanServer for accurate source labels.";
                    _server = null; // A second publication requires another explicit live version check.
                }
            }
            catch (OperationCanceledException) { if (!cancellation.IsCancellationRequested) _error = "Request timed out. Check the server version before trying again; the upload may have reached it."; _server = null; }
            catch (Exception e) { if (!cancellation.IsCancellationRequested) _error = e.Message; _server = null; }
            finally { if (!cancellation.IsCancellationRequested) { _busy = false; Repaint(); } }
        }
    }
}
