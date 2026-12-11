"""Who may see which patient: nurse accounts, paired devices, pairing codes and invites.

Every request carries one bearer token. What the token may do is decided here, never by ids the client sends:

    demo    CARE_PLAN_TOKEN, shipped inside demo builds. Only the demo patient.
    admin   CARE_PLAN_ADMIN_TOKEN, used by manage.py and the Unity publisher on the PC. Never put it in an app build.
    nurse   signed in with email and password. Assigned patients only.
    device  a paired headset or a joined patient phone. One patient, read-only.

Only hashes of tokens and passwords are stored. Pairing and invite codes work once. Standard library only.
"""
import hashlib
import hmac
import re
import secrets
import threading
import time

DEMO_PATIENT = "james"
PAIRING_SECONDS = 5 * 60
INVITE_SECONDS = 24 * 3600
NURSE_INVITE_SECONDS = 7 * 24 * 3600
NURSE_SESSION_SECONDS = 30 * 24 * 3600
INVITE_ALPHABET = "23456789ABCDEFGHJKMNPQRSTUVWXYZ"  # no 0/O, 1/I/L
SCRYPT = {"n": 2 ** 14, "r": 8, "p": 1}


class ApiError(Exception):
    def __init__(self, status, message):
        super().__init__(message)
        self.status = status
        self.message = message


def hash_token(token):
    return hashlib.sha256(token.encode()).hexdigest()


def hash_password(password, salt=None):
    salt = salt or secrets.token_hex(16)
    return salt + "$" + hashlib.scrypt(password.encode(), salt=bytes.fromhex(salt), dklen=32, **SCRYPT).hex()


def check_password(password, stored):
    return hmac.compare_digest(hash_password(password, stored.split("$")[0]), stored)


_DUMMY_HASH = hash_password("no such account")  # unknown emails take as long as wrong passwords


def text(body, key, limit=200, required=True):
    value = body.get(key)
    if isinstance(value, str) and 0 < len(value.strip()) <= limit:
        return value.strip()
    if value in (None, "") and not required:
        return ""
    raise ApiError(400, f"Missing or invalid {key}")


class RateLimiter:
    """At most `limit` hits per key in `seconds`. In memory: the service runs as one instance."""

    def __init__(self, limit, seconds):
        self.limit, self.seconds = limit, seconds
        self.hits, self.lock = {}, threading.Lock()

    def _recent(self, key, now):
        return [t for t in self.hits.get(key, []) if now - t < self.seconds]

    def check(self, key):
        with self.lock:
            now = time.time()
            if len(self.hits) > 5000:
                self.hits = {k: v for k, v in self.hits.items() if v and now - v[-1] < self.seconds}
            if len(self._recent(key, now)) >= self.limit:
                raise ApiError(429, "Too many tries. Wait a few minutes.")

    def add(self, key):
        with self.lock:
            now = time.time()
            self.hits[key] = self._recent(key, now) + [now]

    def hit(self, key):
        self.check(key)
        self.add(key)


class Accounts:
    def __init__(self, store, demo_token="", admin_token="", clock=time.time):
        self.store, self.clock = store, clock
        self.demo_token, self.admin_token = demo_token, admin_token
        self.sign_in_limit = RateLimiter(5, 15 * 60)      # failed sign-ins per email
        self.sign_in_ip_limit = RateLimiter(30, 15 * 60)  # sign-ins per address
        self.claim_limit = RateLimiter(10, 10 * 60)       # wrong headset codes per nurse
        self.start_limit = RateLimiter(20, 10 * 60)       # new pairing codes per address
        self.invite_limit = RateLimiter(20, 10 * 60)      # wrong invite codes per address

    # -- who is calling -----------------------------------------------------------------------------------

    def principal(self, token):
        """The caller, or ApiError 401. Without CARE_PLAN_TOKEN (local development) no token means the demo."""
        if not token:
            if not self.demo_token:
                return {"kind": "demo"}
            raise ApiError(401, "Missing or wrong access token")
        if self.demo_token and hmac.compare_digest(token.encode(), self.demo_token.encode()):
            return {"kind": "demo"}
        if self.admin_token and hmac.compare_digest(token.encode(), self.admin_token.encode()):
            return {"kind": "admin"}
        session = self.store.get_doc("sessions", hash_token(token))
        if session is None or session.get("expires", float("inf")) < self.clock():
            raise ApiError(401, "Missing or wrong access token")
        return dict(session, session_id=hash_token(token))

    def may_read(self, who, patient_id):
        if who["kind"] == "admin":
            return True
        if who["kind"] == "demo":
            return patient_id == DEMO_PATIENT
        if who["kind"] == "device":
            return who["patient_id"] == patient_id
        profile = self.store.get_doc("profiles", patient_id)
        return bool(profile) and who["nurse_id"] in profile["nurse_ids"]

    def require_read(self, who, patient_id):
        # The same answer for "not yours" and "does not exist", so ids cannot be probed.
        if not self.may_read(who, patient_id):
            raise ApiError(404, "Unknown patient: " + patient_id)

    def require_write(self, who, patient_id):
        self.require_read(who, patient_id)
        if who["kind"] == "device":
            raise ApiError(403, "This device can only read the care plan")

    def require_nurse(self, who, patient_id):
        self.require_read(who, patient_id)
        if who["kind"] != "nurse":
            raise ApiError(403, "Only a signed-in nurse can do this")

    # -- nurses -------------------------------------------------------------------------------------------

    @staticmethod
    def _email(body):
        email = text(body, "email").lower()
        if not re.fullmatch(r"[^@\s]+@[^@\s]+", email):
            raise ApiError(400, "Missing or invalid email")
        return email

    @staticmethod
    def _new_password(body):
        password = body.get("password")
        if not isinstance(password, str) or not 10 <= len(password) <= 200:
            raise ApiError(400, "The password needs at least 10 characters")
        return password

    def add_nurse(self, body):
        email, password = self._email(body), self._new_password(body)
        existing = self.store.query("nurses", "email", email)
        nurse_id = existing[0][0] if existing else "n_" + secrets.token_hex(8)
        self.store.put_doc("nurses", nurse_id, {"email": email, "name": text(body, "name"), "unit": text(body, "unit", required=False),
                                                "password": hash_password(password)})
        for session_id, _ in self.store.query("sessions", "nurse_id", nurse_id):  # a new password signs out old sessions
            self.store.delete_doc("sessions", session_id)
        return {"id": nurse_id, "email": email}

    def sign_in(self, body, address):
        email, password = text(body, "email").lower(), body.get("password")
        if not isinstance(password, str) or not 0 < len(password) <= 200:
            raise ApiError(400, "Missing or invalid password")
        self.sign_in_ip_limit.hit(address)
        self.sign_in_limit.check(email)
        found = self.store.query("nurses", "email", email)
        ok = check_password(password, found[0][1]["password"] if found else _DUMMY_HASH)
        if not found or not ok:
            self.sign_in_limit.add(email)
            raise ApiError(401, "Wrong email or password")
        return self._start_nurse_session(*found[0])

    def _start_nurse_session(self, nurse_id, nurse):
        token = secrets.token_urlsafe(32)
        self.store.put_doc("sessions", hash_token(token), {"kind": "nurse", "nurse_id": nurse_id,
                                                           "expires": self.clock() + NURSE_SESSION_SECONDS})
        return {"token": token, "nurse": {"id": nurse_id, "name": nurse["name"], "unit": nurse["unit"]}}

    def invite_nurse(self, body):
        """Admin: a one-time code with which this nurse sets a password. For an existing email it resets the password."""
        email = self._email(body)
        invite = {"email": email, "name": text(body, "name"), "unit": text(body, "unit", required=False),
                  "expires": self.clock() + NURSE_INVITE_SECONDS}
        for key, _ in self.store.query("nurse_invites", "email", email):  # only the newest invite works
            self.store.delete_doc("nurse_invites", key)
        for _ in range(20):
            code = "".join(secrets.choice(INVITE_ALPHABET) for _ in range(10))
            if self.store.create_doc("nurse_invites", hash_token(code), invite):
                return {"code": code[:5] + "-" + code[5:], "email": email, "expires_in": NURSE_INVITE_SECONDS}
        raise ApiError(503, "No invite code available. Try again.")

    def _nurse_invite(self, body, address, take=False):
        code = self._invite_code(body, address)
        key = hash_token(code)
        invite = (self.store.take_doc if take else self.store.get_doc)("nurse_invites", key) if len(code) == 10 else None
        if invite is None or invite["expires"] < self.clock():
            raise self._bad_invite(address, "your administrator")
        return invite

    def preview_nurse_invite(self, body, address):
        invite = self._nurse_invite(body, address)
        return {"email": invite["email"], "name": invite["name"], "unit": invite["unit"]}

    def accept_nurse_invite(self, body, address):
        password = self._new_password(body)  # checked first, so a short password does not use up the invite
        invite = self._nurse_invite(body, address, take=True)
        added = self.add_nurse(dict(invite, password=password))
        return self._start_nurse_session(added["id"], invite)

    def sign_out(self, who):
        """Ends this session. For a joined phone or a headset, it also leaves the patient."""
        if who["kind"] in ("nurse", "device"):
            self.store.delete_doc("sessions", who["session_id"])
        return {"ok": True}

    def nurse_name(self, nurse_id):
        nurse = self.store.get_doc("nurses", nurse_id) if nurse_id else None
        return nurse["name"] if nurse else ""

    # -- patients -----------------------------------------------------------------------------------------

    def add_patient(self, body, create_plan):
        nurse_ids = []
        for email in body.get("nurse_emails") or []:
            found = self.store.query("nurses", "email", str(email).lower())
            if not found:
                raise ApiError(400, "No nurse with email " + str(email))
            nurse_ids.append(found[0][0])
        if not nurse_ids:
            raise ApiError(400, "Give at least one nurse_emails entry")
        patient_id = "p_" + secrets.token_hex(8)
        name, note = text(body, "name"), text(body, "note", required=False)
        create_plan(patient_id, body.get("plan"))
        self.store.put_doc("profiles", patient_id, {"name": name, "note": note, "nurse_ids": nurse_ids})
        return {"id": patient_id}

    def summary(self, patient_id):
        profile = self.store.get_doc("profiles", patient_id)
        record = self.store.latest(patient_id)
        if patient_id == DEMO_PATIENT and profile is None:
            profile = {"name": "James Carter", "note": "", "nurse_ids": []}
        if profile is None or record is None:
            raise ApiError(404, "Unknown patient: " + patient_id)
        nurses = [n for n in (self.nurse_name(i) for i in profile["nurse_ids"]) if n]
        return {"id": patient_id, "name": profile["name"], "note": profile["note"], "nurse_name": ", ".join(nurses),
                "procedure_title": record["plan"].get("procedure_title", ""), "version": record["version"],
                "updated_at": record["updated_at"], "updated_by": record["updated_by"]}

    def nurse_patients(self, who):
        if who["kind"] != "nurse":
            raise ApiError(403, "Only a signed-in nurse can do this")
        rows = []
        for patient_id, _ in self.store.query("profiles", "nurse_ids", who["nurse_id"], contains=True):
            record = self.store.latest(patient_id)
            needs_review = any(item.get("requires_expert_review") for item in plan_items(record["plan"]))
            devices = self.devices(patient_id)
            rows.append(dict(self.summary(patient_id), needs_review=needs_review, headset_paired=devices["headset"] is not None,
                             has_draft=self.store.get_doc("drafts", patient_id) is not None))
        return {"nurse": {"id": who["nurse_id"], "name": self.nurse_name(who["nurse_id"])},
                "patients": sorted(rows, key=lambda r: r["name"])}

    # -- devices ------------------------------------------------------------------------------------------

    def devices(self, patient_id):
        headset, phones = None, []
        for session_id, s in self.store.query("sessions", "patient_id", patient_id):
            item = {"id": session_id[:16], "name": s["name"], "paired_at": s["paired_at"], "paired_by": self.nurse_name(s.get("paired_by"))}
            if s["type"] == "headset":
                headset = item
            else:
                phones.append(item)
        return {"headset": headset, "phones": sorted(phones, key=lambda p: p["paired_at"])}

    def remove_devices(self, patient_id, device_type=None, device_id=None):
        removed = 0
        for session_id, s in self.store.query("sessions", "patient_id", patient_id):
            if (device_type is None or s["type"] == device_type) and (device_id is None or session_id.startswith(device_id)):
                self.store.delete_doc("sessions", session_id)
                removed += 1
        if device_id is not None and not removed:
            raise ApiError(404, "That device is no longer paired")
        return self.devices(patient_id)

    def _device_session(self, device_type, patient_id, name, nurse_id):
        return {"kind": "device", "type": device_type, "patient_id": patient_id, "name": name,
                "paired_at": int(self.clock()), "paired_by": nurse_id}

    def start_pairing(self, body, address, current_token=""):
        """Headset: get a code to show. `secret` becomes the headset's token once a nurse enters the code."""
        self.start_limit.hit(address)
        name = text(body, "device_name", 60, required=False) or "Headset"
        now = self.clock()
        for code, pairing in self.store.all_docs("pairings"):
            if pairing["expires"] < now:
                self.store.delete_doc("pairings", code)
        replaces = ""
        if current_token:  # re-pairing: the earlier patient's token ends when the new pairing is made
            old = self.store.get_doc("sessions", hash_token(current_token))
            if old and old.get("type") == "headset":
                replaces = hash_token(current_token)
        secret = secrets.token_urlsafe(32)
        pairing = {"secret_hash": hash_token(secret), "name": name, "expires": now + PAIRING_SECONDS, "replaces": replaces}
        for _ in range(20):
            code = f"{secrets.randbelow(1_000_000):06d}"
            if self.store.create_doc("pairings", code, pairing):
                return {"code": code, "secret": secret, "expires_in": PAIRING_SECONDS}
        raise ApiError(503, "No pairing code available. Try again.")

    def pairing_status(self, secret):
        """Headset polls this with its secret."""
        hashed = hash_token(secret or "")
        session = self.store.get_doc("sessions", hashed)
        if session and session.get("type") == "headset":
            return {"status": "paired", "patient": self.summary(session["patient_id"])}
        waiting = [p for _, p in self.store.query("pairings", "secret_hash", hashed) if p["expires"] >= self.clock()]
        if waiting:
            return {"status": "waiting", "expires_in": int(waiting[0]["expires"] - self.clock())}
        return {"status": "expired"}

    def claim_headset(self, who, patient_id, body):
        self.require_nurse(who, patient_id)
        code = re.sub(r"\D", "", str(body.get("code", "")))
        self.claim_limit.check(who["nurse_id"])
        pairing = self.store.take_doc("pairings", code) if len(code) == 6 else None
        if pairing is None or pairing["expires"] < self.clock():
            self.claim_limit.add(who["nurse_id"])
            raise ApiError(404, "That code is wrong or has expired. Check the code on the headset.")
        self.remove_devices(patient_id, "headset")  # one headset per patient
        if pairing["replaces"]:
            self.store.delete_doc("sessions", pairing["replaces"])
        self.store.put_doc("sessions", pairing["secret_hash"], self._device_session("headset", patient_id, pairing["name"], who["nurse_id"]))
        return self.devices(patient_id)

    def create_invite(self, who, patient_id):
        self.require_nurse(who, patient_id)
        for code, _ in self.store.query("invites", "patient_id", patient_id):  # only the newest invite works
            self.store.delete_doc("invites", code)
        invite = {"patient_id": patient_id, "expires": self.clock() + INVITE_SECONDS, "nurse_id": who["nurse_id"]}
        for _ in range(20):
            code = "".join(secrets.choice(INVITE_ALPHABET) for _ in range(8))
            if self.store.create_doc("invites", code, invite):
                return {"code": code[:4] + "-" + code[4:], "expires_in": INVITE_SECONDS}
        raise ApiError(503, "No invite code available. Try again.")

    def _invite_code(self, body, address):
        self.invite_limit.check(address)
        return re.sub(r"[^A-Z0-9]", "", str(body.get("code", "")).upper())

    def _bad_invite(self, address, whom="your nurse"):
        self.invite_limit.add(address)
        return ApiError(404, f"That invite is wrong, used or expired. Ask {whom} for a new one.")

    def preview_invite(self, body, address):
        code = self._invite_code(body, address)
        invite = self.store.get_doc("invites", code) if len(code) == 8 else None
        if invite is None or invite["expires"] < self.clock():
            raise self._bad_invite(address)
        s = self.summary(invite["patient_id"])
        return {"name": s["name"], "procedure_title": s["procedure_title"], "nurse_name": s["nurse_name"]}

    def accept_invite(self, body, address):
        code = self._invite_code(body, address)
        name = text(body, "device_name", 60, required=False) or "Phone"
        invite = self.store.take_doc("invites", code) if len(code) == 8 else None
        if invite is None or invite["expires"] < self.clock():
            raise self._bad_invite(address)
        token = secrets.token_urlsafe(32)
        self.store.put_doc("sessions", hash_token(token), self._device_session("phone", invite["patient_id"], name, invite["nurse_id"]))
        return {"token": token, "patient": self.summary(invite["patient_id"])}


def plan_items(plan):
    for step in plan.get("steps") or []:
        for action in step.get("actions") or []:
            for key in ("preconditions", "postconditions", "error_criteria"):
                yield from action.get(key) or []
    yield from plan.get("procedure_error_criteria") or []
