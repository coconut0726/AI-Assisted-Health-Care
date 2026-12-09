"""A nurse's recording on a paired headset becomes a draft plan. The plan in use changes only when the nurse accepts the draft.

Audio goes to Gemini for the words and is not kept; the draft keeps the words the nurse confirmed. One draft per patient,
the newest. Standard library only.
"""
import array
import io
import json
import sys
import secrets
import threading
import wave

import planner
from accounts import DEMO_PATIENT, ApiError, RateLimiter, text

MAX_SECONDS = 305                                    # the headset stops at 5 minutes
SAMPLE_RATE = 16000
MAX_AUDIO_BYTES = MAX_SECONDS * SAMPLE_RATE * 2 + 4096
MAX_TRANSCRIPT = 8000


def has_speech(samples, rate=SAMPLE_RATE):
    """Whether there is sound that rises and falls like speech. On silence or steady noise the model invents sentences,
    so such a recording must never reach it."""
    if sys.byteorder == "big":
        samples.byteswap()
    frame, step = rate * 30 // 1000, 4  # 30 ms frames; every 4th sample is enough for loudness
    levels = []
    for start in range(0, len(samples) - frame + 1, frame):
        part = samples[start:start + frame:step]
        levels.append((sum(x * x for x in part) / len(part)) ** 0.5)
    if not levels:
        return False
    quiet = sorted(levels)[len(levels) // 10]
    loud = max(250.0, quiet * 3)  # 250 of 32768 is about -42 dBFS
    return sum(level > loud for level in levels) * 0.03 >= 0.5


class Recordings:
    def __init__(self, store, accounts, complete, validate, prepare, now_iso):
        self.store, self.accounts, self.complete, self.now_iso = store, accounts, complete, now_iso
        self.validate, self.prepare = validate, prepare
        # Each recording costs money, so a device cannot loop.
        self.transcribe_limit = RateLimiter(12, 3600)
        self.draft_limit = RateLimiter(6, 3600)
        self.running = threading.BoundedSemaphore(2)

    def _require_recorder(self, who, patient_id):
        self.accounts.require_read(who, patient_id)
        if patient_id == DEMO_PATIENT or not (who["kind"] == "nurse" or who["kind"] == "device" and who["type"] == "headset"):
            raise ApiError(403, "Only a paired headset or the patient's nurse can record an instruction")
        if self.complete is None:
            raise ApiError(503, "The AI is not set up on this server")

    def _run(self, work):
        if not self.running.acquire(blocking=False):
            raise ApiError(429, "The AI is busy with another recording. Try again in a minute.")
        try:
            return work()
        except (planner.PlannerError, OSError) as exc:
            # The reason can hold model output, so it goes to the caller only as a plain sentence.
            print("Recording failed: " + type(exc).__name__, flush=True)
            raise ApiError(502, "The AI could not turn this into a plan. Try again, or say the steps more plainly.") from exc
        finally:
            self.running.release()

    def transcribe(self, who, patient_id, read_audio):
        self._require_recorder(who, patient_id)
        wav = read_audio(MAX_AUDIO_BYTES)
        try:
            with wave.open(io.BytesIO(wav)) as w:
                ok = w.getnchannels() == 1 and w.getsampwidth() == 2 and w.getframerate() == SAMPLE_RATE and w.getcomptype() == "NONE"
                seconds = w.getnframes() / SAMPLE_RATE
                samples = array.array("h", w.readframes(w.getnframes())) if ok else array.array("h")
        except (wave.Error, EOFError, ValueError):
            ok, seconds = False, 0
        if not ok or not 1 <= seconds <= MAX_SECONDS:
            raise ApiError(400, "Expected 1 to 300 seconds of 16 kHz mono 16-bit WAV audio")
        no_words = ApiError(422, "I could not hear any words. Move closer and record again.")
        if not has_speech(samples):
            raise no_words
        self.transcribe_limit.hit(who["session_id"])
        transcript, title = self._run(lambda: planner.transcribe(self.complete, wav))
        if not transcript:
            raise no_words
        return {"transcript": transcript[:MAX_TRANSCRIPT], "title": title[:80]}

    def create_draft(self, who, patient_id, body):
        self._require_recorder(who, patient_id)
        transcript = text(body, "transcript", MAX_TRANSCRIPT)
        title = text(body, "title", 80, required=False) or "Care instruction"
        self.draft_limit.hit(who["session_id"])
        plan = self.prepare(self._run(lambda: planner.make_plan(self.complete, transcript, title, self.validate)))
        draft = {"id": secrets.token_hex(8), "patient_id": patient_id, "created_at": self.now_iso(), "transcript": transcript,
                 "recorded_with": who.get("name", "Phone"), "plan_json": json.dumps(plan, ensure_ascii=False)}
        self.store.put_doc("drafts", patient_id, draft)
        return self.describe(draft)

    @staticmethod
    def describe(draft, with_plan=False):
        plan = json.loads(draft["plan_json"])
        result = {"id": draft["id"], "created_at": draft["created_at"], "procedure_title": plan["procedure_title"],
                  "steps": len(plan["steps"]), "actions": sum(len(s["actions"]) for s in plan["steps"])}
        if with_plan:
            result.update(plan=plan, transcript=draft["transcript"], recorded_with=draft["recorded_with"])
        return result

    def get_draft(self, who, patient_id):
        self.accounts.require_nurse(who, patient_id)
        draft = self.store.get_doc("drafts", patient_id)
        return {"draft": self.describe(draft, True) if draft else None}

    def _draft(self, patient_id, draft_id):
        draft = self.store.get_doc("drafts", patient_id)
        if draft is None or draft["id"] != draft_id:
            raise ApiError(409, "This recording was replaced or already handled. Reload and try again.")
        return draft

    def accept_draft(self, who, patient_id, body, save):
        """save(base_version, plan) -> (status, payload), as for a normal save by this nurse."""
        self.accounts.require_nurse(who, patient_id)
        draft = self._draft(patient_id, body.get("id"))
        base_version = body.get("base_version")
        if not isinstance(base_version, int) or isinstance(base_version, bool):
            raise ApiError(400, "Expected {id, base_version}")
        status, payload = save(base_version, json.loads(draft["plan_json"]))
        if status == 200:
            self._remove(patient_id, draft["id"])
        return status, payload

    def discard_draft(self, who, patient_id, draft_id):
        self.accounts.require_nurse(who, patient_id)
        self._draft(patient_id, draft_id)
        self._remove(patient_id, draft_id)
        return {"draft": None}

    def _remove(self, patient_id, draft_id):
        draft = self.store.get_doc("drafts", patient_id)
        if draft and draft["id"] == draft_id:  # a newer recording stays
            self.store.delete_doc("drafts", patient_id)
