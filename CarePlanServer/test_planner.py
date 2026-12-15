import array
import io
import json
import math
import random
import unittest
import wave

import planner
import sync_prompts
from care_plan_server import PlanError, validate_plan
from recordings import has_speech
from test_accounts import ADMIN, DEMO, PairingTests

WORDS = "Wash your hands. Put on gloves. Cover the cut with a pad. Call me if it gets red."


def requirement(rid, condition, quote):
    return {"requirement_id": rid, "condition": condition, "source": "explicit_instruction", "source_reference": quote,
            "requires_expert_review": False, "vqa_question": condition.rstrip(".") + "?", "error_assistance": draft_assistance()}


def draft_assistance():
    return {"error": "", "correction": "", "recovery_type": "human_confirmation", "source_reference": ""}


def action(aid, quote, materials=(), only_if=""):
    return {"action_id": aid, "instruction": quote, "original_text": quote,
            "applicability_condition": only_if, "actor": ["user"], "tools": [], "materials": list(materials), "contact_media": [], "targets": [],
            "associated_constraints": []}


def graph():
    return {"procedure_title": "Wound care", "instruction": WORDS, "context_notes": [], "review_notes": [], "steps": [
        {"step_id": "S1", "step_name": "Preparation", "step_description": "",
         "actions": [action("A1", "Wash your hands."), action("A2", "Put on gloves.", ["gloves"])]},
        {"step_id": "S2", "step_name": "Cover", "step_description": "", "actions": [action("A3", "Cover the cut with a pad.", ["pad", "Gloves"])]},
        {"step_id": "S3", "step_name": "Conditional notification", "step_description": "", "actions": [action("A4", "Call me if it gets red.", only_if="it gets red")]}]}


def local(aid):
    post = {"A2": [requirement("R1", "Gloves are worn on the hands.", "Put on gloves")],
            "A3": [requirement("R1", "A pad covers the cut.", "Cover the cut with a pad")]}.get(aid, [])
    manual = {"A1": ("Confirm that you washed your hands.", "Wash your hands"),
              "A3": ("Confirm that you used the pad.", "with a pad"),
              "A4": ("Confirm that you made the call.", "Call me")}.get(aid)
    rules = [{"description": "The pad is placed away from the cut.", "source": "explicit_instruction",
              "source_reference": "Cover the cut with a pad", "vqa_question": "Is the pad being placed away from the cut?",
              "error_assistance": draft_assistance()}] if aid == "A3" else []
    return {"action_updates": [{"action_id": aid, "pre": {"applies_if": "it gets red" if aid == "A4" else "", "readiness_checks": []},
                                "post": post, "execution_rules": rules,
                                "manual_confirmations": [{"description": manual[0], "source": "explicit_instruction",
                                                          "source_reference": manual[1]}] if manual else [], "review_notes": []}],
            "review_notes": []}


class FakeModel:
    """Answers like Gemini. `spoil` maps the graph or an Action to initial rejected answers."""

    def __init__(self, transcript=WORDS, spoil=None):
        self.transcript, self.spoil, self.calls = transcript, {k: list(v) for k, v in (spoil or {}).items()}, []

    def __call__(self, system, parts, schema):
        if parts[0]["type"] == "audio":
            self.calls.append(("audio", parts[0]["mime_type"]))
            return json.dumps({"speech_present": bool(self.transcript), "transcript": self.transcript, "title": "Wound care"})
        request = json.loads(parts[0]["text"])
        stage = request.get("requested_action_id", "graph")
        self.calls.append((stage, request))
        if self.spoil.get(stage):
            answer = self.spoil[stage].pop(0)
            return answer if isinstance(answer, str) else json.dumps(answer)
        return json.dumps(graph() if stage == "graph" else local(stage))


def make(model):
    return planner.make_plan(model, WORDS, "Wound care", validate_plan)


class PlannerTests(unittest.TestCase):
    def test_prompts_match_the_unity_source(self):
        if not sync_prompts.SOURCE.exists():
            self.skipTest("Unity project not here")
        for name, text in sync_prompts.from_csharp().items():
            self.assertEqual(planner.prompt(name), text, name + " differs: run sync_prompts.py")

    def test_plan_passes_the_headset_rules(self):
        model = FakeModel()
        plan = make(model)
        validate_plan(plan)
        actions = {a["action_id"]: a for s in plan["steps"] for a in s["actions"]}
        self.assertTrue(plan["linear_execution"])
        self.assertEqual(list(actions), ["A1", "A2", "A3", "A4"])
        self.assertTrue(all(not a["dependencies"] and not a["conditional_dependencies"] for a in actions.values()))
        self.assertEqual(plan["procedure_error_criteria"], [])
        self.assertCountEqual([stage for stage, _ in model.calls], ["graph", "A1", "A2", "A3", "A4"])
        self.assertEqual(next(request["task_graph"] for stage, request in model.calls if stage == "A3"), graph())
        self.assertEqual(actions["A3"]["postconditions"][0]["requirement_id"], "A3_R1")  # local ids get the Action's prefix
        self.assertTrue(actions["A1"]["manual_completion_required"])
        self.assertFalse(actions["A3"]["manual_completion_required"])
        self.assertEqual([row["mode"] for row in actions["A3"]["process_reviews"]], ["violation_only", "manual_confirmation"])
        self.assertEqual(actions["A3"]["process_reviews"][1]["vqa_question"], "")
        self.assertEqual(actions["A4"]["applicability_condition"], "it gets red")
        self.assertEqual([s["displayName"] for s in plan["supplies"]], ["Gloves", "Pad"])
        self.assertEqual((plan["instruction"], plan["task_goal"]), (WORDS, "Wound care"))

    def test_rejected_answers_are_corrected(self):
        changed = dict(graph(), instruction="Something else.")
        misquoted = local("A3")
        misquoted["action_updates"][0]["post"][0]["source_reference"] = "a quote nobody said"
        model = FakeModel(spoil={"graph": [changed, "not json"], "A3": [misquoted, local("A2")]})
        validate_plan(make(model))
        retries = [r for stage, r in model.calls if stage in ("graph", "A3") and "review_feedback" in r]
        self.assertEqual(len(retries), 4)
        self.assertIn("changed the original instruction", retries[0]["review_feedback"][0])

    def test_gives_up_after_three_tries(self):
        bad = dict(graph(), instruction="Something else.")
        with self.assertRaises(planner.PlannerError):
            make(FakeModel(spoil={"graph": [bad] * 3}))

    def test_model_cannot_pass_as_a_nurse_or_expert(self):
        for source in ("author_edit", "expert_prior"):
            for group in ("post", "execution_rules"):
                with self.subTest(source=source, group=group):
                    bad = local("A3")
                    bad["action_updates"][0][group][0]["source"] = source
                    with self.assertRaises(planner.PlannerError):
                        make(FakeModel(spoil={"A3": [bad] * 3}))

    def test_retries_a_changed_trigger_or_absent_manual_confirmation(self):
        changed_trigger, empty_manual = local("A4"), local("A4")
        changed_trigger["action_updates"][0]["pre"]["applies_if"] = ""
        empty_manual["action_updates"][0]["manual_confirmations"] = []
        model = FakeModel(spoil={"A4": [changed_trigger, empty_manual]})
        validate_plan(make(model))
        feedback = [req["review_feedback"][0] for stage, req in model.calls if stage == "A4" and "review_feedback" in req]
        self.assertIn("pre.applies_if", feedback[0])
        self.assertIn("needs a manual confirmation", feedback[1])

    def test_graph_without_checks_is_not_a_finished_plan(self):
        plan = dict(graph(), schema_version="action_requirements_v1", task_goal="", procedure_error_criteria=[])
        validate_plan(plan, False)
        with self.assertRaises(PlanError):
            validate_plan(plan)


def sound(seconds=2.0, rate=16000, voice=6000, noise=0):
    """Bursts like syllables (voice) over steady noise."""
    rng = random.Random(1)
    return array.array("h", [int((voice * math.sin(i * 0.12) if (i // (rate // 5)) % 2 else 0) + rng.uniform(-noise, noise))
                             for i in range(int(seconds * rate))])


def wav(seconds=2.0, rate=16000, channels=1, voice=6000, noise=0):
    out = io.BytesIO()
    with wave.open(out, "wb") as w:
        w.setnchannels(channels)
        w.setsampwidth(2)
        w.setframerate(rate)
        w.writeframes(sound(seconds * channels, rate, voice, noise).tobytes())
    return out.getvalue()


class SpeechTests(unittest.TestCase):
    def test_speech_is_told_from_silence_and_noise(self):
        for expected, samples in ((True, sound()), (True, sound(noise=400)), (True, sound(voice=1200, noise=150)), (False, sound(voice=0)),
                                  (False, sound(voice=0, noise=5000)), (False, sound(0.2)), (False, array.array("h"))):
            self.assertEqual(has_speech(samples), expected)


class RecordingTests(PairingTests):
    """The whole server with a fake model. Inherits the pairing tests, so those also run with recordings on."""

    def setUp(self):
        self.model = FakeModel()
        super().setUp()

    def make_server(self):
        return super().make_server(complete=lambda *a: self.model(*a))

    def transcribe(self, token, patient, data=None):
        import http.client
        conn = http.client.HTTPConnection("127.0.0.1", self.server.server_address[1], timeout=10)
        conn.request("POST", f"/api/patients/{patient}/transcribe", body=wav() if data is None else data,
                     headers={"Content-Type": "audio/wav", "Authorization": "Bearer " + token})
        res = conn.getresponse()
        status, body = res.status, json.loads(res.read())
        conn.close()
        return status, body

    def record(self, token, patient):
        status, heard = self.transcribe(token, patient)
        self.assertEqual(status, 200, heard)
        return self.ok("POST", f"/api/patients/{patient}/drafts", heard, token)

    def test_recording_becomes_a_draft_and_then_the_plan(self):
        headset = self.pair(self.lee, self.aisha)
        before = self.ok("GET", f"/api/patients/{self.aisha}/plan", None, self.lee)
        made = self.record(headset, self.aisha)
        self.assertEqual((made["steps"], made["actions"]), (3, 4))
        self.assertEqual(self.ok("GET", f"/api/patients/{self.aisha}/plan", None, headset), before)  # the plan in use did not change
        self.assertTrue(self.ok("GET", "/api/me/patients", None, self.lee)["patients"][0]["has_draft"])
        draft = self.ok("GET", f"/api/patients/{self.aisha}/draft", None, self.lee)["draft"]
        self.assertEqual([s["itemId"] for s in draft["plan"]["supplies"]], ["gloves", "pad"])
        self.assertEqual((draft["id"], draft["transcript"], draft["recorded_with"]), (made["id"], WORDS, "Quest 3"))
        violation, manual = draft["plan"]["steps"][1]["actions"][0]["process_reviews"]
        self.assertEqual(violation["mode"], "violation_only")
        self.assertFalse(violation.get("reviewed", False))
        self.assertEqual(manual["mode"], "manual_confirmation")
        saved = self.ok("POST", f"/api/patients/{self.aisha}/draft/accept", {"id": made["id"], "base_version": 1}, self.lee)
        self.assertEqual((saved["version"], saved["updated_by"], saved["plan"]["instruction"]), (2, "nurse", WORDS))
        self.assertTrue(saved["plan"]["linear_execution"])
        self.assertEqual(saved["plan"]["steps"][1]["actions"][0]["process_reviews"], [dict(violation, reviewed=True), manual])
        self.assertEqual([s["itemId"] for s in saved["plan"]["supplies"]], ["gloves", "pad"])
        self.assertTrue(saved["plan"]["steps"][2]["actions"][0].get("notify_nurse") is None)  # "Call me" names no nurse
        self.assertEqual(self.ok("GET", f"/api/patients/{self.aisha}/plan", None, headset), saved)
        self.assertIsNone(self.ok("GET", f"/api/patients/{self.aisha}/draft", None, self.lee)["draft"])
        self.assertEqual(self.store.latest(self.tom)["version"], 1)

        edited_plan = saved["plan"]
        reviews = edited_plan["steps"][1]["actions"][0]["process_reviews"]
        edited = reviews[0]
        edited.update(description="The pad is placed beside the cut.", reviewed=False, vqa_reviewed=False)
        custom = {"mode": "violation_only", "description": "The pad touches the work surface during transfer.",
                  "source": "author_edit", "source_reference": "The pad touches the work surface during transfer.", "reviewed": False}
        reviews.append(custom)
        path = f"/api/patients/{self.aisha}/plan"
        republished = self.ok("PUT", path, {"base_version": saved["version"], "plan": edited_plan}, self.lee)
        self.assertEqual(republished["version"], 3)
        self.assertEqual(republished["plan"]["steps"][1]["actions"][0]["process_reviews"],
                         [dict(edited, reviewed=True), manual, dict(custom, reviewed=True)])
        self.assertEqual(self.ok("GET", path, None, headset), republished)

    def test_only_the_nurse_decides_about_a_draft(self):
        headset, phone = self.pair(self.lee, self.aisha), self.join(self.lee, self.aisha)
        made = self.record(headset, self.aisha)
        for token, expected in ((headset, 403), (phone, 403), (self.kim, 404), (DEMO, 404), (ADMIN, 403)):
            self.assertEqual(self.status("GET", f"/api/patients/{self.aisha}/draft", None, token), expected)
            self.assertEqual(self.status("POST", f"/api/patients/{self.aisha}/draft/accept", {"id": made["id"], "base_version": 1}, token), expected)
            self.assertEqual(self.status("DELETE", f"/api/patients/{self.aisha}/draft/{made['id']}", None, token), expected)
        self.assertEqual(self.store.latest(self.aisha)["version"], 1)
        self.ok("DELETE", f"/api/patients/{self.aisha}/draft/{made['id']}", None, self.lee)
        self.assertEqual(self.status("POST", f"/api/patients/{self.aisha}/draft/accept", {"id": made["id"], "base_version": 1}, self.lee), 409)

    def test_who_may_record(self):
        headset, phone = self.pair(self.lee, self.aisha), self.join(self.lee, self.aisha)
        for token, patient, expected in ((phone, self.aisha, 403), (headset, self.tom, 404), (self.lee, self.tom, 404), (DEMO, "james", 403),
                                         (ADMIN, self.aisha, 403), ("made-up", self.aisha, 401)):
            self.assertEqual(self.transcribe(token, patient)[0], expected)
            self.assertEqual(self.status("POST", f"/api/patients/{patient}/drafts", {"transcript": WORDS}, token), expected)
        self.assertEqual(self.model.calls, [])  # nobody else can spend money
        self.assertEqual(self.transcribe(self.lee, self.aisha)[0], 200)

    def test_a_newer_recording_replaces_the_draft_and_stale_answers_fail(self):
        headset = self.pair(self.lee, self.aisha)
        first, second = self.record(headset, self.aisha), self.record(headset, self.aisha)
        accept = f"/api/patients/{self.aisha}/draft/accept"
        self.assertEqual(self.status("POST", accept, {"id": first["id"], "base_version": 1}, self.lee), 409)
        self.assertEqual(self.status("POST", accept, {"id": second["id"], "base_version": 0}, self.lee), 409)  # the plan changed meanwhile
        draft = self.ok("GET", f"/api/patients/{self.aisha}/draft", None, self.lee)["draft"]
        self.assertEqual(draft["id"], second["id"])
        self.assertFalse(draft["plan"]["steps"][1]["actions"][0]["process_reviews"][0].get("reviewed", False))
        self.ok("POST", accept, {"id": second["id"], "base_version": 1}, self.lee)

    def test_bad_audio_and_silence(self):
        headset = self.pair(self.lee, self.aisha)
        for data in (b"not audio", wav(0.2), wav(2, rate=8000), wav(2, channels=2), wav(305.05)):
            self.assertIn(self.transcribe(headset, self.aisha, data)[0], (400, 413))
        self.assertEqual(self.model.calls, [])
        for data in (wav(voice=0), wav(voice=0, noise=3000), wav(voice=40, noise=20)):  # silence, a steady hum, barely a whisper
            self.assertEqual(self.transcribe(headset, self.aisha, data)[0], 422)
        self.assertEqual(self.model.calls, [])  # the model invents words on silence, so it must not be asked
        self.model.transcript = ""
        self.assertEqual(self.transcribe(headset, self.aisha)[0], 422)

    def test_model_failure_keeps_everything(self):
        headset = self.pair(self.lee, self.aisha)
        self.model.spoil = {"graph": ["not json"] * 3}
        status, body = self.call("POST", f"/api/patients/{self.aisha}/drafts", {"transcript": WORDS}, headset)
        self.assertEqual(status, 502)
        self.assertNotIn("json", body["error"].lower())
        self.assertIsNone(self.ok("GET", f"/api/patients/{self.aisha}/draft", None, self.lee)["draft"])

    def test_recordings_are_limited(self):
        headset = self.pair(self.lee, self.aisha)
        statuses = [self.status("POST", f"/api/patients/{self.aisha}/drafts", {"transcript": WORDS}, headset) for _ in range(7)]
        self.assertEqual(statuses, [200] * 6 + [429])


if __name__ == "__main__":
    unittest.main()
