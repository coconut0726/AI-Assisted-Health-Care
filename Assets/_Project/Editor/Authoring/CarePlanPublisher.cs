using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HomeCare.Procedures.Actions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace HomeCare.Authoring
{
    public sealed class PublishedCarePlan
    {
        public int Version;
        public string Title;
        public string UpdatedAt;
        public string UpdatedBy;
    }

    public sealed class CarePlanConflictException : InvalidOperationException
    {
        public CarePlanConflictException(int? latest) : base("The server plan changed" +
            (latest.HasValue ? " to v" + latest : "") + ". Check the server version and review the target again before publishing.") { }
    }

    /// <summary>Editor publication uses a live version and never falls back to the headset's offline cache.</summary>
    public sealed class CarePlanPublisher
    {
        readonly HttpClient _http;
        public CarePlanPublisher(HttpClient http) { _http = http ?? throw new ArgumentNullException(nameof(http)); }

        public static Uri Endpoint(string baseUrl, string patientId)
        {
            if (!Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var uri) ||
                (uri.Scheme != "http" && uri.Scheme != "https") || !string.IsNullOrEmpty(uri.UserInfo) ||
                !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
                throw new ArgumentException("Enter an http(s) care-plan server URL without credentials, query or fragment.");
            if (patientId == null || !Regex.IsMatch(patientId, @"\A[A-Za-z0-9_-]{1,64}\z"))
                throw new ArgumentException("Patient ID must contain 1–64 letters, digits, underscores or hyphens.");
            return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/api/patients/" + patientId + "/plan");
        }

        public async Task<PublishedCarePlan> CheckAsync(string baseUrl, string patientId, string token, CancellationToken cancellation)
        {
            using var request = Request(HttpMethod.Get, baseUrl, patientId, token);
            return Record(await SendAsync(request, cancellation), patientId);
        }

        public async Task<PublishedCarePlan> PublishAsync(string baseUrl, string patientId, string token,
            int baseVersion, string json, CancellationToken cancellation)
        {
            if (baseVersion < 1) throw new ArgumentException("Check the current server version first.");
            ActionProcedureJson.Parse(json); // The same validation used by V3. Keep the original object, including mobile-only fields.
            var body = new JObject { ["base_version"] = baseVersion, ["updated_by"] = "ai", ["plan"] = ActionProcedureJson.Object(json) };
            using var request = Request(HttpMethod.Put, baseUrl, patientId, token);
            request.Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json");
            var record = Record(await SendAsync(request, cancellation), patientId);
            if (record.Version != baseVersion + 1) throw new InvalidOperationException("Unexpected published version. Reload the server plan before trying again.");
            return record;
        }

        static HttpRequestMessage Request(HttpMethod method, string url, string patientId, string token)
        {
            var request = new HttpRequestMessage(method, Endpoint(url, patientId));
            if (!string.IsNullOrWhiteSpace(token)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
            return request;
        }

        async Task<JObject> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            using var response = await _http.SendAsync(request, cancellation);
            string raw = await response.Content.ReadAsStringAsync();
            cancellation.ThrowIfCancellationRequested();
            JObject body = null;
            try { body = JObject.Parse(raw); } catch (JsonException) { }
            if (response.StatusCode == HttpStatusCode.Conflict)
                throw new CarePlanConflictException((int?)body?["latest_version"]);
            if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
                throw new InvalidOperationException("Access refused. Set the care-plan token via AHC → Cloud Plan → Set Access Token.");
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new InvalidOperationException("Patient not found. Use an existing server patient (the demo uses james).");
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException("Care-plan server HTTP " + (int)response.StatusCode + ": " +
                    ((string)body?["error"] ?? response.ReasonPhrase));
            return body ?? throw new InvalidOperationException("The server did not return a JSON plan record.");
        }

        static PublishedCarePlan Record(JObject record, string patientId)
        {
            if ((string)record["patient_id"] != patientId || (int?)record["version"] is not int version || version < 1 ||
                record["plan"] is not JObject plan)
                throw new InvalidOperationException("The server returned an invalid patient/version record. Reload before publishing.");
            ActionProcedureJson.Parse(plan.ToString(Formatting.None));
            return new PublishedCarePlan { Version = version, Title = (string)plan["procedure_title"],
                UpdatedAt = (string)record["updated_at"], UpdatedBy = (string)record["updated_by"] };
        }
    }
}
