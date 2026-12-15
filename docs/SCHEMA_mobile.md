# Mobile app ↔ action_requirements_v1

Status: implemented in the integrated Unity editor, care-plan server and mobile app. Read with `HANDOFF_mobile.md` for the original design handoff.

The server stores `action_requirements_v1` JSON. The phone reads and writes the same JSON. There is no mapping layer. The format and its checks are defined in `ActionProcedure.cs` and `ActionProcedureJson.cs`. Unity can publish a saved JSON through **AHC → Cloud Plan → Publish JSON…**, or save and open publication from **Requirement Generation**.

## Decisions (2026-11-24)

1. **New "Watch out" items.** The nurse writes one sentence. The server asks the AI to fill in `error_type`, `violation_condition` and `related_requirement_ids`. The nurse's sentence goes into `compliance_condition` unchanged.
2. **Supplies and "Call the nurse if".** Both are added to the same JSON as optional fields. Newtonsoft ignores unknown fields, so the headset needs no change.
   - `supplies`: a top-level array, same shape as the older procedure JSON: `[{ itemId, displayName, keywords[] }]`. The nurse edits only `displayName`, on N10. The server derives `itemId` and `keywords`.
   - "Call the nurse if" comes from the action that tells the patient to call the nurse, for example `A11` in the burn case. That action gets an optional flag, `"notify_nurse": true`, set by the server.
     - The red card on N3 and P2 shows the flagged action's `applicability_condition`.
     - Editing the card edits that action.
     - The text is stored only once, so there is no `completion_note` field.
3. **Scope.** The phone only reviews and edits. Turning an instruction into a plan stays on VR or the PC (`ActionRequirementsWindow`). The phone does not add or delete steps or actions.

## UI ↔ JSON

| UI | JSON |
|---|---|
| Action card text / What to do | `actions[].instruction` |
| Recording quote (N4) | `original_text` (read-only) |
| Before | `preconditions[].condition` |
| Done when | `postconditions[].condition` |
| Watch out | `error_criteria[].compliance_condition` |
| Only if … | `applicability_condition` |
| Caregiver confirms | `manual_completion_required` |
| Please review / yellow note | any `requires_expert_review: true` |
| Safety Rules (N3) | `procedure_error_criteria[]` |
| Call the nurse if (N3, P2) | the action with `notify_nurse: true` |
| Supplies (N2, P1, N10) | `supplies[]` |
| Report "Not needed" | session result `not_applicable` |

## Rules the server checks on save

The headset rejects a file that fails `ActionProcedureJson.Validate`. The server runs the same checks before it stores a new version, and the phone's UI keeps the nurse from breaking them:

- **Nurse edits.** A requirement or criterion the nurse adds or rewrites gets `source: "author_edit"` and a non-empty `source_reference`. The headset already accepts `author_edit`, so it needs no change.
- **Review flag.** When the nurse saves, `requires_expert_review` is cleared on every item the nurse has seen. An item with `source: "inferred"` must keep the flag, so the server changes its source to `author_edit` when it clears the flag.
- **Caregiver confirms vs Done when.** `manual_completion_required: true` is allowed only on an action with no postconditions. An action with no postconditions must have it set to `true`. In N4:
  - Turning the switch on asks to remove the Done-when items.
  - Removing the last Done-when item turns the switch on.
  - Turning the switch off brings back "+ Add a done-when check", and Save needs at least one.
  - Figma (done 2026-11-24):
    - N4's switch hint now says that turning it on removes the Done-when checks.
    - The new frame **N4b** shows the switch on: the Done-when list is replaced by a "No photo check" note.
    - The rule is written in a note under N4b.
- **Shared rules.** A shared rule in `procedure_error_criteria` must not repeat the text of an action's own check, or the headset rejects the file.
- **Ids.** `requirement_id` and `criterion_id` must be unique. The server assigns them.
- **Original text.** `original_text` must quote `instruction` exactly. The phone never edits either one.

## Server API (used by `MobileApp/src/api/client.ts` and the Unity publisher)

The server stores every version. The phone only reads the latest and writes a new one.

- `GET /api/patients/:id/plan` returns the latest `PlanVersion`:
  `{ patient_id, version, updated_at, updated_by: "ai" | "nurse", plan, changed_step_ids }`.
- `PUT /api/patients/:id/plan` with `{ base_version, plan, updated_by? }` checks the plan (rules above), asks the AI to fill in new Watch-out items and supply `itemId` / `keywords`, stores it as `version + 1` and returns the new `PlanVersion`. `updated_by` accepts `"ai"` (Unity publication) or `"nurse"` (default for existing phone clients). It is a source label, not an authorization or review decision: publishing does not clear expert-review flags. If `base_version` is not the latest, it answers `409`. Unknown patients return `404`.
- `changed_step_ids` lists the steps that differ from the previous version. The patient app marks them "Updated".
- The headset loads `plan` from the latest version at the start of a session.

## Nurses, patients and devices

The server gives every patient a random id and decides what each token may do (`CarePlanServer/accounts.py`). Phone and headset never match each other directly; both point at the same patient on the server.

| Token | Who | May do |
|---|---|---|
| Demo (`CARE_PLAN_TOKEN`) | demo builds, Unity publisher | read and save `james` only |
| Nurse session | signed-in nurse, 30 days | read and save assigned patients, pair headsets, invite phones |
| Device | a paired headset or joined phone | read one patient's plan |
| Admin (`CARE_PLAN_ADMIN_TOKEN`) | `manage.py` on a PC | add nurses and patients, read and save any plan. Never put it in an app build. |

A patient that is not yours answers `404`, the same as one that does not exist. Only hashes of tokens and passwords are stored.

| Request | Who | Result |
|---|---|---|
| `POST /api/auth/nurse` `{email, password}` | anyone | `{token, nurse}`. 5 wrong tries per email in 15 minutes. |
| `POST /api/auth/sign-out` | nurse, device | ends the session, or leaves the patient |
| `GET /api/me/patients` | nurse | assigned patients with `needs_review`, `headset_paired` |
| `GET /api/patients/:id` | anyone allowed to read | name, note, nurse, plan title, version |
| `GET /api/patients/:id/devices` | nurse | `{headset, phones}` |
| `POST /api/pairing/headset` `{device_name}` | headset | `{code, secret, expires_in}`. The code lasts 5 minutes and works once. |
| `GET /api/pairing/headset` (bearer = `secret`) | headset | `waiting`, `expired`, or `paired` with the patient. Once paired, `secret` is the headset's token. |
| `POST /api/patients/:id/headset` `{code}` | nurse | pairs the headset. One per patient; a headset's earlier pairing ends. |
| `DELETE /api/patients/:id/headset` | nurse | unpairs |
| `POST /api/patients/:id/invites` | nurse | `{code}`, 24 hours, works once. A new one replaces an unused one. |
| `POST /api/invites/preview`, `/accept` `{code}` | patient phone | who it is for, then `{token, patient}` |
| `DELETE /api/patients/:id/devices/:device` | nurse | removes a joined phone or the headset |
| `POST /api/admin/nurse-invites` `{email, name, unit}` | admin | `{code}`, 7 days, works once. Nobody can register without one. |
| `POST /api/nurse-invites/preview` `{code}`, `/accept` `{code, password}` | invited nurse | who it is for, then `{token, nurse}`. For an existing email it sets a new password and ends old sessions. |
| `POST /api/admin/nurses`, `/api/admin/patients` | admin | used by `manage.py` |

The QR code on N14 holds `ahc-invite:ABCD-2345`.

**Headset.** A paired headset opens on "Is this the right patient?" before every session. It never uses the bundled demo plan for a real patient: without the server or a saved copy of that patient's plan it cannot start. On `401` it forgets the pairing and deletes the saved copy; pairing with someone else deletes it too. A headset that stays offline keeps its saved copy until it is online again. Reports of a paired patient go in `ActionFlowReports/<patient id>/` with `patient_id` and `plan_version`; demo reports stay in `ActionFlowReports/` with `demo: true`.

**James Carter demo.** Always available on phone and headset without a sign-in or pairing. It never appears in a signed-in nurse's list, has no Devices tab, and cannot be paired or invited.

## Recording an instruction

The nurse records on a paired headset. After recording, the headset automatically requests transcription and plan generation. The generated plan appears on the nurse's Instruction tab. Choosing **Publish care plan** makes it the active plan for the patient.

1. Headset: 16 kHz mono WAV from the microphone, up to 5 minutes, kept in memory only.
2. `POST /api/patients/:id/transcribe` (audio) returns `{transcript, title}`. The server refuses recordings without speech before asking the AI, because on silence it invents sentences. The audio is not stored.
3. The headset sends `{transcript, title}` to `POST /api/patients/:id/drafts`. The server generates an ordered plan in two stages and stores it. Supplies come from the tools and materials the Actions name.
4. The phone loads `GET .../draft` and displays **Before** (trigger and readiness), **Done when** (visual completion and manual confirmations), and **Watch out** (observable violations). Publishing calls `POST .../draft/accept` with `{id, base_version}` and enables the plan's **Watch out** rules on the headset. Discarding calls `DELETE .../draft/:id`.
5. In an action editor, **Add custom Watch out** adds a nurse-authored description of a visible violation for that action. **Publish changes** calls `PUT .../plan` and enables both generated and nurse-authored **Watch out** rules in the new version.

Who may record: the paired headset and the patient's nurse, not a patient phone and not the James demo. Limits per device and hour: 12 transcriptions, 6 plans. One draft per patient, the newest.

The prompts in `CarePlanServer/prompts/` are copies of `RequirementsPrompts.cs`. After changing the C# prompts run `python CarePlanServer/sync_prompts.py`; a test fails while they differ. Changes to the C# schemas or `Merge` have to be repeated in `planner.py` by hand.

The plan keeps spoken prohibitions in `associated_constraints`. The phone shows the observable, action-specific violations generated from them under **Watch out**.
