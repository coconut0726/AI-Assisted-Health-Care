using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace HomeCare.Authoring
{
    public static class CarePlanPublishChecks
    {
        sealed class Server : HttpMessageHandler
        {
            public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Reply;
            public int Calls;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
            { Calls++; return Reply(request, cancellation); }
        }

        public static int Run(string directory) => RunAsync(directory).GetAwaiter().GetResult();

        static async Task<int> RunAsync(string directory)
        {
            int count = 0;
            Action<bool, string> check = (value, name) => { if (!value) throw new Exception("Care-plan publication: " + name); count++; };
            var plan = JObject.Parse(File.ReadAllText(Path.Combine(directory, "tabletop_action_requirements.json")));
            plan["supplies"] = new JArray(new JObject { ["itemId"] = "tray", ["displayName"] = "Tray", ["keywords"] = new JArray("tray") });
            var action = (JObject)plan["steps"][0]["actions"][0];
            action["notify_nurse"] = true;
            var requirement = plan.Descendants().OfType<JObject>().First(q => q["requirement_id"] != null);
            requirement["requires_expert_review"] = true;
            var record = new JObject { ["patient_id"] = "james", ["version"] = 7, ["updated_by"] = "nurse", ["plan"] = plan };
            using var handler = new Server();
            using var http = new HttpClient(handler);
            var client = new CarePlanPublisher(http);
            handler.Reply = (request, ct) =>
            {
                check(request.Method == HttpMethod.Get, "version check uses GET");
                check(request.RequestUri.AbsoluteUri == "https://example.test/api/patients/james/plan", "target endpoint");
                check(request.Headers.Authorization?.ToString() == "Bearer fake-token", "request bearer token");
                return Task.FromResult(Response(HttpStatusCode.OK, record));
            };
            var current = await client.CheckAsync("https://example.test/", "james", "fake-token", CancellationToken.None);
            check(current.Version == 7, "live base version");
            handler.Reply = async (request, ct) =>
            {
                check(request.Method == HttpMethod.Put, "publication uses PUT");
                var body = JObject.Parse(await request.Content.ReadAsStringAsync());
                check((int)body["base_version"] == 7 && (string)body["updated_by"] == "ai", "base version and PC provenance");
                check(JToken.DeepEquals(body["plan"], plan), "mobile extras and expert-review flags preserved exactly");
                var saved = (JObject)record.DeepClone(); saved["version"] = 8; saved["updated_by"] = "ai";
                return Response(HttpStatusCode.OK, saved);
            };
            var published = await client.PublishAsync("https://example.test", "james", "fake-token", current.Version, plan.ToString(), CancellationToken.None);
            check(published.Version == 8 && published.UpdatedBy == "ai", "published server version returned");

            handler.Reply = (request, ct) => Task.FromResult(Response(HttpStatusCode.Conflict, new JObject { ["latest_version"] = 9 }));
            int before = handler.Calls;
            bool conflict = false;
            try { await client.PublishAsync("https://example.test", "james", "", 7, plan.ToString(), CancellationToken.None); }
            catch (CarePlanConflictException) { conflict = true; }
            check(conflict && handler.Calls == before + 1, "conflict stops without automatic retry/overwrite");

            before = handler.Calls;
            bool invalid = false;
            try { await client.PublishAsync("https://example.test", "james", "", 7, "{}", CancellationToken.None); }
            catch (ArgumentException) { invalid = true; }
            check(invalid && handler.Calls == before, "invalid local plan never uploaded");
            foreach (var pair in new[] { ("https://example.test?x=1", "james"), ("https://example.test", "../james") })
            {
                bool rejected = false;
                try { CarePlanPublisher.Endpoint(pair.Item1, pair.Item2); } catch (ArgumentException) { rejected = true; }
                check(rejected, "invalid target rejected");
            }
            handler.Reply = (request, ct) => Task.FromResult(Response(HttpStatusCode.Unauthorized, new JObject()));
            bool denied = false;
            try { await client.CheckAsync("https://example.test", "james", "bad-token", CancellationToken.None); }
            catch (InvalidOperationException e) { denied = e.Message.Contains("Access refused") && !e.Message.Contains("bad-token"); }
            check(denied, "authentication failure is clear and never echoes token");
            var wrong = (JObject)record.DeepClone(); wrong["patient_id"] = "other";
            handler.Reply = (request, ct) => Task.FromResult(Response(HttpStatusCode.OK, wrong));
            bool mismatched = false;
            try { await client.CheckAsync("https://example.test", "james", "", CancellationToken.None); }
            catch (InvalidOperationException) { mismatched = true; }
            check(mismatched, "another patient's version cannot authorize publication");
            return count;
        }

        static HttpResponseMessage Response(HttpStatusCode status, JObject body) =>
            new HttpResponseMessage(status) { Content = new StringContent(body.ToString(Formatting.None)) };
    }
}
