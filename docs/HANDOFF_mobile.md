# Handoff: mobile app (nurse + patient)

Read this first when continuing the mobile work on the Mac.

## Goal

Make a real iPhone app for the nurse and the caregiver/patient. Data has to round-trip between the headset and the phone:

```
VR (nurse records an instruction)
  → AI breaks it into steps
  → server (a database on the Windows PC stands in for the cloud for now)
  → mobile app: nurse reviews and edits, then saves
  → server keeps the new version
  → VR loads the latest version at the start of the next care session
```

Not built yet: uploading from VR to the server. Build the server and the mobile side first. The PC database only simulates the cloud; later, only the server address should change.

## Who does what

| Machine | Work |
|---|---|
| Windows PC | Unity project, Quest 3 (USB + `adb reverse`), the local server/database |
| Mac | Mobile app development, testing on the iPhone (same Wi‑Fi as the PC) |

The iPhone reaches the PC server through the PC's LAN IP. The Windows firewall must allow the server's port.

## Design (do this before code)

Figma: https://www.figma.com/design/GU8zPMFbqZ5GcQEkh7LylF/Assisted-Home-Care (page **Mobile**)

- Nurse screens N1–N10, patient screens P1–P4, splash S0. Rule from the user: **change Figma first, then implement.**
- The screens follow the headset's V3 action-level model (`action_requirements_v1`, see below). Content is the burn case from `burn_action_requirements.json`.
- **Plain language for the nurse.** The nurse never sees error types, ids, `source`, dependencies, or the old tactic/guidance tags ("Command", "Movement"…). The program keeps them.

| Screen | What it shows |
|---|---|
| N2 Care Steps (nurse) | Supplies, then steps as collapsible cards ("2 actions"). An open step lists its actions. Each action card shows **Before** (preconditions), **Done when** (postconditions), **Watch out** (error criteria, phrased by `compliance_condition`), plus tags: **Only if …** (`applicability_condition`), **Caregiver confirms** (`manual_completion_required`). A step with an item the AI is unsure about (`requires_expert_review`) shows **Please review**. Tapping an action opens N4. |
| N3 Safety Rules (was Oversight Checklist) | Rules that hold the whole session (`procedure_error_criteria`), each editable, plus the red "Call the nurse if" card. The old Temporal / Continuous / State tags are gone: ordering is now action dependencies, and end states are now each action's Done when. |
| N4 Edit Action (was Edit Step) | The recording quote, **What to do**, then three editable lists (Before starting / Done when / Watch out) with "+ Add", a yellow note on items flagged for review, a **Caregiver confirms this action** switch, and **+ Only do this if…**. Save & sync. |
| N5 Saved | Same cards as N2, banner: saved and synced to the patient's app and the headset. |
| P1 / P2 (patient) | Read-only versions of N2 / N3. P1 marks changed steps **Updated**. |
| N6–N9, P3–P4 (feedback & report) | Unchanged, except the report stats gained a fourth count, **Not needed** (conditional actions skipped as `not_applicable`). |

- Reusable components are in the **Components · Care plan** panel left of the screens: `Condition` (Kind = Before / Done when / Watch out) and `Tag` (Kind = Only if / Caregiver confirms / Please review).

## Existing code to reuse

- `Mobile/`: React + Vite web demo of the **old** Figma screens (no backend; demo data in `src/data/demo.ts`). Good reference for styles (`src/styles.css` tokens) and the general screen structure. Its data model (`src/types.ts`: steps → actions with tactic/guidance, Temporal/Continuous/State requirements) is out of date; replace it with the action model below.
- `DemoVideo/`: Remotion video that renders `Mobile/` screens. It does not have to stay in sync.
- A first attempt that changed the UX without updating Figma is on the local Windows branch `mobile-web-old-ux`. Do not use it.

## App technology: not decided yet

- Recommended: **Expo (React Native)**. It reuses React/TypeScript. Run it on the iPhone with **Expo Go**, or build it with Xcode on the Mac (a free Apple ID allows a 7-day install on your own phone).
- Alternative: keep the web app and install it as a PWA (Safari → Add to Home Screen).
- Ask the user before starting.

Mac setup: Xcode (App Store), Node.js LTS, Git, and Expo Go on the iPhone.

## Data formats on the headset side

**Action requirements JSON (`action_requirements_v1`)**: the new V3 format, added by Kezhou on branch `feature/periodical-sampling-with-localVLM` (not merged into main yet). Examples: `Assets/_Project/Content/Procedures/{burn,wound,tabletop}_action_requirements.json`. C# model: `Assets/_Project/Runtime/Procedures/ActionProcedure.cs`.

```
schema_version, procedure_title, task_goal, instruction,
steps[]: { step_id, step_name, step_description, dependencies[],
           actions[]: { action_id, instruction, original_text,
                        dependencies[], conditional_dependencies[] {action_id, condition},
                        applicability_condition, actor[], tools[], materials[],
                        contact_media[], targets[], associated_constraints[],
                        manual_completion_required,
                        preconditions[] / postconditions[]:
                          { requirement_id, condition, source, source_reference, requires_expert_review },
                        error_criteria[]:
                          { criterion_id, error_type, violation_condition, compliance_condition,
                            applicability_condition, related_requirement_ids[], source,
                            source_reference, requires_expert_review } } },
procedure_error_criteria[] (same shape, plus relevant_action_ids[]),
context_notes[], review_notes[]
```

- `error_type` is one of `wrong_object`, `spatial_error`, `technique_error`, `measurement_error`, `timing_parameter_error`.
- Edited in Unity with **AHC → Requirement Generation** (`ActionRequirementsWindow.cs`): pick a step and action, then edit its preconditions, postconditions and error criteria, plus the shared rules. **Save & use in V3 Demo** assigns the file to the V3 scene. The mobile N4 screen is the phone version of this window.
- Run by `VRGuidanceDemo_V3.unity` (`ActionGuidanceController`, `ActionGuidanceSession`). The flow: applicability check (if conditional), then preconditions, then postconditions and error criteria together, sampled every 1 s through the bridge. The VLM is Gemini or local Qwen3‑VL‑4B, chosen in **AHC → VLM Backend**.

**Procedure JSON (older format)**: what the V1/V2 headset demos run. Example: `Assets/_Project/Content/Procedures/wound_dressing_procedure.json`.

```
procedure_title, instruction,
steps[]: { id, title, instruction, source_span,
           requirements[]: { id, category, description, source_span,
                             vqa_question, evidence_scope, observation_hint } },
supplies[]: { itemId, displayName, keywords[] },
completion_note
```

- Loaded by `Assets/_Project/Runtime/VRDemo/RealCareSession.cs`, which also reads `supplies` and `completion_note`.
- The case is switched in the Unity menu **AHC → Care Case**.

**Session report**: written by the headset after each session.

- File: `session_report.json`, under `persistentDataPath/HomeCareSessions/<session>/`.
- Shape: `Assets/_Project/Runtime/CareGuidance/SessionReport.cs`. Each step has attempts, and each attempt has per-check results (`satisfied` / `not_satisfied` / `unknown`) with reasons and photo files.
- Step `final_status` is one of `passed`, `not_met`, `not_verified`, `skipped`, `in_progress` or `not_started`.

**Shared schema: use `action_requirements_v1`.** The Figma screens were redesigned around it, so the server should store this JSON as is, and the phone should read and write it. Mapping for the UI:

| UI | JSON |
|---|---|
| Action card text / What to do | `actions[].instruction` |
| Before | `preconditions[].condition` |
| Done when | `postconditions[].condition` |
| Watch out | `error_criteria[].compliance_condition` |
| Only if … | `applicability_condition` |
| Caregiver confirms | `manual_completion_required` |
| Please review / yellow note | any `requires_expert_review: true` (clear it when the nurse saves) |
| Safety Rules (N3) | `procedure_error_criteria[]` |
| Recording quote (N4) | `original_text` |
| Report "Not needed" | session result `not_applicable` |

Still open, ask the user:
- When the nurse adds a Watch out item, who fills `error_type` and `violation_condition`? Suggested: the AI fills them from the nurse's sentence.
- Supplies and the "Call the nurse if" text are not in `action_requirements_v1` yet. They're in the older procedure JSON (`supplies`, `completion_note`). Add them to the new format, or keep them separate.
- Suggested scope: the phone only reviews and edits. Generating a plan from an instruction stays on VR or the PC.

## Related code on the PC side

- `Tools/verification_bridge.py`: the PC bridge to Gemini on port 8765 (`GET /health`, `POST /verify`). The headset reaches it through `adb reverse tcp:8765 tcp:8765`. The new server can sit next to it, for example a small HTTP server with SQLite in `Tools/`.
- On Kezhou's branch the bridge also serves a local Qwen3‑VL‑4B (via ollama). Setup: `Tools/Setup-LocalVlm.ps1`, `Tools/Start-LocalVlm.ps1`.
- `Assets/_Project/Editor/Authoring/ActionRequirementsWindow.cs` (Kezhou's branch): generates and edits `action_requirements_v1` from an instruction. `RequirementsPrototypeWindow.cs` is now the "Legacy requirements editor".
- `Assets/_Project/Runtime/VRDemo/VRDemoController.cs`: the nurse "record an instruction" flow in VR. It is still a scripted walkthrough, with no real recording or upload.

## Rules

- Never add Claude as a Git co-author in commit messages.
- Never commit `ProjectSettings/wit.config` (Wit.ai server token) or any API key. The Gemini key comes from the `GEMINI_API_KEY` environment variable.
- Commit or push only when the user asks.

## Status after the Mac session (2026-11-24)

Branch `mobile/shared-schema`.

Decided (details in `docs/SCHEMA_mobile.md`):
- App: **Expo** (React Native), in `MobileApp/`. It replaces `Mobile/`.
- Data: `action_requirements_v1`, stored as is. The phone reads and writes the same JSON.
- Optional fields added: top-level `supplies`, and `notify_nurse: true` on the action shown as "Call the nurse if". There is no `completion_note`.
- Watch-out items the nurse adds: the server's AI fills in `error_type` and `violation_condition`.
- The phone only reviews and edits. Creating a plan stays on VR or the PC.
- Nurse edits get `source: "author_edit"`, which the headset already accepts. No Unity change is needed.

Figma:
- **N4b** shows "Caregiver confirms" switched on. N4's hint explains that turning it on removes the Done-when checks, because the headset rejects an action that has both.

Built in `MobileApp/` (see its README):
- Screens S0, N1, N2/N3/N5, N4/N4b, N10, P1/P2.
- Feedback and report screens (N6–N9, P3–P4) are not built.
- The care plan is kept on the phone until a server exists. Setting `EXPO_PUBLIC_SERVER_URL` switches to the server.
- Runs in Expo Go, and as an installable web app (`npm run build:web`, then Safari → Add to Home Screen).

## Care-plan server

`CarePlanServer/` (see its README). The same code runs in two places:

- **Cloud:** Google Cloud Run + Firestore. This is the real cloud the phone and the headset use.
  - Deployed 2026-11-24.
  - Project `gen-lang-client-0884010516`, region `us-east1`, service `care-plan`, URL `https://care-plan-751280443418.us-east1.run.app`.
  - The Gemini key and the access token are Secret Manager secrets `gemini-api-key` and `care-plan-token`. Read the token with `gcloud secrets versions access latest --secret=care-plan-token`.
  - Checked end to end on the cloud: 401 without the token, read, save with Gemini fill (v2, Watch-out on A9), 409 on a stale save, and the Expo web app loading from the cloud.
- **Local:** SQLite in `CarePlanServer/data/`, for development and tests.

- `GET /api/patients/:id/plan` returns the latest `PlanVersion`. `GET /api/patients/:id/plan/procedure` returns only the plan JSON, for the headset.
- `PUT /api/patients/:id/plan` with `{ base_version, plan }`:
  - `409` when `base_version` is not the latest.
  - Completes the plan, then validates it with a Python port of `ActionProcedureJson.Validate`. `422` with the headset's reason if it would be rejected.
  - Completing the plan means:
    - New Watch-out items and shared rules get `error_type` and `violation_condition` from Gemini, with a plain fallback if Gemini is unavailable.
    - Missing or duplicate ids are numbered.
    - An `inferred` item the nurse approved becomes `author_edit`.
    - Supplies get `itemId` and `keywords`.
    - `notify_nurse` is kept, or set on the "Call your nurse" action.
  - Stores version + 1 with `changed_step_ids`. Every version is kept.
- Access: when `CARE_PLAN_TOKEN` is set, `/api` needs `Authorization: Bearer <token>`. The app sends `EXPO_PUBLIC_SERVER_TOKEN`.
- Checked: all three case files on Kezhou's branch pass the ported validation. An end-to-end save from the Expo web app against the local server worked. A save with a new Watch-out item takes about 10 s because of Gemini.

Phone → server:

```bash
EXPO_PUBLIC_SERVER_URL=<Cloud Run URL> EXPO_PUBLIC_SERVER_TOKEN=<token> npx expo start
```

Use the Cloud Run URL for the real cloud, or `http://<PC LAN IP>:8770` (no token) for the local server.

Not built yet:
- The headset loader: at session start, fetch `/api/patients/james/plan/procedure` from the Cloud Run URL with the token.
- A patient-side "seen version" for the "Updated" banner.
- Reports (N6–N9, P3–P4).

## Pairing nurses, patients and headsets (2026-11-29)

Branch `feature/patient-pairing`. Figma: Mobile page E1–E4 and N11–N14, XR page VE1–VE4.

- Server: `CarePlanServer/accounts.py` and `manage.py`. Phone: see `MobileApp/README.md`. Headset: `ActionEntryFlow.cs`, `HeadsetPairing.cs` in the V3 scene.
- Rules and API: `docs/SCHEMA_mobile.md`, "Nurses, patients and devices".
- The James Carter demo opens on phone and headset without sign-in or pairing.
- Checked on a local server: 44 server tests; the Expo web app (sign in, pair, invite, join, removed phone, demo); the V3 scene in the Editor (code, confirm, edit, offline copy, moving to another patient, unpairing, demo).
- Deployed to Cloud Run on 2026-11-29 (revision `care-plan-00004-62r`). Checked live: the demo, refused requests, sign-in lookup, and starting a pairing on Firestore. The admin token is the secret `care-plan-admin-token`. No nurses or patients except James have been added yet (`manage.py`).
- Not checked: iPhone (camera scan, keychain), Quest, and on Firestore claiming a code, invites, and nurse accounts.
- Not built: forgot password, removing a joined phone from the app, report upload, recording in VR for a paired patient.

## Hosted web app (2026-11-30)

https://home-care-app-751280443418.us-east1.run.app, see `MobileApp/README.md`. Checked live in Chrome: the demo (saved on the phone, no cloud calls), sign-in error from the cloud, QR scan with Safari's kind of scanner served from our own site, offline demo. Not checked on an iPhone. Still open: a native build (Xcode or TestFlight).

## Nurse recordings and nurse invites (2026-11-30)

- Nurse invites: an administrator makes a one-time code (`manage.py invite-nurse`); nobody can register without one. Deployed.
- Recordings: the nurse speaks on a paired headset, checks the words, and accepts the draft plan on the phone. Figma: XR page VR1–VR5, Mobile page N2c and N15. Headset: `NurseRecorder.cs`, `NurseRecordingFlow.cs`. Server: `recordings.py`, `planner.py`. Deployed (server `care-plan-00009-tif`).
- Checked: 116 server tests; end to end on a local server with real Gemini calls, a synthesized voice in place of the microphone, the V3 scene in the Editor and the web app.
- Not checked: the real microphone, Quest, iPhone, Firestore drafts, long recordings, other languages.
- Not built: showing spoken prohibitions on the headset, video or photos of the procedure (only the voice is used), live words while recording.
