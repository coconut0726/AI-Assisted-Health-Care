import http.client
import json
import threading
import unittest
from unittest import mock
import urllib.error

from verification_bridge import MAX_REQUEST_BYTES, BackendRouter, create_server, ollama_request


class BridgeTests(unittest.TestCase):
    def setUp(self):
        self.calls = []
        self.upstream_error = None
        self.started = threading.Event()
        self.release = threading.Event()
        self.release.set()

        def forward(body, key):
            self.calls.append((json.loads(body), key))
            self.started.set()
            self.release.wait(3)
            if self.upstream_error:
                raise self.upstream_error
            return json.dumps({"status": "completed", "steps": [{
                "type": "model_output", "content": [{"type": "text", "text": json.dumps({
                    "step_id": "s1", "results": [{"requirement_id": "s1_r1", "status": "unknown",
                    "evidence": "", "reason": "No sufficient observation in this test fixture"}]
                })}]
            }]}).encode()

        self.server = create_server("127.0.0.1", 0, "test-key-not-a-real-credential", forward)
        self.thread = threading.Thread(target=self.server.serve_forever, kwargs={"poll_interval": 0.02}, daemon=True)
        self.thread.start()

    def tearDown(self):
        self.release.set()
        self.server.shutdown()
        self.server.server_close()
        self.thread.join(1)

    def request(self, method="POST", path="/verify", payload=None, raw=None, headers=None):
        connection = http.client.HTTPConnection(*self.server.server_address, timeout=5)
        body = raw if raw is not None else json.dumps(payload or self.valid_payload())
        connection.request(method, path, body=None if method == "GET" else body, headers=headers or {"Content-Type": "application/json"})
        response = connection.getresponse()
        answer = json.loads(response.read())
        status = response.status
        connection.close()
        return status, answer

    @staticmethod
    def valid_payload():
        return {"model": "test-model", "store": True, "system_instruction": "Test only", "input": [
            {"type": "image", "mime_type": "image/jpeg", "data": "test-image"}
        ], "response_format": {"type": "text", "mime_type": "application/json", "schema": {"type": "object"}}}

    def test_health_without_sending_media(self):
        status, answer = self.request("GET", "/health")
        self.assertEqual(status, 200)
        self.assertTrue(answer["key_configured"])
        self.assertEqual(self.calls, [])

    def test_round_trip_preserves_structured_result_and_disables_storage(self):
        status, answer = self.request()
        self.assertEqual(status, 200)
        result = json.loads(answer["steps"][0]["content"][0]["text"])
        self.assertEqual(result["results"][0]["status"], "unknown")
        self.assertFalse(self.calls[0][0]["store"])
        self.assertNotIn("x-goog-api-key", self.calls[0][0])

    def test_temporal_samples_reach_provider_in_order(self):
        payload = self.valid_payload()
        payload["input"] = [
            {"type": "text", "text": "Completion: f2. Execution-rule window: f1, f2."},
            {"type": "text", "text": "Execution-rule sample f1, captured 2026-12-08T00:00:01Z."},
            {"type": "image", "mime_type": "image/jpeg", "data": "AQ=="},
            {"type": "text", "text": "CURRENT frame f2, captured 2026-12-08T00:00:02Z."},
            {"type": "image", "mime_type": "image/jpeg", "data": "Ag=="},
        ]
        status, _ = self.request(payload=payload)
        self.assertEqual(status, 200)
        self.assertEqual(self.calls[0][0]["input"], payload["input"])

    def test_malformed_json_does_not_call_provider(self):
        self.assertEqual(self.request(raw="{")[0], 400)
        self.assertEqual(self.calls, [])

    def test_unexpected_provider_fields_rejected(self):
        payload = self.valid_payload()
        payload["tools"] = [{"type": "unwanted"}]
        self.assertEqual(self.request(payload=payload)[0], 400)
        self.assertEqual(self.calls, [])

    def test_oversized_upload_rejected_before_reading_body(self):
        self.assertEqual(self.request(raw="", headers={"Content-Length": str(MAX_REQUEST_BYTES + 1)})[0], 413)
        self.assertEqual(self.calls, [])

    def test_provider_rejection_is_not_a_successful_verdict(self):
        self.upstream_error = urllib.error.HTTPError("https://provider.invalid", 429, "limited", {}, None)
        status, answer = self.request()
        self.assertEqual(status, 502)
        self.assertEqual(answer["provider_status"], 429)

    def test_bad_gemini_key_reports_auth_failure_without_echoing_provider_details(self):
        self.upstream_error = urllib.error.HTTPError("https://provider.invalid", 401, "private detail", {}, None)
        status, answer = self.request()
        self.assertEqual(status, 401)
        self.assertIn("VLM Backend", answer["error"])
        self.assertNotIn("private detail", str(answer))

    def test_unknown_route_does_not_call_provider(self):
        self.assertEqual(self.request(path="/other")[0], 404)
        self.assertEqual(self.calls, [])

    def test_concurrent_submission_is_rejected(self):
        self.release.clear()
        first = threading.Thread(target=self.request, daemon=True)
        first.start()
        self.assertTrue(self.started.wait(2))
        self.assertEqual(self.request()[0], 429)
        self.release.set()
        first.join(2)
        self.assertEqual(len(self.calls), 1)


class OllamaTemporalPackingTests(unittest.TestCase):
    def test_frame_labels_images_and_frame_id_schema_stay_aligned(self):
        schema = {"type": "object", "properties": {"frame_ids": {"type": "array", "items": {"enum": ["f1", "f2"]}}}}
        payload = {"system_instruction": "Check the assigned views only.", "response_format": {"schema": schema}, "input": [
            {"type": "text", "text": "Action context"},
            {"type": "text", "text": "Rule-only f1 at 00:00:01"},
            {"type": "image", "data": "AQ=="},
            {"type": "text", "text": "Current f2 at 00:00:02"},
            {"type": "image", "data": "Ag=="},
        ]}
        packed = ollama_request(payload, {"model": "qwen-test:4b"})
        self.assertEqual(packed["messages"][2], {"role": "user", "content": "Rule-only f1 at 00:00:01", "images": ["AQ=="]})
        self.assertEqual(packed["messages"][3], {"role": "user", "content": "Current f2 at 00:00:02", "images": ["Ag=="]})
        self.assertNotIn("images", packed["messages"][1])
        self.assertEqual(packed["format"], schema)

    def test_a_sampled_window_does_not_silently_enable_raw_video(self):
        with self.assertRaisesRegex(ValueError, "video"):
            ollama_request({"system_instruction": "Test", "input": [{"type": "video", "data": "not-supported"}]}, {"model": "qwen-test:4b"})


class MissingKeyTests(unittest.TestCase):
    def test_missing_key_is_an_actionable_error(self):
        server = create_server("127.0.0.1", 0, "", lambda *_: self.fail("Provider should not be called"))
        thread = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.02}, daemon=True)
        thread.start()
        try:
            connection = http.client.HTTPConnection(*server.server_address, timeout=3)
            connection.request("POST", "/verify", json.dumps(BridgeTests.valid_payload()))
            response = connection.getresponse()
            self.assertEqual(response.status, 503)
            self.assertIn("GEMINI_API_KEY", json.loads(response.read())["error"])
            connection.close()
        finally:
            server.shutdown()
            server.server_close()
            thread.join(1)


class BackendSwitchTests(unittest.TestCase):
    def setUp(self):
        self.calls = []
        self.started, self.release = threading.Event(), threading.Event()
        self.release.set()
        self.config = {"provider": "ollama", "model": "qwen-test:4b", "gemini_model": "gemini-test"}

        def answer():
            return {"status": "completed", "steps": [{"type": "model_output", "content": [
                {"type": "text", "text": '{"step_id":"s1","results":[]}'}]}]}

        def gemini(body, key):
            self.calls.append(("gemini", json.loads(body), key))
            return json.dumps(answer()).encode()

        def ollama_factory(config):
            def forward(body, _key):
                self.calls.append(("ollama", config["model"], None))
                self.started.set()
                self.release.wait(3)
                return json.dumps(dict(answer(), provider="Ollama", model=config["model"])).encode()
            return forward

        self.router = BackendRouter(self.config, gemini_forward=gemini, ollama_factory=ollama_factory)
        self.server = create_server("127.0.0.1", 0, "", backend=self.router,
                                    control_token="test-control-token", instance_id="test-instance")
        self.thread = threading.Thread(target=self.server.serve_forever, kwargs={"poll_interval": 0.02}, daemon=True)
        self.thread.start()

    def tearDown(self):
        self.release.set()
        self.server.shutdown()
        self.server.server_close()
        self.thread.join(1)

    def request(self, path="/verify", payload=None, authorized=False, headers=None):
        connection = http.client.HTTPConnection(*self.server.server_address, timeout=5)
        request_headers = {"Content-Type": "application/json"}
        if authorized:
            request_headers["Authorization"] = "Bearer test-control-token"
        request_headers.update(headers or {})
        connection.request("GET" if path == "/health" else "POST", path,
                           None if path == "/health" else json.dumps(payload if payload is not None else BridgeTests.valid_payload()),
                           request_headers)
        response = connection.getresponse()
        result = response.status, json.loads(response.read())
        connection.close()
        return result

    def configure(self, provider, key=None):
        payload = {"provider": provider, "config": self.config}
        if key is not None:
            payload["api_key"] = key
        return self.request("/configure", payload, authorized=True)

    def test_switches_both_routes_and_overrides_the_legacy_scene_model(self):
        self.assertEqual(self.request()[1]["model"], "qwen-test:4b")
        self.assertEqual(self.configure("gemini", "fake-session-key")[0], 200)
        status, answer = self.request()
        self.assertEqual(status, 200)
        self.assertEqual(answer["provider"], "Gemini")
        self.assertEqual(answer["model"], "gemini-test")
        self.assertEqual(self.calls[-1][1]["model"], "gemini-test")
        self.assertEqual(self.calls[-1][2], "fake-session-key")
        self.assertEqual(self.configure("ollama")[0], 200)
        self.assertEqual(self.request()[1]["provider"], "Ollama")
        self.assertEqual(self.configure("gemini")[0], 200)  # reuse the in-memory session key
        self.assertEqual(len(self.calls), 3)  # selection/health never runs an inference

    def test_missing_gemini_key_leaves_the_working_qwen_route_unchanged(self):
        self.assertEqual(self.configure("gemini")[0], 400)
        self.assertEqual(self.request("/health")[1]["provider"], "ollama")
        self.assertEqual(self.request()[1]["provider"], "Ollama")

    def test_settings_and_shutdown_require_the_project_control_token(self):
        payload = {"provider": "gemini", "config": self.config, "api_key": "fake-session-key"}
        self.assertEqual(self.request("/configure", payload)[0], 403)
        self.assertEqual(self.request("/shutdown", {})[0], 403)
        self.assertEqual(self.request("/health")[1]["provider"], "ollama")

    def test_probe_exercises_real_bridge_without_model_or_images(self):
        import benchmark_dual_query as probe
        from unittest.mock import patch
        def factory(config):
            def reply(body, key):
                request = json.loads(body)
                self.assertIn(sum(x["type"] == "image" for x in request["input"]), [1, 4, 5])
                return json.dumps({"status": "completed", "steps": [{"content": [{"text": '{"status":"yes"}'}]}]}).encode()
            return reply
        self.router.ollama_factory = factory
        with patch.object(probe.shutil, "which", return_value=None):
            report = probe.benchmark(self.server.server_port, b"a", [b"b"] * 4, 2, .05)
        self.assertEqual(report["parallel"]["round"]["success"], 2)
        self.assertEqual(report["scheduled"]["lane_latency"]["temporal"]["success"], 1)
        self.assertNotIn("input", report)

    def test_lane_pair_overlaps_but_duplicate_legacy_and_management_are_exclusive(self):
        a, b = ({"X-HomeCare-Lane": lane} for lane in ("static", "temporal"))
        self.assertEqual(self.request(headers={"X-HomeCare-Lane": "bogus"})[0], 400)
        self.release.clear()
        completed = []
        worker = threading.Thread(target=lambda: completed.append(self.request(headers=a)[0]), daemon=True)
        worker.start()
        self.assertTrue(self.started.wait(2))
        try:
            self.assertEqual(self.request(headers=a)[0], 429)
            self.assertEqual(self.request()[0], 429)
            self.assertEqual(self.configure("ollama")[0], 409)
            self.assertEqual(self.request("/shutdown", {}, authorized=True)[0], 409)
            # Independent handshakes so the temporal response can finish first.
            self.router.ollama_factory = lambda _config: lambda _body, _key: b'{"model":"test"}'
            self.assertEqual(self.request(headers=b)[0], 200)
            health = self.request("/health")[1]
            self.assertTrue(health["busy"])
            self.assertEqual(health["active_lanes"], ["static"])
            self.assertEqual(self.configure("ollama")[0], 409)
        finally:
            self.release.set()
            worker.join(3)
        self.assertEqual(completed, [200])
        self.assertEqual(self.request("/health")[1]["active_lanes"], [])

    def test_flash_lite_bounds_are_per_lane_and_follow_the_active_model(self):
        static = {"X-HomeCare-Lane": "static", "X-HomeCare-Provider": "gemini",
                  "X-HomeCare-Model": "gemini-3.5-flash-lite"}
        temporal = dict(static, **{"X-HomeCare-Lane": "temporal"})
        self.assertEqual(self.configure("gemini", "fake-session-key")[0], 200)
        self.assertEqual(self.request("/health")[1]["lane_limits"], {"static": 1, "temporal": 1})
        self.assertEqual(self.request(headers=static)[0], 409)
        self.config["gemini_model"] = "gemini-3.5-flash-lite"
        self.assertEqual(self.configure("gemini")[0], 200)
        health = self.request("/health")[1]
        self.assertEqual((health["bridge_version"], health["lane_limits"]), (4, {"static": 3, "temporal": 2}))
        self.assertEqual(self.request(headers={"X-HomeCare-Provider": "local"})[0], 409)

        ready = threading.Barrier(6, timeout=4)
        finish = [threading.Event() for _ in range(5)]
        completed = []

        def hold(body, key):
            payload = json.loads(body)
            self.calls.append((payload["model"], payload["store"]))
            index = int(payload["system_instruction"])
            ready.wait()
            finish[index].wait(4)
            return b'{"status":"completed"}'

        self.router.gemini_forward = hold

        def send(i):
            body = BridgeTests.valid_payload()
            body["system_instruction"] = str(i)
            completed.append(self.request(payload=body, headers=static if i < 3 else temporal)[0])

        workers = [threading.Thread(target=send, args=(i,), daemon=True) for i in range(5)]
        for worker in workers:
            worker.start()
        try:
            ready.wait()
            self.assertEqual(self.request("/health")[1]["active_counts"], {"static": 3, "temporal": 2})
            for headers in (static, temporal, {}):
                self.assertEqual(self.request(headers=headers)[0], 429)
            self.assertEqual(self.configure("ollama")[0], 409)
            self.assertEqual(self.request("/shutdown", {}, authorized=True)[0], 409)
            self.assertEqual(self.calls, [("gemini-3.5-flash-lite", False)] * 5)
            finish[1].set()
            workers[1].join(2)
            self.assertEqual(self.request("/health")[1]["active_counts"], {"static": 2, "temporal": 2})
            self.router.gemini_forward = lambda body, key: b'{"status":"completed"}'
            self.assertEqual(self.request(headers=static)[0], 200)
            self.assertEqual(self.request(headers=temporal)[0], 429)
        finally:
            for event in finish:
                event.set()
            for worker in workers:
                worker.join(3)
        self.assertEqual(completed, [200] * 5)
        self.assertEqual(self.request("/health")[1]["active_counts"], {})
        self.assertEqual(self.configure("ollama")[0], 200)
        self.assertEqual(self.request("/health")[1]["lane_limits"], {"static": 1, "temporal": 1})

    def test_active_inference_blocks_switch_and_shutdown(self):
        self.release.clear()
        worker = threading.Thread(target=self.request, daemon=True)
        worker.start()
        self.assertTrue(self.started.wait(2))
        self.assertTrue(self.request("/health")[1]["busy"])
        self.assertEqual(self.configure("gemini", "fake-session-key")[0], 409)
        self.assertEqual(self.request("/shutdown", {}, authorized=True)[0], 409)
        self.release.set()
        worker.join(2)
        self.assertEqual(self.request("/health")[1]["provider"], "ollama")

    def test_editor_backend_guard_prevents_an_unintended_cloud_request(self):
        self.assertEqual(self.configure("gemini", "fake-session-key")[0], 200)
        self.assertEqual(self.request(headers={"X-HomeCare-Provider": "ollama"})[0], 409)
        self.assertEqual(self.request(headers={"X-HomeCare-Provider": "gemini", "X-HomeCare-Model": "wrong-model"})[0], 409)
        self.assertEqual(self.calls, [])
        self.assertEqual(self.request(headers={"X-HomeCare-Provider": "gemini", "X-HomeCare-Model": "gemini-test"})[0], 200)

    def test_detection_can_ask_for_gemini_while_checks_stay_local(self):
        self.router.configure("ollama", self.config, "fake-session-key", require_key=False)
        self.assertEqual(self.request(headers={"X-HomeCare-Provider": "gemini"})[0], 200)
        self.assertEqual(self.calls[-1][0], "gemini")
        self.assertEqual(self.calls[-1][1]["model"], "gemini-test")
        self.assertEqual(self.request(headers={"X-HomeCare-Provider": "ollama"})[0], 200)
        self.assertEqual(self.calls[-1][0], "ollama")
        self.assertEqual(self.request()[0], 200)
        self.assertEqual(self.calls[-1][0], "ollama")

    def test_detection_gemini_request_without_a_key_fails_clearly(self):
        status, answer = self.request(headers={"X-HomeCare-Provider": "gemini"})
        self.assertEqual(status, 503)
        self.assertFalse(any(call[0] == "gemini" for call in self.calls))

    def test_local_only_guard_accepts_both_local_providers_and_rejects_cloud(self):
        self.assertEqual(self.request(headers={"X-HomeCare-Provider": "local"})[0], 200)
        self.router.molmo_factory = lambda config: mock.Mock(return_value=json.dumps({
            "provider": "Molmo2", "model": "allenai/Molmo2-4B", "status": "completed", "steps": []}).encode())
        self.assertEqual(self.configure("molmo2")[0], 200)
        status, answer = self.request(headers={"X-HomeCare-Provider": "local"})
        self.assertEqual(status, 200)
        self.assertEqual(answer["provider"], "Molmo2")
        self.assertEqual(self.request(headers={"X-HomeCare-Provider": "ollama"})[0], 409)
        self.assertEqual(self.configure("gemini", "fake-session-key")[0], 200)
        self.assertEqual(self.request(headers={"X-HomeCare-Provider": "local"})[0], 409)

    def test_health_does_not_disclose_api_or_control_keys(self):
        self.configure("gemini", "fake-session-key")
        _, health = self.request("/health")
        self.assertTrue(health["gemini_key_configured"])
        self.assertTrue(health["managed"])
        self.assertEqual(health["instance_id"], "test-instance")
        self.assertNotIn("api_key", health)
        self.assertNotIn("token", health)
        self.assertNotIn("fake-session-key", json.dumps(health))
        self.assertNotIn("test-control-token", json.dumps(health))

    def test_bad_provider_does_not_replace_the_existing_route(self):
        self.assertEqual(self.configure("other")[0], 400)
        self.assertEqual(self.request("/health")[1]["provider"], "ollama")

    def test_managed_shutdown_stops_the_server(self):
        self.assertEqual(self.request("/shutdown", {}, authorized=True)[0], 200)
        self.thread.join(2)
        self.assertFalse(self.thread.is_alive())


if __name__ == "__main__":
    unittest.main()
