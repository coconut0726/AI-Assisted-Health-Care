using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HomeCare.Procedures;
using UnityEngine.Networking;

namespace HomeCare.AR
{
    public static class VerificationBridgeClient
    {
        public const string FlashLite = "gemini-3.5-flash-lite";

        // Resolve the running bridge, not a possibly stale Editor configuration file.
        public static async Task<(string provider, string model, bool bounded)> VerificationRouteAsync(
            string endpoint, CancellationToken cancellation)
        {
            using var request = UnityWebRequest.Get(new Uri(new Uri(endpoint), "/health"));
            request.timeout = 3;
            var operation = request.SendWebRequest();
            while (!operation.isDone)
            {
                if (cancellation.IsCancellationRequested) { request.Abort(); cancellation.ThrowIfCancellationRequested(); }
                await Task.Yield();
            }
            cancellation.ThrowIfCancellationRequested();
            if (request.result != UnityWebRequest.Result.Success)
                throw new InvalidOperationException("Cannot reach the verification bridge. Use AHC > VLM Backend > Apply & Start.");
            var route = Newtonsoft.Json.Linq.JObject.Parse(request.downloadHandler.text);
            string provider = (string)route["provider"], model = (string)route["model"];
            if (string.IsNullOrEmpty(provider) || string.IsNullOrEmpty(model))
                throw new InvalidOperationException("Missing verification route. Restart the VLM bridge.");
            bool bounded = provider == "gemini" && model == FlashLite;
            if (bounded && ((int?)route["lane_limits"]?["static"] != 3 || (int?)route["lane_limits"]?["temporal"] != 2))
                throw new InvalidOperationException("Restart the bridge in AHC > VLM Backend for Flash-Lite concurrency.");
            return (provider, model, bounded);
        }

        public static async Task<VerificationResponse> VerifyAsync(string endpoint, string requestJson, CancellationToken cancellation)
        {
            string raw = await PostAsync(endpoint, requestJson, cancellation);
            var result = GeminiVerificationProtocol.ParseInteraction(raw);
            var envelope = Newtonsoft.Json.Linq.JObject.Parse(raw);
            result.provider = (string)envelope["provider"] ?? "Gemini";
            result.model = (string)envelope["model"];
            return result;
        }

        /// <summary>How long to keep retrying while the bridge is busy with another request (HTTP 429).</summary>
        const float BusyRetrySeconds = 60;

        // Sends any Interactions request through the PC bridge and returns the raw response JSON.
        // Explicit lanes skip a busy request so the scheduler can select fresh evidence.
        // Legacy tools keep their exclusive transport and retry policy.
        public static async Task<string> PostAsync(string endpoint, string requestJson, CancellationToken cancellation,
            string expectedProvider = null, string expectedModel = null, string lane = null)
        {
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
                (uri.Scheme != "http" && uri.Scheme != "https"))
                throw new ArgumentException("Configure a valid verification bridge URL in the scene Inspector.");
            var deadline = DateTime.UtcNow.AddSeconds(BusyRetrySeconds);
            while (true)
            {
                var (code, text, error) = await SendAsync(uri, requestJson, cancellation, expectedProvider, expectedModel, lane);
                if (code == 429 && lane == null && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(750, cancellation);
                    continue;
                }
                if (code == 401)
                    throw new UnauthorizedAccessException("Gemini authentication failed (401). Exit Play mode, replace the API key in AHC > VLM Backend and apply again.");
                if (error != null)
                    throw new InvalidOperationException("Verification bridge HTTP " + code + ": " + error + " " + text);
                return text;
            }
        }

        static async Task<(long code, string text, string error)> SendAsync(Uri uri, string requestJson, CancellationToken cancellation,
            string expectedProvider, string expectedModel, string lane)
        {
            using var request = new UnityWebRequest(uri, "POST");
            request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(requestJson));
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json");
            if (lane != null) request.SetRequestHeader("X-HomeCare-Lane", lane);
            if (expectedProvider != null) request.SetRequestHeader("X-HomeCare-Provider", expectedProvider);
            if (expectedModel != null) request.SetRequestHeader("X-HomeCare-Model", expectedModel);
            request.timeout = 150;
            var operation = request.SendWebRequest();
            while (!operation.isDone)
            {
                if (cancellation.IsCancellationRequested)
                {
                    request.Abort();
                    cancellation.ThrowIfCancellationRequested();
                }
                await Task.Yield();
            }
            cancellation.ThrowIfCancellationRequested();
            bool ok = request.result == UnityWebRequest.Result.Success;
            return (request.responseCode, request.downloadHandler.text, ok ? null : request.error ?? "request failed");
        }
    }
}
