# Item Detection Model Switch: Speed Report

**Date:** 2026-12-09 · **Device:** Quest 3 (V3 app, USB to PC bridge) · **Case:** James, Burn Dressing Change

## Change

Item detection (supply check, per-action item finding) moved from local **Qwen3-VL 4B** to **Gemini 3.1 Flash-Lite**.
The periodic correction checks remain on local Qwen3-VL 4B. The PC bridge now routes each request by an explicit
per-request provider header, so the two run side by side without switching the bridge.

## Results (bridge-side latency per request)

| Task | Model | n | Avg | Min | Max |
|---|---|---|---|---|---|
| Item detection, before | Qwen3-VL 4B (local) | 2 | **6.04 s** | 5.77 s | 6.30 s |
| Item detection, after | Gemini 3.1 Flash-Lite | 6 | **1.78 s** | 1.30 s | 2.06 s |
| Correction check (unchanged) | Qwen3-VL 4B (local) | 46 | 2.95 s | 2.66 s | 3.96 s |

- **Item detection is about 3.4× faster** (6.0 s → 1.8 s per request).
- Qwen's time is dominated by output generation (avg 2.08 s of 2.95 s for a check; 4.9–5.2 s for detection),
  since detection returns boxes, labels and a guidance line. Image/prompt reading takes about 0.65 s.
- Correction checks run back to back: interval is set to 1 s, but a tick is skipped while a check is in flight,
  so the effective rate is one check every ~3 s.
- Side-by-side on the same test image (simple object list): Gemini 1.5 s vs Qwen 2.4 s; Gemini also ignored
  UI elements that Qwen listed as objects.

## Caveats

- Times are measured at the PC bridge; camera capture and USB transfer on the headset are not included.
- The "before" detection sample is small (n = 2) and identified from the request sequence (a long request at
  each new action, followed by ~3 s checks), not from a provider label.
- Gemini requests send one camera frame to Google, as in the earlier caregiver flow. Correction checks stay local.

## Open issue (not speed)

Qwen sometimes lists the same check twice in one answer; the app rejects the whole answer and retries every ~3 s,
which can stall an action. A fix (merge duplicates, treat disagreement as unknown) is proposed but not applied.
