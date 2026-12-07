using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace HomeCare.Procedures.Actions
{
    /// <summary>A care plan fetched from the care-plan server (CarePlanServer/), or the copy cached on the device.</summary>
    public sealed class CloudPlan
    {
        public string PatientId;
        public int Version;
        public string UpdatedAt;
        public string UpdatedBy;
        /// <summary>The action_requirements_v1 JSON, exactly as the server stores it.</summary>
        public string ProcedureJson;
        public bool FromCache;

        public string Label => $"Cloud plan v{Version}" + (UpdatedBy == "nurse" ? " · edited by nurse" : "") + (FromCache ? " · offline copy" : "");
    }

    /// <summary>The care-plan server answered with an error.</summary>
    public sealed class CarePlanServerException : InvalidOperationException
    {
        public readonly long Code;
        public CarePlanServerException(long code, string message) : base(message) { Code = code; }
        /// <summary>This headset may not read this patient (unpaired, wrong token): never use a saved copy instead.</summary>
        public bool Refused => Code == 401 || Code == 403 || Code == 404;
    }

    /// <summary>
    /// Reads the latest care plan the nurse saved on the phone (GET /api/patients/:id/plan, see docs/SCHEMA_mobile.md).
    /// The last good plan is cached under persistentDataPath so a session can still start offline.
    /// </summary>
    public static class CarePlanCloud
    {
        /// <summary>Resources path of the demo token file. It only opens the demo patient; a paired headset has its own token
        /// (HeadsetPairing). The file is git-ignored; set it with AHC → Cloud Plan → Set Access Token.</summary>
        public const string TokenResource = "CarePlanCloudToken";

        public static string LoadToken()
        {
            var asset = Resources.Load<TextAsset>(TokenResource);
            return asset == null ? "" : asset.text.Trim();
        }

        static string CachePath(string patientId) =>
            Path.Combine(Application.persistentDataPath, "CarePlanCache", patientId + ".json");

        /// <summary>Fetches the latest plan, checks it the way the headset will run it, and caches it.
        /// When the server cannot be reached, returns the cached plan (FromCache) if there is one; otherwise throws.</summary>
        public static async Task<CloudPlan> FetchAsync(string baseUrl, string patientId, string token, CancellationToken cancellation)
        {
            try
            {
                string raw = await SendAsync("GET", baseUrl, "/api/patients/" + Uri.EscapeDataString(patientId) + "/plan", token, null, cancellation);
                var plan = Parse(raw, false);
                if (plan.PatientId != patientId) throw new InvalidOperationException("The server sent another patient's plan.");
                ActionProcedureJson.Parse(plan.ProcedureJson); // reject a plan the session could not run, keep the cache
                Directory.CreateDirectory(Path.GetDirectoryName(CachePath(patientId)));
                File.WriteAllText(CachePath(patientId), raw);
                return plan;
            }
            catch (OperationCanceledException) { throw; }
            catch (CarePlanServerException e) when (e.Refused) { throw; }
            catch (Exception e)
            {
                var cached = LoadCached(patientId);
                if (cached != null) { Debug.LogWarning("Care-plan server unavailable, using the offline copy: " + e.Message); return cached; }
                throw;
            }
        }

        public static CloudPlan LoadCached(string patientId)
        {
            try { return File.Exists(CachePath(patientId)) ? Parse(File.ReadAllText(CachePath(patientId)), true) : null; }
            catch (Exception) { return null; }
        }

        public static void DeleteCached(string patientId)
        {
            try { File.Delete(CachePath(patientId)); }
            catch (IOException e) { Debug.LogWarning("Could not remove a saved care plan: " + e.Message); }
        }

        static CloudPlan Parse(string raw, bool fromCache)
        {
            var record = JObject.Parse(raw);
            if (record["plan"] is not JObject plan) throw new ArgumentException("The server reply has no plan.");
            return new CloudPlan
            {
                PatientId = (string)record["patient_id"],
                Version = (int?)record["version"] ?? 0,
                UpdatedAt = (string)record["updated_at"],
                UpdatedBy = (string)record["updated_by"],
                ProcedureJson = plan.ToString(Newtonsoft.Json.Formatting.None),
                FromCache = fromCache,
            };
        }

        /// <summary>One request to the care-plan server; returns the reply or throws CarePlanServerException with the server's reason.</summary>
        internal static Task<string> SendAsync(string method, string baseUrl, string path, string token, string json, CancellationToken cancellation) =>
            SendAsync(method, baseUrl, path, token, json == null ? null : System.Text.Encoding.UTF8.GetBytes(json), "application/json", 20, cancellation);

        internal static async Task<string> SendAsync(string method, string baseUrl, string path, string token, byte[] body, string contentType,
            int timeoutSeconds, CancellationToken cancellation)
        {
            if (!Uri.TryCreate((baseUrl ?? "").Trim().TrimEnd('/') + path, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
                throw new ArgumentException("Configure a valid care-plan server URL in the Inspector.");
            using var request = new UnityWebRequest(uri, method) { downloadHandler = new DownloadHandlerBuffer() };
            if (body != null)
            {
                request.uploadHandler = new UploadHandlerRaw(body);
                request.SetRequestHeader("Content-Type", contentType);
            }
            if (!string.IsNullOrEmpty(token)) request.SetRequestHeader("Authorization", "Bearer " + token);
            request.timeout = timeoutSeconds;
            var operation = request.SendWebRequest();
            while (!operation.isDone)
            {
                if (cancellation.IsCancellationRequested) { request.Abort(); cancellation.ThrowIfCancellationRequested(); }
                await Task.Yield();
            }
            if (request.result == UnityWebRequest.Result.Success) return request.downloadHandler.text;
            if (request.responseCode == 0) throw new InvalidOperationException("Cannot reach the care-plan server: " + request.error);
            string reason = null;
            try { reason = (string)JObject.Parse(request.downloadHandler.text)["error"]; } catch (Exception) { }
            throw new CarePlanServerException(request.responseCode, reason ?? $"Care-plan server HTTP {request.responseCode}: {request.error}");
        }
    }
}
