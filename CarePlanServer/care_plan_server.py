"""Care-plan server: the cloud between the headset and the mobile app.

Stores every version of each patient's plan (action_requirements_v1 JSON, stored as is).
See docs/SCHEMA_mobile.md for the API and the save rules.

    GET  /health
    GET  /api/patients/<id>/plan            latest PlanVersion
    PUT  /api/patients/<id>/plan            {base_version, plan} -> new PlanVersion, 409 if stale, 422 if invalid
    GET  /api/patients/<id>/plan/procedure  latest plan only (what the headset loads)

    Accounts, pairing and invites: see accounts.py and docs/SCHEMA_mobile.md.

Storage: CARE_PLAN_STORE=firestore on Google Cloud Run (needs google-cloud-firestore), otherwise a local
SQLite file (standard library only). accounts.py decides what a bearer token may do; CARE_PLAN_TOKEN only
opens the demo patient "james". New "Watch out" items get error_type / violation_condition from Gemini
when GEMINI_API_KEY is set; otherwise a plain fallback is used and the plan still saves.
"""
import argparse
import copy
import json
import os
import re
import sqlite3
import threading
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

import planner
from accounts import DEMO_PATIENT, Accounts, ApiError
from recordings import MAX_AUDIO_BYTES, Recordings

HERE = Path(__file__).resolve().parent
DEFAULT_DB = HERE / "data" / "care_plan.sqlite3"
SEED_JSON = HERE / "seed" / "burn_action_requirements.json"  # copy of the burn case from feature/periodical-sampling-with-localVLM
DEFAULT_MODEL = "gemini-3.8-flash"
MAX_REQUEST_BYTES = 2 * 1024 * 1024
SCHEMA_VERSION = "action_requirements_v1"
ERROR_TYPES = ("wrong_object", "spatial_error", "technique_error", "measurement_error", "timing_parameter_error")
SOURCES = ("explicit_instruction", "graph_dependency", "expert_prior", "inferred", "author_edit")
PATIENT_ID = re.compile(r"^[A-Za-z0-9_-]{1,64}$")


class PlanError(ValueError):
    """The plan would be rejected by the headset (ActionProcedureJson.Validate)."""


# ---------------------------------------------------------------------------
# Validation: a port of ActionProcedureJson.Parse / Validate (branch feature/periodical-sampling-with-localVLM).
# Missing arrays default to empty like the C# field initializers; an explicit null is an error, as in C#.

_MISSING = object()


def _arr(obj, key, where):
    value = obj.get(key, _MISSING)
    if value is _MISSING:
        return []
    if not isinstance(value, list):
        raise PlanError(f"{where}: {key} must be an array.")
    return value


def _need(text, name):
    if not isinstance(text, str) or not text.strip():
        raise PlanError("Missing " + name)


def _quote(quote, source):
    _need(quote, "source quotation")
    if quote not in source:
        raise PlanError("Not an exact source quotation: " + quote)


def claim_key(text):
    return "".join(c.lower() for c in (text or "") if c.isalnum())


def _refs(refs, valid, self_id):
    seen = set()
    for ref in refs:
        if not isinstance(ref, str) or ref == self_id or ref not in valid or ref in seen:
            raise PlanError(f"Invalid reference: {ref}")
        seen.add(ref)


def _provenance(source, reference, review, instruction):
    _need(reference, "source_reference")
    if source == "explicit_instruction":
        _quote(reference, instruction)
    elif source not in SOURCES:
        raise PlanError(f"Invalid requirement source: {source}")
    if source == "inferred" and not review:
        raise PlanError("Inferred requirements need expert review.")


def _check_id(item_id, ids):
    _need(item_id, "requirement/criterion id")
    if item_id in ids:
        raise PlanError("Duplicate predicate ID: " + item_id)
    ids.add(item_id)


def _check_vqa(row, manual=False):
    """Question wording is optional and has a separate human review flag."""
    if "error_assistance" in row:
        draft = row["error_assistance"]
        if manual or "earlier" in row or not isinstance(draft, dict):
            raise PlanError("Invalid guidance target.")
        fields = {"error", "correction", "source_reference"}
        if (set(draft) - (fields | {"recovery_type", "reviewed"}) or
                draft.get("recovery_type") not in ("correct_and_recheck", "retry_action", "human_confirmation") or
                not isinstance(draft.get("reviewed", False), bool) or
                any(not isinstance(draft.get(k), str) for k in fields)):
            raise PlanError("Invalid guidance fields or recovery type.")
        if draft.get("reviewed") and any(not draft[k].strip() for k in fields):
            raise PlanError("Reviewed guidance needs a problem, correction and source.")
    question = row.get("vqa_question", "")
    reviewed = row.get("vqa_reviewed", False)
    if not isinstance(question, str) or not isinstance(reviewed, bool):
        raise PlanError("Expected a text VQA question and a boolean review flag.")
    if question == "" and not reviewed:
        return
    if manual:
        raise PlanError("Human confirmation cannot have a VQA question.")
    q = question.strip()
    if not re.fullmatch(r"[^?？\r\n]+[?？]", q) or not any(c.isalpha() or c.isdecimal() for c in q):
        raise PlanError("Write one visual question ending in ? or ？ before approving it.")


def _check_attempt_conditions(action, states):
    """Authored observations only. The headset still decides completion from the existing checks."""
    seen, changes = set(), set()
    for cue in _arr(action, "attempt_conditions", action["action_id"]):
        if not isinstance(cue, dict) or cue.get("kind") not in ("initiation", "end") or cue["kind"] in seen:
            raise PlanError("An action allows at most one initiation and one end condition.")
        seen.add(cue["kind"])
        _check_vqa(cue)
        if cue.get("source") not in ("explicit_instruction", "expert_prior"):
            raise PlanError("An attempt condition needs an action or supplied nurse quote.")
        _provenance(cue["source"], cue.get("source_reference"), False, action["original_text"])
        _need(cue.get("earlier"), "earlier observation")
        _need(cue.get("later"), "later observation")
        change = (claim_key(cue["earlier"]), claim_key(cue["later"]))
        if not all(change) or change[0] == change[1] or change in changes:
            raise PlanError("Each condition needs distinct earlier and later observations.")
        if any(change[1] == claim_key(q["condition"]) for q in states):
            raise PlanError("A later observation cannot repeat a precondition or postcondition.")
        changes.add(change)
        if not isinstance(cue.get("reviewed", False), bool):
            raise PlanError("Invalid attempt review status.")


def _check_process_reviews(action, instruction):
    # These rules already describe a visible event and don't need legacy Watch-out completion.
    seen = set()
    for item in _arr(action, "process_reviews", action["action_id"]):
        if not isinstance(item, dict) or item.get("mode") not in ("violation_only", "manual_confirmation"):
            raise PlanError("Invalid process review mode.")
        _need(item.get("description"), "process review description")
        _check_vqa(item, manual=item["mode"] == "manual_confirmation")
        key = item["description"].strip().lower()
        if key in seen:
            raise PlanError("Duplicate process review.")
        seen.add(key)
        if item.get("source") not in ("explicit_instruction", "expert_prior", "author_edit"):
            raise PlanError("A process review needs an instruction, supplied nurse quote, or author edit.")
        _provenance(item["source"], item.get("source_reference"), False, instruction)
        if not isinstance(item.get("reviewed", False), bool):
            raise PlanError("Invalid process review status.")


def _check_error(e, plan, ids, is_global, action_ids):
    if not isinstance(e, dict):
        raise PlanError("Null error criterion.")
    _check_id(e.get("criterion_id"), ids)
    _check_vqa(e)
    _need(e.get("violation_condition"), "violation_condition")
    _need(e.get("compliance_condition"), "compliance_condition")
    if e.get("error_type") not in ERROR_TYPES:
        raise PlanError(f"Unsupported error_type: {e.get('error_type')}")
    _provenance(e.get("source"), e.get("source_reference"), bool(e.get("requires_expert_review")), plan["instruction"])
    relevant = _arr(e, "relevant_action_ids", e.get("criterion_id"))
    _arr(e, "related_requirement_ids", e.get("criterion_id"))
    if is_global and not relevant:
        raise PlanError("A global rule must identify relevant actions.")
    _refs(relevant, action_ids, None)


def _forbidden_keys(node):
    if isinstance(node, dict):
        for key, value in node.items():
            if key.lower().startswith("evidence") or key == "execution_constraints":
                raise PlanError("This action-flow format does not contain " + key + ".")
            _forbidden_keys(value)
    elif isinstance(node, list):
        for value in node:
            _forbidden_keys(value)


def validate_plan(plan, requirements=True):
    """Raises PlanError with the headset's reason when the plan would not load on the headset."""
    if not isinstance(plan, dict) or plan.get("schema_version") != SCHEMA_VERSION:
        raise PlanError("Expected " + SCHEMA_VERSION + ".")
    _forbidden_keys(plan)
    _need(plan.get("procedure_title"), "procedure_title")
    _need(plan.get("instruction"), "instruction")
    instruction = plan["instruction"]
    steps = _arr(plan, "steps", "plan")
    if not steps or any(not isinstance(s, dict) or not _arr(s, "actions", s.get("step_id")) for s in steps):
        raise PlanError("A procedure must have steps containing actions.")
    step_ids = {}
    for s in steps:
        _need(s.get("step_id"), "step id")
        if s["step_id"] in step_ids:
            raise PlanError("Duplicate step ID: " + s["step_id"])
        step_ids[s["step_id"]] = s
    actions = [a for s in steps for a in s["actions"]]
    if any(not isinstance(a, dict) for a in actions):
        raise PlanError("Null action.")
    action_ids = set()
    for a in actions:
        _need(a.get("action_id"), "action id")
        if a["action_id"] in action_ids:
            raise PlanError("Duplicate action ID: " + a["action_id"])
        action_ids.add(a["action_id"])

    predicates, requirement_ids = set(), set()
    for s in steps:
        _need(s.get("step_name"), "step_name")
        _refs(_arr(s, "dependencies", s["step_id"]), step_ids, s["step_id"])
        for a in s["actions"]:
            aid = a["action_id"]
            _need(a.get("instruction"), aid + " instruction")
            _quote(a.get("original_text"), instruction)
            _refs(_arr(a, "dependencies", aid), action_ids, aid)
            for edge in _arr(a, "conditional_dependencies", aid):
                if not isinstance(edge, dict):
                    raise PlanError("Null conditional dependency.")
                _refs([edge.get("action_id")], action_ids, aid)
                _need(edge.get("condition"), "conditional dependency condition")
            for key in ("actor", "tools", "materials", "contact_media", "targets"):
                _arr(a, key, aid)
            for text in _arr(a, "associated_constraints", aid):
                _quote(text, instruction)
            _check_process_reviews(a, instruction)
            pre, post = _arr(a, "preconditions", aid), _arr(a, "postconditions", aid)
            manual = bool(a.get("manual_completion_required"))
            if requirements and not post and not manual:
                raise PlanError(aid + " needs an image postcondition or explicit manual completion.")
            if manual and post:
                raise PlanError(aid + ": manual completion is reserved for Actions without image postconditions.")
            for q in pre + post:
                if not isinstance(q, dict):
                    raise PlanError("Null requirement.")
                _check_id(q.get("requirement_id"), predicates)
                _check_vqa(q)
                requirement_ids.add(q["requirement_id"])
                _need(q.get("condition"), "condition")
                _provenance(q.get("source"), q.get("source_reference"), bool(q.get("requires_expert_review")), instruction)
            _check_attempt_conditions(a, pre + post)
            for e in _arr(a, "error_criteria", aid):
                _check_error(e, plan, predicates, False, action_ids)

    if plan.get("procedure_error_criteria", _MISSING) is None:
        raise PlanError("Null procedure_error_criteria.")
    rules = _arr(plan, "procedure_error_criteria", "plan")
    for e in rules:
        _check_error(e, plan, predicates, True, action_ids)
    for e in [e for a in actions for e in _arr(a, "error_criteria", a["action_id"])] + rules:
        _refs(_arr(e, "related_requirement_ids", e["criterion_id"]), requirement_ids, None)

    local = set()
    for a in actions:
        local.update(claim_key(q["condition"]) for q in _arr(a, "preconditions", "") + _arr(a, "postconditions", ""))
        local.update(claim_key(e["compliance_condition"]) for e in _arr(a, "error_criteria", ""))
    for e in rules:
        if claim_key(e["compliance_condition"]) in local:
            raise PlanError("A shared rule duplicates an existing local condition; keep the local check and omit this global copy: "
                            + e["criterion_id"])
    for a in actions:
        claims = {claim_key(q["condition"]) for q in _arr(a, "preconditions", "") + _arr(a, "postconditions", "")}
        if any(claim_key(e["compliance_condition"]) in claims for e in _arr(a, "error_criteria", "")):
            raise PlanError(a["action_id"] + ": an error criterion duplicates a requirement.")

    edges = {}
    for s in steps:
        step_dep_actions = [x["action_id"] for d in _arr(s, "dependencies", "") for x in step_ids[d]["actions"]]
        for a in s["actions"]:
            edges[a["action_id"]] = set(_arr(a, "dependencies", "")) | {d["action_id"] for d in _arr(a, "conditional_dependencies", "")} \
                | set(step_dep_actions)
    visiting, done = set(), set()

    def visit(node):
        if node in done:
            return
        if node in visiting:
            raise PlanError("Dependency cycle at " + node)
        visiting.add(node)
        for dep in edges[node]:
            visit(dep)
        visiting.discard(node)
        done.add(node)

    for node in sorted(action_ids):
        visit(node)


# ---------------------------------------------------------------------------
# Filling the fields the nurse never edits (docs/SCHEMA_mobile.md, "Decisions").

def gemini_fill(items, api_key, model):
    """Asks Gemini for error_type and violation_condition. items: [{key, compliance_condition, action}]."""
    schema = {"type": "object", "properties": {"items": {"type": "array", "items": {
        "type": "object", "properties": {
            "key": {"type": "string"}, "error_type": {"type": "string", "enum": list(ERROR_TYPES)},
            "violation_condition": {"type": "string"}},
        "required": ["key", "error_type", "violation_condition"], "additionalProperties": False}}},
        "required": ["items"], "additionalProperties": False}
    prompt = ("A nurse wrote safety rules for a home-care procedure. For each item, classify the mistake it guards against "
              "as one error_type and write violation_condition: one short sentence describing what a camera image would "
              "show when the rule is broken. Keep the same key.")
    parts = [{"type": "text", "text": json.dumps({"items": items}, ensure_ascii=False)}]
    return {x["key"]: x for x in json.loads(planner.gemini_json(prompt, parts, schema, api_key, model, 60))["items"]}


def fallback_fill(item):
    return {"error_type": "technique_error", "violation_condition": "This is not followed: " + item["compliance_condition"]}


def item_id_for(name):
    return re.sub(r"^_|_$", "", re.sub(r"[^a-z0-9]+", "_", name.lower()))


def prepare_plan(plan, previous, fill):
    """Completes a plan the phone sent so it passes validate_plan. Returns (plan, notes)."""
    plan = copy.deepcopy(plan)
    notes = []
    actions = [a for s in plan.get("steps") or [] for a in s.get("actions") or []]
    action_ids = [a.get("action_id") for a in actions]

    # Ids must be unique across requirements and criteria. Keep the first, renumber the rest.
    taken = set()

    def unique(item, key, prefix):
        value = item.get(key)
        if not value or value in taken:
            n = 1
            while f"{prefix}{n}" in taken or any(_has_id(plan, f"{prefix}{n}", key)):
                n += 1
            item[key] = f"{prefix}{n}"
        taken.add(item[key])

    for a in actions:
        for q in (a.get("preconditions") or []) + (a.get("postconditions") or []):
            unique(q, "requirement_id", a["action_id"] + "_R")
        for e in a.get("error_criteria") or []:
            unique(e, "criterion_id", a["action_id"] + "_E")
    for e in plan.get("procedure_error_criteria") or []:
        unique(e, "criterion_id", "G")

    # Provenance: a nurse-approved inferred item becomes an author edit (the headset rejects unreviewed "inferred").
    for item in _all_items(plan):
        if item.get("source") == "inferred" and not item.get("requires_expert_review"):
            item["source"] = "author_edit"
        if item.get("source") == "author_edit" and not (item.get("source_reference") or "").strip():
            item["source_reference"] = item.get("condition") or item.get("compliance_condition") or "nurse edit"

    # AI fields on Watch-out items and shared rules.
    pending = []
    for a in actions:
        for e in a.get("error_criteria") or []:
            if e.get("error_type") not in ERROR_TYPES or not (e.get("violation_condition") or "").strip():
                pending.append((e, a.get("instruction", "")))
    for e in plan.get("procedure_error_criteria") or []:
        if e.get("error_type") not in ERROR_TYPES or not (e.get("violation_condition") or "").strip():
            pending.append((e, "whole session"))
        if not e.get("relevant_action_ids"):
            e["relevant_action_ids"] = [x for x in action_ids if x]
    if pending:
        items = [{"key": e["criterion_id"], "compliance_condition": e.get("compliance_condition", ""), "action": where}
                 for e, where in pending]
        answers = {}
        try:
            answers = fill(items) or {}
        except Exception as exc:  # noqa: BLE001 - any model failure falls back; the save must still work
            notes.append("AI fill failed, used fallback: " + type(exc).__name__)
        for (e, _), item in zip(pending, items):
            answer = answers.get(item["key"])
            if not answer or answer.get("error_type") not in ERROR_TYPES or not (answer.get("violation_condition") or "").strip():
                answer = fallback_fill(item)
            e["error_type"] = answer["error_type"]
            e["violation_condition"] = answer["violation_condition"].strip()
            e.setdefault("related_requirement_ids", [])
            e.setdefault("applicability_condition", "")

    # A plan published from Unity has no mobile-only fields. Carry them over from the previous version of the same
    # case; another case (different nurse instruction) must not inherit them. An explicit [] means the nurse cleared it.
    same_case = bool(previous) and previous.get("instruction") == plan.get("instruction")
    if same_case and "supplies" not in plan and "supplies" in previous:
        plan["supplies"] = copy.deepcopy(previous["supplies"])

    # Supplies: the nurse edits displayName only.
    for supply in plan.get("supplies") or []:
        name = (supply.get("displayName") or "").strip()
        supply["displayName"] = name
        supply["itemId"] = supply.get("itemId") or item_id_for(name)
        if not supply.get("keywords"):
            supply["keywords"] = [name.lower()]

    # "Call the nurse if": keep the flag the phone sent; otherwise carry it over or find the action that says so.
    if not any(a.get("notify_nurse") for a in actions):
        before = {a.get("action_id") for s in (previous if same_case else {}).get("steps") or []
                  for a in s.get("actions") or [] if a.get("notify_nurse")}
        match = [a for a in actions if a.get("action_id") in before] or \
                [a for a in actions if re.search(r"\bcall\b.*\bnurse\b", a.get("instruction", ""), re.I)]
        if match:
            match[0]["notify_nurse"] = True
    return plan, notes


def _all_items(plan):
    for s in plan.get("steps") or []:
        for a in s.get("actions") or []:
            yield from (a.get("preconditions") or [])
            yield from (a.get("postconditions") or [])
            yield from (a.get("error_criteria") or [])
    yield from (plan.get("procedure_error_criteria") or [])


def _has_id(plan, value, key):
    for item in _all_items(plan):
        yield item.get(key) == value


def changed_step_ids(before, after):
    # A wording review alone does not change the patient-facing instructions.
    def without_questions(node):
        if isinstance(node, dict):
            return {k: without_questions(v) for k, v in node.items() if k not in ("vqa_question", "vqa_reviewed", "error_assistance")}
        if isinstance(node, list):
            return [without_questions(v) for v in node]
        return node

    old = {s.get("step_id"): without_questions(s) for s in (before or {}).get("steps") or []}
    return [s.get("step_id") for s in after.get("steps") or [] if old.get(s.get("step_id")) != without_questions(s)]


# ---------------------------------------------------------------------------
# Demo seed: mirrors demoPlan() in MobileApp/src/data/demo.ts.

def demo_plan():
    plan = json.loads(SEED_JSON.read_text(encoding="utf-8"))
    plan["procedure_title"] = "Burn Dressing Change"
    plan["supplies"] = [{"itemId": item_id_for(n), "displayName": n, "keywords": [n.lower()]}
                        for n in ["Mild soap", "Burn cream", "Q-tips", "Non-stick pad", "Gauze roll", "Tape"]]
    last = plan["steps"][-1]
    last["step_name"] = "If the Burn Gets Worse"
    last["actions"][0]["notify_nurse"] = True
    a4 = plan["steps"][1]["actions"][1]
    a4["preconditions"] = [{"requirement_id": "A4_PRE1", "condition": "Gloves are on.", "source": "graph_dependency",
                            "source_reference": "A2", "requires_expert_review": False}]
    a4["error_criteria"] = [{
        "criterion_id": "A4_E1", "error_type": "technique_error",
        "violation_condition": "The dressing is being ripped off quickly.",
        "compliance_condition": "Peel it off slowly — don’t rip it.", "applicability_condition": "",
        "related_requirement_ids": [], "source": "inferred", "source_reference": "Gently remove the old dressing.",
        "requires_expert_review": True}]

    def rule(cid, etype, violation, compliance, actions, source, reference):
        return {"criterion_id": cid, "error_type": etype, "violation_condition": violation, "compliance_condition": compliance,
                "applicability_condition": "", "related_requirement_ids": [], "relevant_action_ids": actions,
                "source": source, "source_reference": reference, "requires_expert_review": False}

    plan["procedure_error_criteria"] = [
        rule("G1", "wrong_object", "The pad or cotton swab touches a surface that is not clean.",
             "Clean pad and Q-tip never touch non-clean surfaces.", ["A7", "A8"], "expert_prior", "Burn unit dressing protocol"),
        rule("G2", "technique_error", "A blister is broken.", "Blisters stay intact — none are popped.",
             ["A5", "A6", "A7"], "explicit_instruction", "do not break any blisters"),
        rule("G3", "technique_error", "Bare hands touch the burn or the new dressing.",
             "Gloves stay on from removing the old dressing until the gauze is taped.",
             ["A4", "A5", "A6", "A7", "A8", "A9", "A10"], "expert_prior", "Burn unit dressing protocol"),
    ]
    return plan


# ---------------------------------------------------------------------------
# Storage

def now_iso():
    return datetime.now(timezone.utc).isoformat(timespec="seconds").replace("+00:00", "Z")


def make_record(patient_id, version, updated_by, plan, changed):
    return {"patient_id": patient_id, "version": version, "updated_at": now_iso(), "updated_by": updated_by,
            "plan": plan, "changed_step_ids": changed}


class BaseStore:
    """Save flow shared by both backends. A backend implements latest(), _commit() and _seed(), and the small
    document store accounts.py uses: get_doc, put_doc, create_doc (False if it exists), delete_doc, take_doc
    (read and delete in one step, so a code works once), all_docs and query."""

    def save(self, patient_id, base_version, plan, fill, updated_by="nurse", *, enable_watch_out=False):
        """Returns (status, payload). status: 200, 400, 404, 409 or 422."""
        if updated_by not in ("ai", "nurse"):
            return 400, {"error": "updated_by must be ai or nurse"}
        current = self.latest(patient_id)
        if current is None:
            return 404, {"error": "Unknown patient: " + patient_id}
        if base_version != current["version"]:
            return 409, {"error": "The plan was changed somewhere else.", "latest_version": current["version"]}
        # The AI call happens outside any lock or transaction; _commit re-checks the version.
        prepared, notes = prepare_plan(plan, current["plan"], fill)
        try:
            validate_plan(prepared)
        except PlanError as exc:
            return 422, {"error": str(exc)}
        if enable_watch_out:
            for step in prepared["steps"]:
                for action in step["actions"]:
                    for review in action.get("process_reviews", []):
                        if review["mode"] == "violation_only":
                            review["reviewed"] = True
        record = make_record(patient_id, current["version"] + 1, updated_by, prepared, changed_step_ids(current["plan"], prepared))
        if not self._commit(patient_id, current["version"], record):
            latest = self.latest(patient_id)
            return 409, {"error": "The plan was changed somewhere else.", "latest_version": latest and latest["version"]}
        if notes:
            print(f"{patient_id} v{record['version']}: " + "; ".join(notes), flush=True)
        return 200, record

    def seed(self, patient_id, plan, reset=False):
        validate_plan(plan)
        self._seed(patient_id, make_record(patient_id, 1, "ai", plan, []), reset)


class SqliteStore(BaseStore):
    def __init__(self, path):
        self.path = str(path)
        if self.path != ":memory:":
            Path(self.path).parent.mkdir(parents=True, exist_ok=True)
        self.db = sqlite3.connect(self.path, check_same_thread=False)
        self.lock = threading.Lock()
        self.db.execute("""CREATE TABLE IF NOT EXISTS plan_versions (
            patient_id TEXT NOT NULL, version INTEGER NOT NULL, updated_at TEXT NOT NULL, updated_by TEXT NOT NULL,
            plan_json TEXT NOT NULL, changed_step_ids TEXT NOT NULL, PRIMARY KEY (patient_id, version))""")
        self.db.execute("""CREATE TABLE IF NOT EXISTS docs (
            collection TEXT NOT NULL, id TEXT NOT NULL, json TEXT NOT NULL, PRIMARY KEY (collection, id))""")
        self.db.commit()

    def _get(self, collection, doc_id):
        row = self.db.execute("SELECT json FROM docs WHERE collection = ? AND id = ?", (collection, doc_id)).fetchone()
        return json.loads(row[0]) if row else None

    def get_doc(self, collection, doc_id):
        with self.lock:
            return self._get(collection, doc_id)

    def put_doc(self, collection, doc_id, data):
        with self.lock:
            self.db.execute("INSERT OR REPLACE INTO docs VALUES (?, ?, ?)", (collection, doc_id, json.dumps(data, ensure_ascii=False)))
            self.db.commit()

    def create_doc(self, collection, doc_id, data):
        with self.lock:
            if self._get(collection, doc_id) is not None:
                return False
            self.db.execute("INSERT INTO docs VALUES (?, ?, ?)", (collection, doc_id, json.dumps(data, ensure_ascii=False)))
            self.db.commit()
            return True

    def delete_doc(self, collection, doc_id):
        with self.lock:
            self.db.execute("DELETE FROM docs WHERE collection = ? AND id = ?", (collection, doc_id))
            self.db.commit()

    def take_doc(self, collection, doc_id):
        with self.lock:
            data = self._get(collection, doc_id)
            self.db.execute("DELETE FROM docs WHERE collection = ? AND id = ?", (collection, doc_id))
            self.db.commit()
            return data

    def all_docs(self, collection):
        with self.lock:
            rows = self.db.execute("SELECT id, json FROM docs WHERE collection = ?", (collection,)).fetchall()
        return [(doc_id, json.loads(data)) for doc_id, data in rows]

    def query(self, collection, field, value, contains=False):
        return [(i, d) for i, d in self.all_docs(collection)
                if (value in d.get(field, []) if contains else d.get(field) == value)]

    def close(self):
        self.db.close()

    def latest(self, patient_id):
        with self.lock:
            return self._latest(patient_id)

    def _latest(self, patient_id):
        row = self.db.execute("SELECT patient_id, version, updated_at, updated_by, plan_json, changed_step_ids "
                              "FROM plan_versions WHERE patient_id = ? ORDER BY version DESC LIMIT 1", (patient_id,)).fetchone()
        if not row:
            return None
        return {"patient_id": row[0], "version": row[1], "updated_at": row[2], "updated_by": row[3],
                "plan": json.loads(row[4]), "changed_step_ids": json.loads(row[5])}

    def _insert(self, r):
        self.db.execute("INSERT INTO plan_versions VALUES (?, ?, ?, ?, ?, ?)",
                        (r["patient_id"], r["version"], r["updated_at"], r["updated_by"],
                         json.dumps(r["plan"], ensure_ascii=False), json.dumps(r["changed_step_ids"])))
        self.db.commit()

    def _commit(self, patient_id, expected_version, record):
        with self.lock:
            current = self._latest(patient_id)
            if current is None or current["version"] != expected_version:
                return False
            self._insert(record)
            return True

    def _seed(self, patient_id, record, reset):
        with self.lock:
            if reset:
                self.db.execute("DELETE FROM plan_versions WHERE patient_id = ?", (patient_id,))
                self.db.commit()
            if self._latest(patient_id) is None:
                self._insert(record)


class FirestoreStore(BaseStore):
    """patients/<id> holds latest_version; patients/<id>/versions/<n> holds each version.

    The plan is stored as a JSON string so it round-trips byte-for-byte (key order, nested arrays)."""

    def __init__(self, client=None):
        if client is None:
            from google.cloud import firestore  # only needed on Cloud Run
            client = firestore.Client()
        self.client = client

    def _patient(self, patient_id):
        return self.client.collection("patients").document(patient_id)

    def _doc(self, collection, doc_id):
        return self.client.collection(collection).document(doc_id)

    def get_doc(self, collection, doc_id):
        doc = self._doc(collection, doc_id).get()
        return doc.to_dict() if doc.exists else None

    def put_doc(self, collection, doc_id, data):
        self._doc(collection, doc_id).set(data)

    def create_doc(self, collection, doc_id, data):
        from google.api_core.exceptions import AlreadyExists
        try:
            self._doc(collection, doc_id).create(data)
            return True
        except AlreadyExists:
            return False

    def delete_doc(self, collection, doc_id):
        self._doc(collection, doc_id).delete()

    def take_doc(self, collection, doc_id):
        from google.cloud import firestore
        ref = self._doc(collection, doc_id)

        @firestore.transactional
        def take(transaction):
            doc = ref.get(transaction=transaction)
            if not doc.exists:
                return None
            transaction.delete(ref)
            return doc.to_dict()

        return take(self.client.transaction())

    def all_docs(self, collection):
        return [(d.id, d.to_dict()) for d in self.client.collection(collection).stream()]

    def query(self, collection, field, value, contains=False):
        from google.cloud.firestore_v1.base_query import FieldFilter
        match = FieldFilter(field, "array_contains" if contains else "==", value)
        return [(d.id, d.to_dict()) for d in self.client.collection(collection).where(filter=match).stream()]

    @staticmethod
    def _to_doc(r):
        return {"patient_id": r["patient_id"], "version": r["version"], "updated_at": r["updated_at"],
                "updated_by": r["updated_by"], "plan_json": json.dumps(r["plan"], ensure_ascii=False),
                "changed_step_ids": r["changed_step_ids"]}

    @staticmethod
    def _from_doc(d):
        return {"patient_id": d["patient_id"], "version": d["version"], "updated_at": d["updated_at"],
                "updated_by": d["updated_by"], "plan": json.loads(d["plan_json"]), "changed_step_ids": list(d["changed_step_ids"])}

    def latest(self, patient_id):
        head = self._patient(patient_id).get()
        if not head.exists:
            return None
        doc = self._patient(patient_id).collection("versions").document(str(head.get("latest_version"))).get()
        return self._from_doc(doc.to_dict()) if doc.exists else None

    def _commit(self, patient_id, expected_version, record):
        from google.cloud import firestore
        patient = self._patient(patient_id)

        @firestore.transactional
        def write(transaction):
            head = patient.get(transaction=transaction)
            if not head.exists or head.get("latest_version") != expected_version:
                return False
            transaction.set(patient.collection("versions").document(str(record["version"])), self._to_doc(record))
            transaction.update(patient, {"latest_version": record["version"], "updated_at": record["updated_at"]})
            return True

        return write(self.client.transaction())

    def _seed(self, patient_id, record, reset):
        patient = self._patient(patient_id)
        if reset:
            for doc in patient.collection("versions").stream():
                doc.reference.delete()
            patient.delete()
        if patient.get().exists:
            return
        patient.collection("versions").document("1").set(self._to_doc(record))
        patient.set({"latest_version": 1, "updated_at": record["updated_at"]})


# ---------------------------------------------------------------------------
# HTTP

def create_server(host, port, store, fill, token="", admin_token="", complete=None):
    accounts = Accounts(store, token, admin_token)
    recordings = Recordings(store, accounts, complete, validate_plan, lambda plan: prepare_plan(plan, None, lambda items: {})[0], now_iso)

    def create_plan(patient_id, plan):
        if not isinstance(plan, dict):
            raise ApiError(400, "Missing plan")
        prepared, _ = prepare_plan(plan, None, fill)
        try:
            store.seed(patient_id, prepared)
        except PlanError as exc:
            raise ApiError(422, str(exc)) from exc

    class Handler(BaseHTTPRequestHandler):
        timeout = 120  # seconds without any data from the client

        def log_message(self, format, *args):  # keep plans and codes out of the console
            pass

        def reply(self, status, payload):
            data = json.dumps(payload, ensure_ascii=False).encode()
            self.send_response(status)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(data)))
            self.send_header("Cache-Control", "no-store")
            self.cors()
            self.end_headers()
            self.wfile.write(data)

        def cors(self):
            self.send_header("Access-Control-Allow-Origin", "*")
            self.send_header("Access-Control-Allow-Methods", "GET, PUT, POST, DELETE, OPTIONS")
            self.send_header("Access-Control-Allow-Headers", "Content-Type, Authorization")

        def bearer(self):
            value = self.headers.get("Authorization", "")
            return value[7:].strip() if value.startswith("Bearer ") else ""

        def address(self):
            # On Cloud Run the front end appends the real client address; elsewhere the header can be forged.
            forwarded = self.headers.get("X-Forwarded-For", "") if os.environ.get("K_SERVICE") else ""
            return forwarded.split(",")[-1].strip() or self.client_address[0]

        def raw_body(self, limit):
            try:
                length = int(self.headers.get("Content-Length", "0"))
            except ValueError:
                length = -1
            if length > limit:
                raise ApiError(413, "Bad request size")
            if length < 0:
                raise ApiError(400, "Bad request size")
            self.body_read = True
            return self.rfile.read(length)

        def drain(self):
            # A refusal sent while the client is still uploading can reach it as a broken connection.
            try:
                left = 0 if self.body_read else min(int(self.headers.get("Content-Length", "0")), MAX_AUDIO_BYTES)
            except ValueError:
                left = 0
            while left > 0:
                chunk = self.rfile.read(min(left, 65536))
                if not chunk:
                    break
                left -= len(chunk)

        def body(self):
            raw = self.raw_body(MAX_REQUEST_BYTES)
            try:
                data = json.loads(raw or b"{}")
            except ValueError as exc:
                raise ApiError(400, "Expected a JSON object") from exc
            if not isinstance(data, dict):
                raise ApiError(400, "Expected a JSON object")
            return data

        def do_OPTIONS(self):
            self.send_response(204)
            self.cors()
            self.end_headers()

        def handle_api(self):
            self.body_read = False
            try:
                status, payload = self.dispatch(self.command, [p for p in self.path.split("?")[0].split("/") if p])
            except ApiError as exc:
                status, payload = exc.status, {"error": exc.message}
            except Exception as exc:  # noqa: BLE001 - never leak details or drop the connection
                print("Unhandled " + type(exc).__name__ + " in " + self.command, flush=True)
                status, payload = 500, {"error": "Server error"}
            self.drain()
            self.reply(status, payload)

        do_GET = do_PUT = do_POST = do_DELETE = handle_api

        def dispatch(self, method, parts):
            if method == "GET" and parts == ["health"]:
                return 200, {"ok": True}
            if not parts or parts[0] != "api":
                raise ApiError(404, "Not found")
            route = (method, *parts[1:])
            # Open to everyone: signing in, starting a pairing, using an invite.
            if route == ("POST", "auth", "nurse"):
                return 200, accounts.sign_in(self.body(), self.address())
            if route == ("POST", "pairing", "headset"):
                return 200, accounts.start_pairing(self.body(), self.address(), self.bearer())
            if route == ("GET", "pairing", "headset"):
                return 200, accounts.pairing_status(self.bearer())
            if route == ("POST", "nurse-invites", "preview"):
                return 200, accounts.preview_nurse_invite(self.body(), self.address())
            if route == ("POST", "nurse-invites", "accept"):
                return 200, accounts.accept_nurse_invite(self.body(), self.address())
            if route == ("POST", "invites", "preview"):
                return 200, accounts.preview_invite(self.body(), self.address())
            if route == ("POST", "invites", "accept"):
                return 200, accounts.accept_invite(self.body(), self.address())

            who = accounts.principal(self.bearer())
            if route == ("POST", "auth", "sign-out"):
                return 200, accounts.sign_out(who)
            if route == ("GET", "me", "patients"):
                return 200, accounts.nurse_patients(who)
            if len(parts) == 3 and parts[1] == "admin" and method == "POST":
                if who["kind"] != "admin":
                    raise ApiError(403, "Admin only")
                if parts[2] == "nurses":
                    return 200, accounts.add_nurse(self.body())
                if parts[2] == "nurse-invites":
                    return 200, accounts.invite_nurse(self.body())
                if parts[2] == "patients":
                    return 200, accounts.add_patient(self.body(), create_plan)
            if len(parts) >= 3 and parts[1] == "patients" and PATIENT_ID.match(parts[2]):
                return self.patient(method, who, parts[2], parts[3:])
            raise ApiError(404, "Not found")

        def patient(self, method, who, patient_id, rest):
            accounts.require_read(who, patient_id)
            if method == "GET" and rest in (["plan"], ["plan", "procedure"]):
                record = store.latest(patient_id)
                if record is None:
                    raise ApiError(404, "Unknown patient: " + patient_id)
                return 200, record["plan"] if len(rest) == 2 else record
            if method == "PUT" and rest == ["plan"]:
                accounts.require_write(who, patient_id)
                body = self.body()
                base_version, plan = body.get("base_version"), body.get("plan")
                if not isinstance(base_version, int) or isinstance(base_version, bool) or not isinstance(plan, dict):
                    raise ApiError(400, "Expected {base_version, plan}")
                updated_by = "nurse" if who["kind"] == "nurse" else body.get("updated_by", "nurse")
                return store.save(patient_id, base_version, plan, fill, updated_by, enable_watch_out=who["kind"] == "nurse")
            if method == "GET" and not rest:
                return 200, accounts.summary(patient_id)
            if method == "POST" and rest == ["transcribe"]:
                return 200, recordings.transcribe(who, patient_id, self.raw_body)
            if method == "POST" and rest == ["drafts"]:
                return 200, recordings.create_draft(who, patient_id, self.body())
            if method == "GET" and rest == ["draft"]:
                return 200, recordings.get_draft(who, patient_id)
            if method == "POST" and rest == ["draft", "accept"]:
                return recordings.accept_draft(who, patient_id, self.body(),
                                               lambda base, plan: store.save(patient_id, base, plan, fill, "nurse", enable_watch_out=True))
            if method == "DELETE" and len(rest) == 2 and rest[0] == "draft":
                return 200, recordings.discard_draft(who, patient_id, rest[1])
            if rest[:1] in (["headset"], ["devices"], ["invites"]):
                accounts.require_nurse(who, patient_id)
                if method == "GET" and rest == ["devices"]:
                    return 200, accounts.devices(patient_id)
                if method == "DELETE" and len(rest) == 2 and rest[0] == "devices" and re.fullmatch(r"[0-9a-f]{16}", rest[1]):
                    return 200, accounts.remove_devices(patient_id, device_id=rest[1])
                if method == "POST" and rest == ["headset"]:
                    return 200, accounts.claim_headset(who, patient_id, self.body())
                if method == "DELETE" and rest == ["headset"]:
                    return 200, accounts.remove_devices(patient_id, "headset")
                if method == "POST" and rest == ["invites"]:
                    return 200, accounts.create_invite(who, patient_id)
            raise ApiError(404, "Not found")

    return ThreadingHTTPServer((host, port), Handler)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--host", default="0.0.0.0", help="0.0.0.0 lets the iPhone reach it on the LAN")
    parser.add_argument("--port", type=int, default=int(os.environ.get("PORT", "8770")), help="Cloud Run sets PORT")
    parser.add_argument("--store", choices=["sqlite", "firestore"], default=os.environ.get("CARE_PLAN_STORE", "sqlite"))
    parser.add_argument("--db", default=str(DEFAULT_DB), help="SQLite file (--store sqlite)")
    parser.add_argument("--reset-demo", action="store_true", help="delete all versions of 'james' and seed the burn demo again")
    args = parser.parse_args()

    store = FirestoreStore() if args.store == "firestore" else SqliteStore(args.db)
    store.seed(DEMO_PATIENT, demo_plan(), reset=args.reset_demo)
    api_key = os.environ.get("GEMINI_API_KEY", "").strip()
    model = os.environ.get("CARE_PLAN_MODEL", DEFAULT_MODEL).strip()
    token = os.environ.get("CARE_PLAN_TOKEN", "").strip()
    admin_token = os.environ.get("CARE_PLAN_ADMIN_TOKEN", "").strip()
    fill = (lambda items: gemini_fill(items, api_key, model)) if api_key else (lambda items: {})
    complete = (lambda system, parts, schema: planner.gemini_json(system, parts, schema, api_key, model)) if api_key else None
    server = create_server(args.host, args.port, store, fill, token, admin_token, complete)
    print(f"Care-plan server on port {args.port}, storage: {args.store}", flush=True)
    print("Demo token: " + ("required" if token else "off (CARE_PLAN_TOKEN not set, the demo patient is open)"), flush=True)
    print("Admin token: " + ("set" if admin_token else "not set (manage.py cannot add nurses or patients)"), flush=True)
    print("AI: " + (model if api_key else "off (GEMINI_API_KEY not set: plain Watch-out fallback, no recordings)"), flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
