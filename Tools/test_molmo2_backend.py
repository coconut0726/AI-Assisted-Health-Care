import base64
import io
import json
import tempfile
import types
from pathlib import Path
from unittest import TestCase, main, mock

import molmo2_backend as molmo
from verification_bridge import BackendRouter, ollama_request, selected_model


class MolmoPackingTests(TestCase):
    def payload(self):
        return {"system_instruction": "Judge only visible evidence.", "response_format": {"schema": {"type": "object"}},
                "input": [{"type": "text", "text": "Rule-only frame f1 at t1"},
                          {"type": "image", "data": "AQ=="},
                          {"type": "text", "text": "CURRENT frame f2 at t2"},
                          {"type": "image", "data": "Ag=="}]}

    def test_interleaved_evidence_is_preserved_without_loading_models(self):
        content = molmo.molmo_messages(self.payload(), base64.b64decode)[0]["content"]
        self.assertIn('"type": "object"', content[0]["text"])
        self.assertEqual(content[1:], [{"type": "text", "text": "Rule-only frame f1 at t1"},
            {"type": "text", "text": "[Image 1]"}, {"type": "image", "image": b'\x01'},
            {"type": "text", "text": "CURRENT frame f2 at t2"},
            {"type": "text", "text": "[Image 2]"}, {"type": "image", "image": b'\x02'}])

    def test_text_only_authoring_is_supported(self):
        payload = self.payload()
        payload["input"] = [{"type": "text", "text": "Generate a care plan"}]
        messages = molmo.molmo_messages(payload, lambda _: self.fail("No image expected"))
        self.assertEqual(messages[0]["content"][-1]["text"], "Generate a care plan")

    def test_raw_video_is_not_reinterpreted_as_a_snapshot(self):
        payload = self.payload()
        payload["input"] = [{"type": "video", "data": "AQ=="}]
        with self.assertRaisesRegex(ValueError, "video"):
            molmo.molmo_messages(payload, lambda _: None)

    def test_bad_json_and_wrong_schema_fail_closed(self):
        with self.assertRaises(molmo.MolmoBackendError):
            molmo.structured_result("The action looks correct", lambda **_: None, {})
        with self.assertRaises(molmo.MolmoBackendError):
            molmo.structured_result("[]", lambda **_: None, {})
        def reject(**_):
            raise ValueError("missing required checks")
        with self.assertRaisesRegex(molmo.MolmoBackendError, "schema"):
            molmo.structured_result('{"status":"satisfied"}', reject, {})

    def test_valid_unknown_result_is_preserved(self):
        content = '{"results":[{"status":"unknown","reason":"Occluded"}]}'
        seen = []
        result = molmo.structured_result(content, lambda **kw: seen.append(kw), {"type": "object"})
        self.assertEqual(result["results"][0]["status"], "unknown")
        self.assertEqual(seen[0]["schema"], {"type": "object"})


class ModelRoutingTests(TestCase):
    def test_qwen35_uses_ollama_vision_schema_and_disables_thinking(self):
        payload = {"system_instruction": "Verify", "input": [{"type": "image", "data": "AQ=="}],
                   "response_format": {"schema": {"type": "object"}}}
        packed = ollama_request(payload, {"model": "qwen3.5:4b"})
        self.assertFalse(packed["think"])
        self.assertEqual(packed["messages"][-1]["images"], ["AQ=="])
        self.assertEqual(packed["format"], {"type": "object"})
        self.assertNotIn("think", ollama_request(payload, {"model": "qwen3-vl:4b-instruct"}))

    def test_molmo_route_is_lazy_has_provenance_and_releases_model_on_switch(self):
        backend = mock.Mock()
        backend.return_value = b'{"provider":"Molmo2","model":"allenai/Molmo2-4B"}'
        factory = mock.Mock(return_value=backend)
        config = {"provider": "molmo2", "model": "qwen3-vl:4b-instruct", "molmo2_model": molmo.DEFAULT_MODEL}
        router = BackendRouter(config, molmo_factory=factory)
        factory.assert_not_called()
        self.assertEqual(router.snapshot()["model"], molmo.DEFAULT_MODEL)
        self.assertEqual(json.loads(router.forward(b'{}', router.snapshot()))["provider"], "Molmo2")
        factory.assert_called_once()
        router.forward(b'{}', router.snapshot())
        factory.assert_called_once()
        router.configure("ollama", config)
        backend.close.assert_called_once()
        self.assertEqual(router.snapshot()["model"], "qwen3-vl:4b-instruct")

    def test_rejected_molmo_settings_leave_route_unchanged(self):
        config = {"provider": "ollama", "model": "qwen3-vl:4b-instruct"}
        router = BackendRouter(config)
        with self.assertRaises(ValueError):
            router.configure("molmo2", dict(config, molmo2_model=""))
        self.assertEqual(router.snapshot()["provider"], "ollama")

    def test_model_selection_keeps_all_three_ids_distinct(self):
        config = {"model": "qwen3.5:4b", "molmo2_model": molmo.DEFAULT_MODEL, "gemini_model": "gemini-test"}
        self.assertEqual(selected_model(config, "ollama"), "qwen3.5:4b")
        self.assertEqual(selected_model(config, "molmo2"), molmo.DEFAULT_MODEL)
        self.assertEqual(selected_model(config, "gemini"), "gemini-test")


class CachePreparationTests(TestCase):
    def test_check_only_never_bootstraps_or_downloads_dependencies(self):
        with tempfile.TemporaryDirectory() as folder, mock.patch.object(molmo, "PACKAGES", Path(folder)), \
                mock.patch.object(molmo.urllib.request, "urlopen") as network, \
                mock.patch.object(molmo, "dependency_command") as install:
            with self.assertRaises(molmo.MolmoBackendError):
                molmo.prepare_dependencies(check_only=True)
            network.assert_not_called()
            install.assert_not_called()

    def test_prepared_dependencies_are_reused_without_download(self):
        with tempfile.TemporaryDirectory() as folder, mock.patch.object(molmo, "PACKAGES", Path(folder)), \
                mock.patch.object(molmo.urllib.request, "urlopen") as network:
            (Path(folder) / ".ahc-dependencies.json").write_text(json.dumps(molmo.TORCH + molmo.DEPENDENCIES), encoding="utf-8")
            molmo.prepare_dependencies()
            network.assert_not_called()

    def test_model_preparation_uses_selected_repo_and_project_cache(self):
        with tempfile.TemporaryDirectory() as folder:
            snapshot = Path(folder)
            for name in ("model.safetensors", "config.json", "preprocessor_config.json",
                         "processor_config.json", "tokenizer_config.json", "tokenizer.json"):
                (snapshot / name).write_text("{}", encoding="utf-8")
            download = mock.Mock(return_value=folder)
            with mock.patch.dict("sys.modules", {"huggingface_hub": types.SimpleNamespace(snapshot_download=download)}), \
                    mock.patch.object(molmo, "prepare_dependencies"), mock.patch.object(molmo, "enable_packages"):
                self.assertEqual(molmo.ensure_model(), snapshot)
                self.assertEqual(download.call_args.kwargs["repo_id"], "allenai/Molmo2-4B")
                self.assertFalse(download.call_args.kwargs["local_files_only"])
                self.assertIn("LocalVlm", download.call_args.kwargs["cache_dir"])
                molmo.ensure_model(check_only=True)
                self.assertTrue(download.call_args.kwargs["local_files_only"])

    def test_incomplete_cached_weight_shards_are_not_reported_ready(self):
        with tempfile.TemporaryDirectory() as folder:
            snapshot = Path(folder)
            (snapshot / "model.safetensors.index.json").write_text(json.dumps({"weight_map": {"layer": "missing.safetensors"}}), encoding="utf-8")
            with mock.patch.dict("sys.modules", {"huggingface_hub": types.SimpleNamespace(snapshot_download=lambda **_: folder)}), \
                    mock.patch.object(molmo, "prepare_dependencies"), mock.patch.object(molmo, "enable_packages"):
                with self.assertRaisesRegex(molmo.MolmoBackendError, "incomplete"):
                    molmo.ensure_model(check_only=True)


if __name__ == "__main__":
    main()
