"""Local V3 transport / inference probe. Use one RGB JPEG and four chronological joint ROI JPEGs."""
import argparse
import base64
import concurrent.futures as futures
import http.client
import json
import math
from pathlib import Path
import shutil
import statistics
import subprocess
import threading
import time


def call(port, body=None, lane=None, model=None):
    # Direct loopback only. No environment proxy, cloud fallback or redirects.
    connection = http.client.HTTPConnection("127.0.0.1", port, timeout=150)
    headers = {"Content-Type": "application/json", "X-HomeCare-Provider": "local"}
    if lane:
        headers["X-HomeCare-Lane"] = lane
    if model:
        headers["X-HomeCare-Model"] = model
    try:
        connection.request("GET" if body is None else "POST", "/health" if body is None else "/verify", body, headers)
        response = connection.getresponse()
        data = json.load(response)
        if response.status != 200:
            raise RuntimeError(f"Bridge HTTP {response.status}: {data.get('error', 'invalid response')}")
        return data
    finally:
        connection.close()


def pack(images, question):
    parts = [{"type": "text", "text": question}]
    for label, data in images:
        parts.extend([{"type": "text", "text": label},
                      {"type": "image", "mime_type": "image/jpeg", "data": base64.b64encode(data).decode("ascii")}])
    schema = {"type": "object", "additionalProperties": False, "required": ["status", "reason", "frame_ids"],
              "properties": {"status": {"type": "string", "enum": ["yes", "no", "unknown"]},
                             "reason": {"type": "string"}, "frame_ids": {"type": "array", "items": {"type": "string"}}}}
    return json.dumps({"model": "project-backend", "store": False, "input": parts,
                       "system_instruction": "Answer only from the supplied frames. Give a short reason and cite frame IDs.",
                       "response_format": {"type": "text", "mime_type": "application/json", "schema": schema}}).encode()


def memory_samples(done, samples):
    tool = shutil.which("nvidia-smi")
    if not tool:
        return
    while not done.is_set():
        try:
            result = subprocess.check_output([tool, "--query-gpu=index,name,memory.used", "--format=csv,noheader,nounits"],
                                             text=True, timeout=3, stderr=subprocess.DEVNULL)
            for line in result.strip().splitlines():
                index, name, used = line.split(", ")
                key = index + " " + name
                samples[key] = max(samples.get(key, 0), int(used))
        except (ValueError, OSError, subprocess.SubprocessError):
            return
        done.wait(0.2)


def summarize(values):
    if not values:
        return {"success": 0}
    return {"success": len(values), "mean_ms": round(statistics.mean(values), 1),
            "p95_ms": round(sorted(values)[math.ceil(0.95 * len(values)) - 1], 1)}


def benchmark(port, full, crops, rounds, seconds):
    backend = call(port)
    if backend.get("provider") not in ("ollama", "molmo2") or not backend.get("verification_lanes"):
        raise RuntimeError("Start the updated local bridge with a local model first.")
    model = backend["model"]
    static = [("F0 full image", full)]
    temporal = [(f"R{i+1} joint hand crop", frame) for i, frame in enumerate(crops)]
    a = "Is an object resting on a surface in F0?"
    b = "Can you see a hand manipulating an object in R1 through R4?"
    payload = {"static": pack(static, a), "temporal": pack(temporal, b),
               "combined": pack(temporal + static, a + " AND " + b)}
    def measure(lane):
        start = time.monotonic()
        response = call(port, payload[lane], None if lane == "combined" else lane, model)
        if response.get("status") != "completed":
            raise RuntimeError("No completed response")
        observation = json.loads(response["steps"][-1]["content"][0]["text"])
        if observation.get("status") not in ("yes", "no", "unknown"):
            raise RuntimeError("Invalid output status")
        return 1000 * (time.monotonic() - start)

    for lane in payload:
        measure(lane)
    report = {"provider": backend["provider"], "model": model, "rounds": rounds,
              "note": "Warm repeated inputs. GPU-wide sampled memory. Transport probe only, not task accuracy."}
    with futures.ThreadPoolExecutor(max_workers=2) as pool:
        for mode in (*payload, "parallel", "scheduled"):
            if mode == "scheduled" and not seconds:
                continue
            lanes = ["static", "temporal"] if mode in ("parallel", "scheduled") else [mode]
            done, peak = threading.Event(), {}
            sampler = threading.Thread(target=memory_samples, args=(done, peak), daemon=True)
            sampler.start()
            samples = {lane: [] for lane in lanes}
            elapsed = []
            begin = time.monotonic()
            try:
                if mode != "scheduled":
                    for _ in range(rounds):
                        start = time.monotonic()
                        pending = {lane: pool.submit(measure, lane) for lane in lanes}
                        for lane, job in pending.items():
                            samples[lane].append(job.result())
                        elapsed.append(1000 * (time.monotonic() - start))
                else:
                    def schedule(lane):
                        interval = 1 if lane == "static" else 2
                        due = begin
                        while due < begin + seconds:
                            time.sleep(max(0, due - time.monotonic()))
                            if time.monotonic() >= begin + seconds:
                                break
                            due = time.monotonic() + interval
                            samples[lane].append(measure(lane))
                    jobs = [pool.submit(schedule, lane) for lane in lanes]
                    for job in jobs:
                        job.result()
                duration = time.monotonic() - begin
            finally:
                done.set()
                sampler.join()
            report[mode] = {"lane_latency": {k: summarize(v) for k, v in samples.items()},
                            "peak_gpu_mib": peak, "elapsed_s_including_drain": round(duration, 2)}
            if elapsed:
                report[mode]["round"] = summarize(elapsed)
    return report


def jpeg(name):
    data = Path(name).read_bytes()
    if not data.startswith(b"\xff\xd8"):
        raise ValueError("All five inputs must be JPEG files.")
    return data


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--full", type=jpeg, required=True)
    parser.add_argument("--roi", nargs=4, type=jpeg, required=True)
    parser.add_argument("--port", type=int, default=8765)
    parser.add_argument("--rounds", type=int, default=5)
    parser.add_argument("--seconds", type=float, default=20)
    args = parser.parse_args()
    if args.rounds < 1 or not 0 <= args.seconds < float("inf"):
        parser.error("Use positive rounds and a nonnegative scheduled duration.")
    print(json.dumps(benchmark(args.port, args.full, args.roi, args.rounds, args.seconds), indent=2))
