import copy
import http.client
import json
import threading
import time
import unittest

from care_plan_server import SqliteStore, create_server, demo_plan

DEMO, ADMIN, PASSWORD = "demo-token-for-tests", "admin-token-for-tests", "made-up password 1"


class PairingTests(unittest.TestCase):
    def setUp(self):
        self.store = SqliteStore(":memory:")
        self.store.seed("james", demo_plan())
        self.server = self.make_server()
        self.thread = threading.Thread(target=self.server.serve_forever, kwargs={"poll_interval": 0.02}, daemon=True)
        self.thread.start()
        for email, name in (("lee@example.test", "Nurse Lee"), ("kim@example.test", "Nurse Kim")):
            self.ok("POST", "/api/admin/nurses", {"email": email, "name": name, "unit": "Burn Unit", "password": PASSWORD}, ADMIN)
        self.aisha = self.add_patient("Aisha Rahman", "lee@example.test")
        self.tom = self.add_patient("Tom Becker", "kim@example.test")
        self.lee = self.sign_in("lee@example.test")
        self.kim = self.sign_in("kim@example.test")

    def make_server(self, **extra):
        return create_server("127.0.0.1", 0, self.store, lambda items: {}, token=DEMO, admin_token=ADMIN, **extra)

    def tearDown(self):
        self.server.shutdown()
        self.server.server_close()
        self.thread.join(1)
        self.store.close()

    def call(self, method, path, body=None, token=None):
        conn = http.client.HTTPConnection("127.0.0.1", self.server.server_address[1], timeout=10)
        headers = {"Content-Type": "application/json"}
        if token:
            headers["Authorization"] = "Bearer " + token
        conn.request(method, path, body=None if body is None else json.dumps(body).encode(), headers=headers)
        res = conn.getresponse()
        raw = res.read()
        conn.close()
        return res.status, json.loads(raw) if raw else None

    def ok(self, *args):
        status, body = self.call(*args)
        self.assertEqual(status, 200, body)
        return body

    def status(self, *args):
        return self.call(*args)[0]

    def add_patient(self, name, nurse):
        plan = demo_plan()
        plan["procedure_title"] = name + " plan"
        return self.ok("POST", "/api/admin/patients", {"name": name, "note": "Week 1", "nurse_emails": [nurse], "plan": plan}, ADMIN)["id"]

    def sign_in(self, email, password=PASSWORD):
        return self.ok("POST", "/api/auth/nurse", {"email": email, "password": password})["token"]

    def pair(self, nurse, patient, current=None):
        start = self.ok("POST", "/api/pairing/headset", {"device_name": "Quest 3"}, current)
        self.ok("POST", f"/api/patients/{patient}/headset", {"code": start["code"]}, nurse)
        return start["secret"]

    def join(self, nurse, patient):
        invite = self.ok("POST", f"/api/patients/{patient}/invites", {}, nurse)
        return self.ok("POST", "/api/invites/accept", {"code": invite["code"], "device_name": "iPhone"})["token"]

    # -- no one reaches another patient -------------------------------------------------------------------

    def test_each_token_reaches_only_its_patients(self):
        headset, phone = self.pair(self.lee, self.aisha), self.join(self.lee, self.aisha)
        allowed = {
            DEMO: {"james"}, ADMIN: {"james", self.aisha, self.tom}, self.lee: {self.aisha}, self.kim: {self.tom},
            headset: {self.aisha}, phone: {self.aisha}, "made-up": set(), None: set(),
        }
        for token, patients in allowed.items():
            for patient in ("james", self.aisha, self.tom, "p_0000000000000000"):
                for path in ("", "/plan", "/plan/procedure"):
                    status = self.status("GET", f"/api/patients/{patient}{path}", None, token)
                    expected = 200 if patient in patients else 401 if token in ("made-up", None) else 404
                    self.assertEqual(status, expected, (token, patient, path))

    def test_devices_and_demo_cannot_change_or_manage(self):
        headset, phone = self.pair(self.lee, self.aisha), self.join(self.lee, self.aisha)
        plan = self.ok("GET", f"/api/patients/{self.aisha}/plan", None, self.lee)["plan"]
        for token in (headset, phone):
            self.assertEqual(self.status("PUT", f"/api/patients/{self.aisha}/plan", {"base_version": 1, "plan": plan}, token), 403)
            self.assertEqual(self.status("POST", f"/api/patients/{self.aisha}/invites", {}, token), 403)
            self.assertEqual(self.status("GET", f"/api/patients/{self.aisha}/devices", None, token), 403)
            self.assertEqual(self.status("GET", "/api/me/patients", None, token), 403)
        self.assertEqual(self.status("POST", "/api/patients/james/invites", {}, DEMO), 403)
        self.assertEqual(self.status("POST", "/api/patients/james/headset", {"code": "000000"}, DEMO), 403)
        for token in (DEMO, self.lee, headset):
            self.assertEqual(self.status("POST", "/api/admin/nurses", {}, token), 403)
        self.assertEqual(self.store.latest(self.aisha)["version"], 1)

    def test_nurse_cannot_touch_another_nurses_patient(self):
        for method, path, body in (("PUT", "plan", {"base_version": 1, "plan": demo_plan()}), ("POST", "invites", {}),
                                   ("GET", "devices", None), ("DELETE", "headset", None)):
            self.assertEqual(self.status(method, f"/api/patients/{self.tom}/{path}", body, self.lee), 404)
        start = self.ok("POST", "/api/pairing/headset", {})
        self.assertEqual(self.status("POST", f"/api/patients/{self.tom}/headset", {"code": start["code"]}, self.lee), 404)
        self.assertEqual(self.ok("GET", "/api/pairing/headset", None, start["secret"])["status"], "waiting")

    def test_demo_still_works_and_never_shows_in_a_nurse_list(self):
        james = self.ok("GET", "/api/patients/james/plan", None, DEMO)
        saved = self.ok("PUT", "/api/patients/james/plan", {"base_version": 1, "plan": james["plan"], "updated_by": "ai"}, DEMO)
        self.assertEqual((saved["version"], saved["updated_by"]), (2, "ai"))
        rows = self.ok("GET", "/api/me/patients", None, self.lee)
        self.assertEqual([p["name"] for p in rows["patients"]], ["Aisha Rahman"])
        self.assertEqual(rows["nurse"]["name"], "Nurse Lee")
        self.assertTrue(rows["patients"][0]["needs_review"])
        self.assertFalse(rows["patients"][0]["headset_paired"])

    def test_nurse_save_reaches_the_paired_headset(self):
        headset = self.pair(self.lee, self.aisha)
        plan = copy.deepcopy(self.ok("GET", f"/api/patients/{self.aisha}/plan", None, self.lee)["plan"])
        plan["steps"][1]["actions"][1]["instruction"] = "Slowly remove the old dressing."
        saved = self.ok("PUT", f"/api/patients/{self.aisha}/plan", {"base_version": 1, "plan": plan, "updated_by": "ai"}, self.lee)
        self.assertEqual(saved["updated_by"], "nurse")  # a nurse cannot pass as the AI
        self.assertEqual(self.ok("GET", f"/api/patients/{self.aisha}/plan", None, headset), saved)
        self.assertEqual(self.store.latest(self.tom)["version"], 1)

    # -- headset pairing ----------------------------------------------------------------------------------

    def test_pairing_flow(self):
        start = self.ok("POST", "/api/pairing/headset", {"device_name": "Quest 3"})
        self.assertRegex(start["code"], r"^\d{6}$")
        self.assertEqual(self.ok("GET", "/api/pairing/headset", None, start["secret"])["status"], "waiting")
        self.assertEqual(self.status("GET", f"/api/patients/{self.aisha}/plan", None, start["secret"]), 401)  # not yet
        spaced = start["code"][:3] + " " + start["code"][3:]
        devices = self.ok("POST", f"/api/patients/{self.aisha}/headset", {"code": spaced}, self.lee)
        self.assertEqual((devices["headset"]["name"], devices["headset"]["paired_by"]), ("Quest 3", "Nurse Lee"))
        status = self.ok("GET", "/api/pairing/headset", None, start["secret"])
        self.assertEqual((status["status"], status["patient"]["name"], status["patient"]["nurse_name"]), ("paired", "Aisha Rahman", "Nurse Lee"))
        self.assertEqual(self.status("POST", f"/api/patients/{self.aisha}/headset", {"code": start["code"]}, self.lee), 404)  # used once
        self.assertTrue(self.ok("GET", "/api/me/patients", None, self.lee)["patients"][0]["headset_paired"])

    def test_pairing_code_expires(self):
        start = self.ok("POST", "/api/pairing/headset", {})
        code, pairing = self.store.all_docs("pairings")[0]
        self.store.put_doc("pairings", code, dict(pairing, expires=time.time() - 1))
        self.assertEqual(self.ok("GET", "/api/pairing/headset", None, start["secret"])["status"], "expired")
        self.assertEqual(self.status("POST", f"/api/patients/{self.aisha}/headset", {"code": code}, self.lee), 404)
        self.assertEqual(self.ok("GET", "/api/pairing/headset", None, start["secret"])["status"], "expired")

    def test_unpair_ends_access(self):
        headset = self.pair(self.lee, self.aisha)
        self.assertIsNone(self.ok("DELETE", f"/api/patients/{self.aisha}/headset", None, self.lee)["headset"])
        self.assertEqual(self.status("GET", f"/api/patients/{self.aisha}/plan", None, headset), 401)
        self.assertEqual(self.ok("GET", "/api/pairing/headset", None, headset)["status"], "expired")

    def test_moving_a_headset_to_another_patient_ends_the_old_pairing(self):
        first = self.pair(self.lee, self.aisha)
        start = self.ok("POST", "/api/pairing/headset", {}, first)
        self.assertEqual(self.status("GET", f"/api/patients/{self.aisha}/plan", None, first), 200)  # until the nurse confirms
        self.ok("POST", f"/api/patients/{self.tom}/headset", {"code": start["code"]}, self.kim)
        self.assertEqual(self.status("GET", f"/api/patients/{self.aisha}/plan", None, first), 401)
        self.assertEqual(self.status("GET", f"/api/patients/{self.aisha}/plan", None, start["secret"]), 404)
        self.assertEqual(self.status("GET", f"/api/patients/{self.tom}/plan", None, start["secret"]), 200)

    def test_a_second_headset_replaces_the_first(self):
        first, second = self.pair(self.lee, self.aisha), self.pair(self.lee, self.aisha)
        self.assertEqual(self.status("GET", f"/api/patients/{self.aisha}/plan", None, first), 401)
        self.assertEqual(self.status("GET", f"/api/patients/{self.aisha}/plan", None, second), 200)

    def test_re_pairing_cannot_end_someone_elses_session(self):
        phone = self.join(self.lee, self.aisha)
        start = self.ok("POST", "/api/pairing/headset", {}, phone)
        self.ok("POST", f"/api/patients/{self.tom}/headset", {"code": start["code"]}, self.kim)
        self.assertEqual(self.status("GET", f"/api/patients/{self.aisha}/plan", None, phone), 200)

    def test_wrong_codes_are_limited(self):
        codes = [f"{n:06d}" for n in range(12)]
        statuses = [self.status("POST", f"/api/patients/{self.aisha}/headset", {"code": c}, self.lee) for c in codes]
        self.assertEqual((statuses[0], statuses[-1]), (404, 429))

    # -- patient phone ------------------------------------------------------------------------------------

    def test_invite_flow(self):
        invite = self.ok("POST", f"/api/patients/{self.aisha}/invites", {}, self.lee)
        code = invite["code"].lower().replace("-", " ")
        preview = self.ok("POST", "/api/invites/preview", {"code": code})
        self.assertEqual(preview, {"name": "Aisha Rahman", "procedure_title": "Aisha Rahman plan", "nurse_name": "Nurse Lee"})
        joined = self.ok("POST", "/api/invites/accept", {"code": code, "device_name": "iPhone"})
        self.assertEqual(joined["patient"]["id"], self.aisha)
        self.assertEqual(self.status("POST", "/api/invites/accept", {"code": code}), 404)  # used once
        phones = self.ok("GET", f"/api/patients/{self.aisha}/devices", None, self.lee)["phones"]
        self.assertEqual([p["name"] for p in phones], ["iPhone"])
        self.assertEqual(self.ok("DELETE", f"/api/patients/{self.aisha}/devices/{phones[0]['id']}", None, self.lee)["phones"], [])
        self.assertEqual(self.status("GET", f"/api/patients/{self.aisha}/plan", None, joined["token"]), 401)

    def test_only_the_newest_invite_works(self):
        first = self.ok("POST", f"/api/patients/{self.aisha}/invites", {}, self.lee)["code"]
        second = self.ok("POST", f"/api/patients/{self.aisha}/invites", {}, self.lee)["code"]
        self.assertEqual(self.status("POST", "/api/invites/preview", {"code": first}), 404)
        self.assertEqual(self.status("POST", "/api/invites/preview", {"code": second}), 200)

    def test_invite_expires_and_guessing_is_limited(self):
        code = self.ok("POST", f"/api/patients/{self.aisha}/invites", {}, self.lee)["code"]
        key, invite = self.store.all_docs("invites")[0]
        self.store.put_doc("invites", key, dict(invite, expires=time.time() - 1))
        self.assertEqual(self.status("POST", "/api/invites/accept", {"code": code}), 404)
        statuses = [self.status("POST", "/api/invites/preview", {"code": f"AAAA{n:04d}"}) for n in range(25)]
        self.assertEqual((statuses[0], statuses[-1]), (404, 429))

    def test_leaving_a_patient(self):
        phone = self.join(self.lee, self.aisha)
        self.ok("POST", "/api/auth/sign-out", {}, phone)
        self.assertEqual(self.status("GET", f"/api/patients/{self.aisha}/plan", None, phone), 401)

    # -- nurse invites ------------------------------------------------------------------------------------

    def invite_nurse(self, email="new@example.test", name="Nurse New"):
        return self.ok("POST", "/api/admin/nurse-invites", {"email": email, "name": name, "unit": "Burn Unit"}, ADMIN)["code"]

    def test_nurse_invite_flow(self):
        code = self.invite_nurse()
        self.assertEqual(self.ok("POST", "/api/nurse-invites/preview", {"code": code.lower().replace("-", " ")}),
                         {"email": "new@example.test", "name": "Nurse New", "unit": "Burn Unit"})
        self.assertEqual(self.status("POST", "/api/nurse-invites/accept", {"code": code, "password": "short"}), 400)  # not used up
        joined = self.ok("POST", "/api/nurse-invites/accept", {"code": code, "password": "a made-up one 2"})
        self.assertEqual(joined["nurse"]["name"], "Nurse New")
        self.assertEqual(self.ok("GET", "/api/me/patients", None, joined["token"])["patients"], [])  # sees no one yet
        self.sign_in("new@example.test", "a made-up one 2")
        self.assertEqual(self.status("POST", "/api/nurse-invites/accept", {"code": code, "password": "a made-up one 3"}), 404)  # used once

    def test_nobody_registers_without_an_invite(self):
        body = {"email": "x@example.test", "name": "X", "unit": ""}
        for token, expected in ((None, 401), (DEMO, 403), (self.lee, 403)):
            self.assertEqual(self.status("POST", "/api/admin/nurse-invites", body, token), expected)
        self.assertEqual(self.status("POST", "/api/nurse-invites/accept", {"code": "AAAAA-22222", "password": "a made-up one 2"}), 404)
        self.assertEqual(self.status("POST", "/api/auth/nurse", {"email": "x@example.test", "password": "a made-up one 2"}), 401)
        self.assertEqual(len(self.store.all_docs("nurses")), 2)

    def test_invites_of_one_kind_do_not_work_as_the_other(self):
        nurse_code = self.invite_nurse()
        phone_code = self.ok("POST", f"/api/patients/{self.aisha}/invites", {}, self.lee)["code"]
        self.assertEqual(self.status("POST", "/api/invites/accept", {"code": nurse_code}), 404)
        self.assertEqual(self.status("POST", "/api/nurse-invites/preview", {"code": phone_code}), 404)

    def test_nurse_invite_expires_and_newest_wins(self):
        first, second = self.invite_nurse(), self.invite_nurse()
        self.assertEqual(self.status("POST", "/api/nurse-invites/preview", {"code": first}), 404)
        key, invite = self.store.all_docs("nurse_invites")[0]
        self.assertNotIn(second.replace("-", ""), key + json.dumps(invite))  # the code itself is not stored
        self.store.put_doc("nurse_invites", key, dict(invite, expires=time.time() - 1))
        self.assertEqual(self.status("POST", "/api/nurse-invites/accept", {"code": second, "password": "a made-up one 2"}), 404)

    def test_invite_for_an_existing_nurse_resets_the_password(self):
        code = self.invite_nurse("lee@example.test", "Nurse Lee")
        self.assertEqual(self.status("GET", "/api/me/patients", None, self.lee), 200)  # nothing changes until it is used
        joined = self.ok("POST", "/api/nurse-invites/accept", {"code": code, "password": "a made-up one 2"})
        self.assertEqual(self.status("GET", "/api/me/patients", None, self.lee), 401)
        self.assertEqual(self.status("POST", "/api/auth/nurse", {"email": "lee@example.test", "password": PASSWORD}), 401)
        self.assertEqual([p["name"] for p in self.ok("GET", "/api/me/patients", None, joined["token"])["patients"]], ["Aisha Rahman"])

    # -- nurses -------------------------------------------------------------------------------------------

    def test_sign_in_limits_and_sign_out(self):
        self.assertEqual(self.status("POST", "/api/auth/nurse", {"email": "nobody@example.test", "password": "x"}), 401)
        statuses = [self.status("POST", "/api/auth/nurse", {"email": "lee@example.test", "password": "wrong"}) for _ in range(6)]
        self.assertEqual(statuses, [401] * 5 + [429])
        self.assertEqual(self.status("GET", "/api/me/patients", None, self.lee), 200)  # an open session is not affected
        self.ok("POST", "/api/auth/sign-out", {}, self.lee)
        self.assertEqual(self.status("GET", "/api/me/patients", None, self.lee), 401)

    def test_new_password_signs_out_old_sessions(self):
        self.ok("POST", "/api/admin/nurses", {"email": "LEE@example.test", "name": "Nurse Lee", "unit": "", "password": "another made-up one"}, ADMIN)
        self.assertEqual(self.status("GET", "/api/me/patients", None, self.lee), 401)
        token = self.sign_in("lee@example.test", "another made-up one")
        self.assertEqual(len(self.ok("GET", "/api/me/patients", None, token)["patients"]), 1)  # same account, same patients

    def test_session_expires(self):
        for session_id, s in self.store.query("sessions", "kind", "nurse"):
            self.store.put_doc("sessions", session_id, dict(s, expires=time.time() - 1))
        self.assertEqual(self.status("GET", "/api/me/patients", None, self.lee), 401)

    def test_secrets_are_not_stored(self):
        headset, phone = self.pair(self.lee, self.aisha), self.join(self.lee, self.aisha)
        stored = json.dumps([self.store.all_docs(c) for c in ("nurses", "sessions", "pairings", "invites", "profiles")])
        for secret in (PASSWORD, self.lee, headset, phone, DEMO, ADMIN):
            self.assertNotIn(secret, stored)

    def test_bad_admin_input(self):
        self.assertEqual(self.status("POST", "/api/admin/nurses", {"email": "x@example.test", "name": "X", "password": "short"}, ADMIN), 400)
        bad = {"name": "X", "nurse_emails": ["lee@example.test"], "plan": {"schema_version": "nope"}}
        self.assertEqual(self.status("POST", "/api/admin/patients", bad, ADMIN), 422)
        self.assertEqual(len(self.store.all_docs("profiles")), 2)
        self.assertEqual(self.status("POST", "/api/auth/nurse", {"email": 5, "password": []}), 400)
        self.assertEqual(self.status("PUT", f"/api/patients/{self.aisha}/plan", {"base_version": True, "plan": {}}, self.lee), 400)


class LocalTests(unittest.TestCase):
    def test_without_tokens_only_the_demo_is_open(self):
        store = SqliteStore(":memory:")
        store.seed("james", demo_plan())
        store.seed("p_private", demo_plan())
        server = create_server("127.0.0.1", 0, store, lambda items: {})
        thread = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.02}, daemon=True)
        thread.start()
        try:
            for patient, expected in (("james", 200), ("p_private", 404)):
                conn = http.client.HTTPConnection("127.0.0.1", server.server_address[1], timeout=5)
                conn.request("GET", f"/api/patients/{patient}/plan")
                self.assertEqual(conn.getresponse().status, expected)
                conn.close()
            conn = http.client.HTTPConnection("127.0.0.1", server.server_address[1], timeout=5)
            conn.request("POST", "/api/admin/nurses", body=b"{}")
            self.assertEqual(conn.getresponse().status, 403)
            conn.close()
        finally:
            server.shutdown()
            server.server_close()
            thread.join(1)
            store.close()


if __name__ == "__main__":
    unittest.main()
