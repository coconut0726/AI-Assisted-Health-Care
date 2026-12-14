"""Optional Molmo2 adapter. Importing this module never downloads or loads a model.

--prepare installs an isolated dependency directory and downloads missing HF files.
Inference imports these dependencies lazily; Ollama/Gemini remain stdlib-only.
"""
import argparse
import base64
import gc
import hashlib
import io
import json
import os
from pathlib import Path
import runpy
import subprocess
import sys
import time
import urllib.request
import urllib.error
import zipfile

ROOT = Path(__file__).resolve().parent.parent
DEFAULT_MODEL = "allenai/Molmo2-4B"
PACKAGES = ROOT / "LocalVlm" / "runtime" / "molmo2" / ("py%d%d" % sys.version_info[:2])
HF_CACHE = ROOT / "LocalVlm" / "huggingface"
DEPENDENCIES = ["transformers==4.57.1", "accelerate>=1.2,<2", "pillow>=10,<13",
                "einops>=0.8,<1", "jsonschema>=4.23,<5"]
TORCH = ["torch==2.9.1+cu128", "torchvision==0.24.1+cu128"]


class MolmoBackendError(Exception):
    pass


def enable_packages():
    if str(PACKAGES) not in sys.path:
        # site.addsitedir also activates .pth files required by some wheels.
        import site
        sys.path.insert(0, str(PACKAGES))
        site.addsitedir(str(PACKAGES))
    os.environ.setdefault("HF_HOME", str(HF_CACHE))
    os.environ.setdefault("HF_MODULES_CACHE", str(HF_CACHE / "modules"))


def dependency_command(*arguments):
    # Works with the project's embedded Python (which has neither pip nor venv).
    code = ("import sys,site,runpy;sys.path.insert(0,sys.argv.pop(1));"
            "site.addsitedir(sys.path[0]);runpy.run_module('pip',run_name='__main__')")
    environment = dict(os.environ)
    environment.pop("GEMINI_API_KEY", None)
    subprocess.run([sys.executable, "-c", code, str(PACKAGES), *arguments],
                   env=environment, check=True)


def prepare_dependencies(check_only=False):
    fingerprint = json.dumps(TORCH + DEPENDENCIES)
    marker = PACKAGES / ".ahc-dependencies.json"
    if marker.exists() and marker.read_text(encoding="utf-8") == fingerprint:
        return
    if check_only:
        raise MolmoBackendError("Molmo2 dependencies are missing. Use Apply & Start to prepare them.")
    if not (3, 10) <= sys.version_info[:2] <= (3, 13):
        raise MolmoBackendError("Molmo2 preparation needs Python 3.10-3.13. Use the portable project Python.")
    PACKAGES.mkdir(parents=True, exist_ok=True)
    if not (PACKAGES / "pip").exists():
        # Verify the bootstrap wheel against PyPI's published SHA256, without
        # modifying global Python or executing an unpinned bootstrap script.
        print("Preparing isolated pip for Molmo2 ...", flush=True)
        with urllib.request.urlopen("https://pypi.org/pypi/pip/25.3/json", timeout=60) as response:
            metadata = json.load(response)
        wheel = next(item for item in metadata["urls"] if item["filename"].endswith(".whl"))
        with urllib.request.urlopen(wheel["url"], timeout=120) as response:
            data = response.read()
        if hashlib.sha256(data).hexdigest() != wheel["digests"]["sha256"]:
            raise MolmoBackendError("pip wheel checksum mismatch; preparation stopped.")
        with zipfile.ZipFile(io.BytesIO(data)) as archive:
            for entry in archive.infolist():
                target = (PACKAGES / entry.filename).resolve()
                if not target.is_relative_to(PACKAGES.resolve()):
                    raise MolmoBackendError("Invalid bootstrap archive path")
            archive.extractall(PACKAGES)
    print("Installing isolated Molmo2/PyTorch dependencies (first use only) ...", flush=True)
    # Resolve in one transaction: a later --target install could otherwise
    # replace CUDA torch with a different torch pulled in by accelerate.
    dependency_command("install", "--upgrade", "--target", str(PACKAGES),
                       "--extra-index-url", "https://download.pytorch.org/whl/cu128",
                       *TORCH, *DEPENDENCIES)
    # Verify in a fresh process, rather than importing an older in-process package.
    code = ("import sys,site;sys.path.insert(0,sys.argv[1]);site.addsitedir(sys.argv[1]);"
            "import torch,torchvision,transformers,accelerate,PIL,einops,jsonschema;"
            "assert transformers.__version__=='4.57.1'")
    subprocess.run([sys.executable, "-c", code, str(PACKAGES)], check=True)
    marker.write_text(fingerprint, encoding="utf-8")


def ensure_model(model=DEFAULT_MODEL, check_only=False):
    prepare_dependencies(check_only)
    enable_packages()
    from huggingface_hub import snapshot_download
    print("Checking Molmo2 cache ..." if check_only else "Preparing Molmo2 model cache; missing files download automatically ...", flush=True)
    snapshot = Path(snapshot_download(repo_id=model, cache_dir=str(HF_CACHE / "hub"),
        local_files_only=check_only, allow_patterns=["*.json", "*.safetensors", "*.py", "*.jinja", "*.txt"]))
    index = snapshot / "model.safetensors.index.json"
    weights = set(json.loads(index.read_text(encoding="utf-8"))["weight_map"].values()) if index.exists() else {"model.safetensors"}
    required = weights | {"config.json", "preprocessor_config.json", "processor_config.json", "tokenizer_config.json", "tokenizer.json"}
    if any(not (snapshot / name).is_file() for name in required):
        raise MolmoBackendError("Molmo2 cache is incomplete. Rerun Apply & Start to resume downloading.")
    return snapshot


def molmo_messages(payload, decode_image):
    """Keep frame labels, timestamps and images interleaved in one user turn."""
    schema = payload["response_format"].get("schema")
    if not isinstance(schema, dict):
        raise ValueError("A JSON schema is required")
    content = [{"type": "text", "text": payload["system_instruction"] +
        "\nReturn exactly one JSON object matching this schema. No Markdown or commentary.\n" +
        json.dumps(schema, ensure_ascii=False)}]
    image_index = 0
    for part in payload["input"]:
        if isinstance(part, dict) and part.get("type") == "text" and isinstance(part.get("text"), str):
            content.append({"type": "text", "text": part["text"]})
        elif isinstance(part, dict) and part.get("type") == "image" and isinstance(part.get("data"), str) and part["data"]:
            image_index += 1
            # Molmo's template moves image tokens to the front of the prompt.
            # Explicit numbering keeps each timestamp/scope label tied to its view.
            content.append({"type": "text", "text": f"[Image {image_index}]"})
            content.append({"type": "image", "image": decode_image(part["data"])})
        else:
            raise ValueError("Molmo2 bridge accepts text/images only; raw video must not be silently dropped")
    # Molmo's official template accepts the task instruction in the user turn.
    return [{"role": "user", "content": content}]


def structured_result(content, validate, schema):
    """Reject prose, truncated output and schema violations instead of inventing a pass."""
    try:
        result = json.loads(content)
    except (ValueError, TypeError) as error:
        raise MolmoBackendError("Molmo2 did not return valid structured JSON") from error
    if not isinstance(result, dict):
        raise MolmoBackendError("Molmo2 must return a JSON object")
    try:
        validate(instance=result, schema=schema)
    except Exception as error:
        # Do not echo model output, images or the prompt into diagnostics.
        raise MolmoBackendError("Molmo2 JSON did not match the requested schema") from error
    return result


class Molmo2Backend:
    def __init__(self, config):
        self.config = dict(config)
        self.model_id = config.get("molmo2_model", DEFAULT_MODEL)
        self.model = self.processor = self.torch = None

    def close(self):
        self.model = self.processor = None
        gc.collect()
        if self.torch is not None and self.torch.cuda.is_available():
            self.torch.cuda.empty_cache()

    def load(self):
        if self.model is not None:
            return
        enable_packages()
        try:
            import torch
            from transformers import AutoProcessor, AutoModelForImageTextToText
        except (ImportError, OSError) as error:
            raise MolmoBackendError("Molmo2 dependencies are missing. Use Apply & Start to prepare them.") from error
        self.torch = torch
        use_gpu = self.config.get("num_gpu") != 0 and torch.cuda.is_available()
        if use_gpu:
            # Ollama cannot evict its resident model for a different inference
            # process. Release only this project's selected Ollama model.
            url = self.config.get("ollama_url", "http://127.0.0.1:11434").rstrip("/") + "/api/generate"
            request = urllib.request.Request(url, data=json.dumps({"model": self.config["model"],
                "keep_alive": 0}).encode("utf-8"), headers={"Content-Type": "application/json"}, method="POST")
            try:
                with urllib.request.urlopen(request, timeout=30) as response:
                    response.read()
            except (OSError, urllib.error.URLError):
                pass  # No running Ollama service/model is also a valid setup.
        dtype = (torch.bfloat16 if torch.cuda.is_bf16_supported() else torch.float16) if use_gpu else torch.float32
        common = {"trust_remote_code": True, "cache_dir": str(HF_CACHE / "hub")}
        try:
            self.processor = AutoProcessor.from_pretrained(self.model_id, **common)
            model = AutoModelForImageTextToText.from_pretrained(self.model_id, **common,
                dtype=dtype, device_map="auto" if use_gpu else "cpu",
                offload_folder=str(ROOT / "LocalVlm" / "offload"))
            self.model = model.eval()
        except Exception as error:
            self.close()
            raise MolmoBackendError("Molmo2 could not load. Check the model cache, available memory and NVIDIA driver.") from error

    def __call__(self, body, _unused_key=""):
        # Validate unsupported parts before loading weights.
        payload = json.loads(body)
        enable_packages()
        try:
            from PIL import Image
        except ImportError as error:
            raise MolmoBackendError("Molmo2 dependencies are missing. Use Apply & Start to prepare them.") from error
        def decode(data):
            try:
                with Image.open(io.BytesIO(base64.b64decode(data, validate=True))) as image:
                    return image.convert("RGB")
            except (OSError, ValueError) as error:
                raise ValueError("Invalid image data") from error
        messages = molmo_messages(payload, decode)
        started = time.monotonic()
        self.load()
        from jsonschema import validate
        try:
            inputs = self.processor.apply_chat_template(messages, tokenize=True,
                add_generation_prompt=True, return_tensors="pt", return_dict=True)
            inputs = {key: value.to(self.model.device) if hasattr(value, "to") else value
                      for key, value in inputs.items()}
            limit = int(self.config.get("num_predict", 4096))
            with self.torch.inference_mode():
                output = self.model.generate(**inputs, max_new_tokens=limit, do_sample=False)
            tokens = output[0, inputs["input_ids"].shape[1]:]
            eos = self.model.generation_config.eos_token_id
            eos = eos if isinstance(eos, (list, tuple)) else [eos]
            if len(tokens) >= limit and int(tokens[-1]) not in eos:
                raise MolmoBackendError("Molmo2 reached the output limit; no verification verdict was accepted")
            content = self.processor.tokenizer.decode(tokens, skip_special_tokens=True)
            structured_result(content, validate, payload["response_format"]["schema"])
        except (ValueError, MolmoBackendError):
            raise
        except Exception as error:
            raise MolmoBackendError("Molmo2 inference failed; check memory and the local runtime") from error
        return json.dumps({"status": "completed", "provider": "Molmo2", "model": self.model_id,
            "steps": [{"type": "model_output", "content": [{"type": "text", "text": content}]}],
            "local_timings": {"total_duration": int((time.monotonic() - started) * 1e9)}},
            ensure_ascii=False).encode("utf-8")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--prepare", action="store_true")
    parser.add_argument("--check-only", action="store_true")
    parser.add_argument("--model", default=DEFAULT_MODEL)
    args = parser.parse_args()
    if args.prepare or args.check_only:
        ensure_model(args.model, args.check_only)
    return 0


if __name__ == "__main__":
    sys.exit(main())
