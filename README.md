# Home Care Requirements Prototype

This project explores an AI-assisted augmented reality system for home healthcare procedure guidance and verification. The system converts urse-provided instructions into structured procedural requirements, provides step-by-step AR guidance, and evaluates user execution.

# Start Preperation

The main workflow is **VRGuidanceDemo + Quest Link + local Qwen/API**. Follow steps 1–3 below using the reviewed procedure already assigned to the scene. The launcher prepares missing local-model dependencies automatically; Unity and Quest Link must already be installed.

### 1. Connect the local VLM or API

1. Open **AHC → VLM Backend** in Unity.
2. Select **Qwen3-VL-4B-Instruct**, **Qwen3.5-4B**, **Molmo2-4B**, or **Gemini** (enter your model ID and API key), then click **Apply & Start**.
3. Wait for **Applied** and confirm **Running** shows `ollama / qwen3-vl:4b-instruct`. Unity is now connected to the local model.

**Additional local models.** Qwen3.5 uses Ollama's `qwen3.5:4b`, the vision-capable post-trained [Qwen/Qwen3.5-4B](https://huggingface.co/Qwen/Qwen3.5-4B) model (the official name has no `VL` or `Instruct` suffix). Molmo2 uses [allenai/Molmo2-4B](https://huggingface.co/allenai/Molmo2-4B) through Transformers. **Running** shows the selected provider and exact model ID. All scene bridge requests and Editor tools using **ProjectBackend** follow this choice. V3's **Local Only** accepts both Ollama and Molmo2 and continues to reject Gemini.

**Automatic preparation.** **Apply & Start** or `Start-LocalVlm.cmd` downloads missing dependencies and weights on the computer running the backend; no manual model download is needed. Existing caches are reused. Qwen models use the active Ollama model store (the bundled service uses `LocalVlm/models`). Molmo2 uses project-local Python packages under `LocalVlm/runtime/molmo2/` and the Hugging Face cache under `LocalVlm/huggingface/`, all git-ignored. Molmo2 first-use preparation requires access to PyPI, `download.pytorch.org`, and `huggingface.co`; it uses the official model's custom Transformers code. The image/text adapter preserves sampled-frame labels and order, requests JSON, and rejects invalid or schema-incompatible output. Raw video uploads remain unsupported by this bridge. The model weights are larger than the quantized Ollama Qwen models; GPU mode uses automatic device placement/offloading, and **Use CPU** remains available.

For command-line overrides, use `Start-LocalVlm.cmd -Provider ollama -Model qwen3.5:4b` or `Start-LocalVlm.cmd -Provider molmo2 -Model allenai/Molmo2-4B`. The override applies to that launch; save the selection in the Editor to make it the project default. `-CheckOnly` checks existing dependencies/cache without downloading or running inference. The normal startup performs a real image/JSON inference readiness check. To run offline adapter/router tests without downloading weights, use `LocalVlm/runtime/python/python.exe -m unittest discover -s Tools -p "test_*backend.py"` and `LocalVlm/runtime/python/python.exe -m unittest discover -s Tools -p "test_*bridge.py"`.

### 2. Connect the headset through Quest Link

Start a working Quest Link session on the same PC. Use OpenXR for the real headset path and disable XR Simulation for that path. Prepare the headset camera access required by the Link setup. Unity runs in the Editor and appears in the headset. There is no APK installation in this workflow.

### 3. generate a custom procedure

1. Exit Play mode, open **AHC → Requirement Generation**, and click **Legacy requirements editor…** for this original demo.
2. In **Author**, enter the nurse's instruction, keep **ProjectBackend** selected to follow the VLM Backend window, and click **Generate step requirements**. Explicit Gemini/Claude/LocalOllama overrides remain available.
3. Review the steps, requirements, VQA questions, evidence scopes, and source quotations. In **3. Edit JSON**, apply any corrections with **Validate and apply JSON**.
4. Return to **1. Author** and click **Save requirements**. Save under `Assets/_Project/Content/Procedures/` so Unity imports the JSON as a TextAsset.

# V3: Periodical Sampling with LocalVLM (`VRGuidanceDemo_V3.unity`)

V3 opens the bundled **Burn Care (6)** simulation. It works without a care-plan account or a published plan.

1. Start the PC bridge in **AHC → VLM Backend**. Select **Qwen** and click **Apply & Start**.
2. Prepare the nine simulation props shown on the start panel. Open **AHC → Open V3 Demo**, point the headset at the table and press **Play**. The default setup uses headset RGB and local inference. In the Editor, **After Step Camera → Editor Test Image** can supply a still image for an interface check.
3. Review the startup scan. **Look again** or **F** takes a fresh picture. **Begin** or **A** starts the six steps. Starting during a scan cancels it and dismisses the markers. Check the props yourself if any are unconfirmed or the scan is unavailable.
4. Show the result of each step and use **Next Action** when the visible checks pass. **Restart procedure** returns to preparation.

**What the demo checks**

`burn_care_action_requirements.json` preserves the six steps, eight visible outcome checks and closing reminder from `burn_care_procedure.json`. Each step has one Action. This case uses the static lane only. The copied VQA questions await human review. The default **Condition** mode runs immediately. The previous **Burn (actions)**, wound and tabletop examples remain selectable. Use **Cloud plan** to load a remote plan explicitly. The saved V3 scene disables automatic cloud loading.

**Supply scan**

On loading a plan or starting a new run, V3 deduplicates the named tools and materials across all Actions. Each scan uses one full image and its depth samples. The nine Burn Care props take three sequential requests of four, four and one. The scan uses the selected bridge under the same **Local Only** setting as verification. The markers describe positions at capture time and can be inaccurate. A missing match means unconfirmed. A match never satisfies an Action.

V3 issues no per-Action item searches or bounding-box requests. Authored preconditions and conditional triggers still use a single current image when present. Other plans can also use process checks, manual confirmations and violation handling. **Next Action** requires applicable prerequisites and the relevant checks. A witnessed violation blocks progression.

**Asynchronous V3 verification**

| Lane | Input | Target cadence | If the previous call is still running |
|---|---|---|---|
| Static | One new RGB image for all postconditions | 1 s | Capture the latest view when free. A request running from 1 s to 4 s is followed by a new view at 4 s. |
| Temporal | Up to four chronological hand crops for execution rules and approved visible violations | Sample every 0.5 s, submit every 2 s | Continue sampling. Select up to four evenly spaced new views including the oldest and newest available in the last five seconds. |

Each lane has one slot and may finish first. The headset disables an unused lane. **Verification Interval**, **ROI Sample Interval** and **Temporal Query Interval** set targets, not guaranteed throughput. An accepted result waits for pending process checks through its capture time. A short final window can run early. A five-second-old automatic result needs a fresh view. Pause, retry and action changes revoke both pending requests. Sampling gaps and omitted answers never prove compliance.

The temporal lane projects tracked joints into camera coordinates, pads each visible hand and combines the two regions into one crop. It expands immediately and contracts gradually. The default longest edge is 384 pixels. A single visible hand is identified in the request. No valid crop means no process image and no scene-image fallback. Keep the target and hands in view. Use the headset camera for real tracking. An Editor still photo has no matching hand poses.

**Local inference and the RTX 4080 probe**

Apply & Start uses bridge version 3. Project-launched Ollama defaults to two parallel slots unless the parent environment sets `OLLAMA_NUM_PARALLEL`. Restart an older Ollama service with that setting to change its slots. The bridge accepts one static and one temporal call at a time. Molmo2 serializes generation on its shared Transformers model. Unlabelled requests and model changes remain exclusive.

With a local model selected, run this from the project root using a full image and four chronological JPEG crops of a simulated task. Substitute your file paths.

~~~powershell
python Tools/benchmark_dual_query.py --full scene.jpg --roi r1.jpg r2.jpg r3.jpg r4.jpg --rounds 5 --seconds 20
~~~

The tool talks to the local bridge on port 8765 by default, refuses cloud routes and prints JSON. It warms up the model, then measures each lane separately, a combined prompt, simultaneous pairs and independent 1 s / 2 s schedules. Compare per-lane mean and p95 latency, successful calls and sampled whole-GPU memory. Repeated inputs may benefit from caching. This probes throughput and transport, not clinical accuracy or live headset performance.

**Nurse-reviewed error assistance**

New Action generation drafts `error_assistance` alongside each visual check. Open **Questions & guidance** in the nurse app, or edit the check in Unity. Verify the possible error, correction and supporting quote. Choose `correct_and_recheck`, `retry_action` or `human_confirmation`. Missing support leaves the correction empty and unapproved. Only a human may approve it. A change to the underlying claim clears both approvals. Question and correction edits each reset their own approval. These drafts stay in the plan. They do not change headset assistance, trigger a recovery or become evidence in a verification request.

**Detected error-criteria violations.** An error criterion defines an execution rule, checked as a positive `compliance_condition` (for example, "The red block is on the blue pad"). If the VLM returns `not_satisfied` for that rule, the application records a `rule_violation` event and blocks progression. A later compliant image does not erase this earlier violation. Choose **Retry Action** to start a new attempt of the current Action. Its local violation block and current check results are reset.

**Conditional Actions.** The preparation request uses phase `Preconditions`. An unmet authored readiness condition keeps the Action open. The start-screen inventory never blocks progression. Only an explicitly false conditional trigger permits a skip. If insufficient evidence leaves the trigger unknown, the system waits for another view or an operator decision.

**Automatic skipping is optional.** In the `ActionGuidanceSession` Inspector, **Auto Skip Not Applicable** is **off by default**, so a `not_applicable` decision waits for the user to select **Skip Action**. Enable it to advance automatically after that decision, while the app is running and unpaused and the session permits progression. 

**Verification scope.** The program supplies the current Action. Only a fresh full image may verify a postcondition. Actions without an image postcondition require **Confirm Action completed** before **Next Action**. A pending result alone does not establish an execution error.

V3 also adds a nurse review feature.

1. **Generate and upload.** In **AHC → Requirement Generation**, generate the plan and choose **Save & publish to server…**. Check the server version, then publish. For an existing JSON, use **AHC → Cloud Plan → Publish JSON…**.
2. **Nurse reviews.** Refresh the phone plan. Requirements appear under **Before**, **Done when**, **Watch out**, and **Safety Rules**. Edit as needed and choose **Save & sync** to save a new server version.
3. **Load the reviewed version.** Open V3, select **Cloud plan** before **Begin**, and confirm **Cloud plan vN** matches the nurse's saved version. If loading fails, V3 can use an offline copy or the assigned local JSON; check the source label before starting.

**Visual questions in V3**

**Generate Action requirements and criteria** drafts a yes/no question alongside each visual check in the existing generation requests. For a plan you already reviewed, use **Generate missing VQA questions** in **AHC → Requirement Generation**. This fills empty question fields in a copy, keeps existing questions and approvals, and leaves the current plan intact if a batch fails. Review the draft and save when ready.

| Check | Meaning of Yes | Example question |
|---|---|---|
| Precondition or postcondition | The state is visible in the current image | Is the blue pad on the tray? |
| Initiation or end | The ordered change is visible | Does the hand go from guiding the strap to releasing it? |
| Local or shared execution rule | The rule is followed during visible work | Is the red block on the pad while the strap is being wrapped? |
| Visible violation only | The wrong event is observed | Is the person wrapping a different strap around the block? |

In Unity, edit the question beneath the check. In the nurse app, open the patient's **Questions & guidance** to review the claim, source and meaning of Yes. Check one observable claim per question, including any quantity, exception or spatial qualifier. The format check only verifies a single question ending in `?` or `？`. A reviewer checks the meaning. Editing the wording or the underlying check resets its question approval. Human confirmation notes have no visual question.

The optional `vqa_question` and `vqa_reviewed` fields belong to each check. Generated questions start pending. Reviewing a question leaves the underlying expert review, timing approval and violation detection settings unchanged. A question-only edit does not flag the patient's step as changed.

**Choosing the V3 verification prompt**

Select **Condition** or **Atomic VQA** on the headset before **Begin**. Set the initial selection in the Unity Inspector under **Action Guidance Session → Verification Mode**. The selection stays fixed for the run. Use **Restart procedure** to return to the selection screen.

- **Condition** is the default. It uses the existing verification prompt and original checks.
- **Atomic VQA** substitutes the reviewed question for each eligible check in the request. Missing or unreviewed questions fall back individually to the original wording. Applicability and timing recovery probes retain their existing wording. If no active check has a reviewed question, the entire verification prompt stays unchanged.

Both modes use the same lane scheduling, frame selection, evidence review, `frame_ids`, `reason` and response schema. A Yes to a compliance question maps to `satisfied`. A Yes to a violation-only question maps to `observed` and can block the attempt. The panel and correction guidance continue to show the plan's original wording.

The headset shows the number of questions used by the latest Atomic VQA check. In the JSON report, each accepted verification window records `verification_mode`, `vqa_ids`, `condition_ids`, `observed_statuses`, provider, model and `bridge_round_trip_ms`. The duration covers the request to the bridge through receipt of its response, including transport. Compare the actual ID lists when evaluating mixed runs.

**Legacy plans with reviewed attempt timing**

New generation omits start and end conditions. Existing reviewed cues select the original timing workflow for that Action. Removing both cues enables the two independent lanes. The following timing and post-end correction rules apply only to those older plans.

Unity and the nurse app can review two optional visual changes for each Action. Under **Attempt timing**, describe the same interaction in an earlier view and a later view. Include either change, both, or neither.

| Condition | Earlier view | Later view |
|---|---|---|
| Initiation | The user holds the strap beside the block. | The user draws the strap around the first edge. |
| End | The hands guide the strap around the block. | The hands release the visible strap and withdraw. |

An attempt may stop before the strap is wrapped. Keep the result in **Done when**. Omit a timing cue when a pause, an occlusion or a change of grip would look the same. The optional `attempt_conditions` array stores one entry per kind (`initiation` or `end`), with `earlier`, `later`, the source quote and the human review flag. Only entries with `reviewed: true` affect the headset. Editing either view resets its flag. Regenerating requirements on an existing graph preserves its timing entries.

| Reviewed cues | What the headset checks after preparation |
|---|---|
| Neither | Independent result and hand-crop requests run when their corresponding checks exist. |
| Initiation only | `Ready` watches for initiation. `InProgress` then checks the result and execution rules together. |
| End only | `InProgress` watches for an end and checks execution rules. It makes no claim about when the attempt began. |
| Both | `Ready` watches for initiation. `InProgress` then checks the end and execution rules together. |

A directly observed transition needs two distinct frame IDs in capture order from the same window. Two successive explicit `unknown` answers on fresh multi-frame windows widen the next verification request. The headset uses the same image budget and polling interval. A clear `not_satisfied` restores the ordinary checks. An omitted verdict or failed request breaks the count.

- **Start unclear.** While still in `Ready`, check execution rules and reviewed wrong events alongside initiation. Two views showing active manipulation, or a witnessed end that includes manipulation, can establish execution. The report records `initiation_missed`. A directly witnessed wrong event can block even when the start is unclear.
- **End unclear.** Continue execution monitoring and preview the current result. Once execution is established, two successive fresh views clearly showing the reviewed disengaged state can trigger `end_inferred`. An end-only plan needs evidence of active manipulation before those two views count. An occluded or missing hand cannot establish disengagement.

Both recovery events preserve the missed transition as `unknown`. A preview, elapsed time or an uncertain answer cannot complete an Action. If the camera misses a transition, select **I started** or **I stopped**. These controls record a human timing observation. The result, dependencies and applicable rules still need confirmation.

With a reviewed end cue, `AttemptEnded` checks the result in a fresh view. The session retains execution rules from the attempt. If a rule remains unclear, confirm it only if you witnessed it, or retry. Select **Still working** to undo a premature end and resume the same attempt with fresh observations. **Retry Action** starts a separate attempt. The report associates events and observation windows with `attempt_id`.

**Error assistance and rechecking in V3**

After a confirmed or inferred end, two consecutive fresh observations contradicting the same postcondition trigger `NeedsCorrection`. Unclear evidence or a failed request interrupts the count. Without a reviewed end, a pending result stays visible as work in progress. An observed execution violation can block an attempt in either case.

The headset highlights each affected requirement and shows the highest-priority item with the earlier observation. The expected state comes from the plan. The system does not generate new care instructions.

| Situation | What happens next |
|---|---|
| A result needs correction | Show the result again. Automatic polling continues, or select **Recheck**. Each request checks the highlighted items first and all other results from the same fresh image. |
| A fresh recheck explicitly returns `unknown` | The issue stays open. Show a clearer view or use **Confirm myself** only if you can verify the result. A failed request, missing answer or repeated contradiction cannot enable this override. |
| Several results need correction | Each verified item leaves the highlighted list. All current results and required execution rules must pass before **Next Action** becomes available. |
| The attempt was still in progress | Select **Still working** to resume observation of the same attempt. This discards result approvals and records the resumption. |
| An execution violation is observed | The headset stops checking the blocked attempt and shows the rule or wrong event. **Retry Action** starts a new local attempt. A procedure-wide block persists until **Restart procedure** starts a new run. |

When process checks exist, a correction request also includes recent images from a separate correction window. These can reveal an additional violation. They cannot certify an earlier, unclear execution rule. The headset keeps one verification request per poll. No earlier verdict or explanation is sent to the model as evidence.

The JSON report stores open items in `active_assistance`, prioritized IDs and observations in `verification_windows`, and a `correction_needed` event for each repeated mismatch with both frame IDs. Each `result_corrected` event identifies the item and records either the new visual evidence or explicit human confirmation. A corrected result never erases a recorded process violation.

**Process review and violation detection in V3**

When generating Action requirements, review the optional `process_reviews` list in Unity or open the Action in the nurse app. Each item quotes the original instruction or a supplied nurse note.

| Review mode | What to look for |
|---|---|
| Visible violation only (`violation_only`) | A visible event can show a breach. Seeing no breach in sampled images cannot establish full compliance. |
| Needs human confirmation (`manual_confirmation`) | A person must assess a detail the camera cannot reliably establish. |

Approving a `violation_only` item enables detection when the headset loads that plan. Editing its wording or classification resets approval. Unreviewed entries and `manual_confirmation` notes stay out of verification. The existing `manual_completion_required` flag still controls operator completion.

The headset includes reviewed events in the existing verification request during execution and while recovering an unclear start. Without a reviewed initiation, monitoring starts after preparation. A recognized end limits evidence to the attempt. The model returns a separate `violation_observations` list. The session checks the explanation, cited frames and attempt scope.

| Observation | Effect |
|---|---|
| `observed` | Record a local violation with its supporting frame IDs, block Next and require **Retry Action**. A later normal image cannot erase it. |
| `not_observed` | The event was absent from the cited views. The interval between samples remains unverified. |
| `unknown` | The evidence was unclear or missing. Keep the observation unresolved. |

Neither `not_observed` nor `unknown` confirms compliance or independently blocks progression. Required result checks, execution rules and dependencies still apply. The session waits for pending violation observations before accepting Next or operator confirmation. Verification windows in the session report retain the observations by attempt. Older plans load without this list. Generating requirements again replaces draft reviews.

# V2: Hands-only care guidance (`VRGuidanceDemo_V2.unity`)

Code: `Assets/_Project/Runtime/CareGuidance/`. Procedure: `Content/Procedures/burn_care_procedure.json` (minor burn dressing change). Rebuild the scene objects with **Tools → Home Care → Set Up Care Guidance V2 Scene**.

| Gesture (headset) | Action |
| --- | --- |
| Point the hand ray at a panel button and pinch | Press it (the ray turns blue on a button) |
| Touch a panel button with your index fingertip | Press it (up close, the ray hides) |
| Pinch or make a fist next to an item | Pick it up (release by opening the hand) |
| Left-hand pinch in empty air for ~1 s | Bring the panel in front of you |

The dot on each index fingertip shows the hand is tracked. The top-right of the panel shows the hand-tracking state (`not seen` / `tracked` / `pinch` / `fist`), and the log prints finger curl and pinch distances every 3 s for tuning the thresholds in `HandTracking`.

On the headset, start the local bridge with USB forwarding before using **Complete & Verify** or item guidance: `powershell -ExecutionPolicy Bypass -File Tools/Start-LocalVlm.ps1 -Usb -AdbPath <path to adb.exe>`. Editor + Quest Link uses **Start-LocalVlm.cmd** without USB forwarding.

- Items that the current step mentions (keyword match on the step text against each `CareItem`) get a blue box; mentioned items missing from the scene are listed as "not found".
- Picking up an item asks Gemini (through the same PC bridge) how to use it for this step: text on the panel, a green box on the held item, and an amber box + arrow to its target. Without the bridge, it falls back to the step text.
- **Complete & Verify** runs the verification-test flow. In the Editor with no test image, it captures the virtual camera view.
- Every session writes `session_report.json` and `session_report.md` (plus per-attempt images and JSON) to `Application.persistentDataPath/HomeCareSessions/<session>/`. **Save report** on the panel (or `S` in the Editor) saves it on demand.
- Editor keys: `Enter` verify · `N` next · `R` restart · `C` recenter · `S` save report. The mouse clicks buttons and drags items.

## Full demo: guided care with detection and verification (`VRGuidanceDemo.unity`)

The caregiver flow uses the reviewed procedure assigned to `RealCareSession` (the saved scene currently uses the 4-step simple wound dressing case), camera-based requirement verification, and a session report. The nurse flow is still the scripted walkthrough. The saved scene is already configured; no setup menu is needed.

1. In **AHC → VLM Backend**, choose **Qwen** for LocalVLM or **Gemini**, then click **Apply & Start**. The demo follows this shared selection; it has no separate scene-level model choice. Connect Quest Link and open `Assets/_Project/Scenes/VRGuidanceDemo.unity`, then enter Play mode. Choose **Caregiver / patient**.
2. **Supplies on the table**: automatic supply detection is off in the saved scene. **Look again** runs it on demand; **Start** begins the procedure without waiting for it.
3. Each step: read the instruction and perform it with the work area in view. After 1 second, and at subsequent 1-second polling slots by default, the app captures a fresh image and sends only the current step's postconditions for verification. Pass / Not met / Not sure are shown per condition. Preconditions and execution constraints remain in the source procedure but are outside this demo's runtime checks. A step without any postconditions is rejected on load. A failed, uncertain or failed-network check is retried at later slots. A running capture, verification or object search skips the slot; requests are never stacked to catch up. Model latency therefore determines the actual result frequency.
4. Once every current postcondition passes in one check, the attempt is saved and the app automatically advances the UI and speaks the next instruction once. The new step starts a fresh polling interval; the final pass opens the completion screen and stops polling. Automatic retry feedback appears on screen without interrupting the step's spoken instruction. **Check step** / **Check again** still performs a manual check with the existing photo countdown and spoken feedback; a manual pass also advances automatically. **Skip** remains a presenter override and is recorded as skipped. Home, application pause and disabling the component cancel step work; old replies cannot update a new step or restarted session. Resuming waits a fresh interval.
5. The completion screen shows the care note and report path (`persistentDataPath/HomeCareSessions/<session>/session_report.md`). Each completed verification attempt records its image, requirement results, `trigger` (`automatic_poll` / `manual`), and `duration_ms` (capture/countdown through result processing).

On **AHC VR Demo → RealCareSession**, **Auto Verify** enables polling and **Verification Interval** is exposed in the Inspector, defaults to **1 second**, and accepts values of **0.1 seconds or more**. Researchers can change it before or during Play; changing it during Play restarts the polling timer using the new interval. Select Gemini or LocalVLM in **AHC → VLM Backend**; the shared bridge chooses the actual provider/model and the verification reports record the returned provenance. The saved scene uses the real passthrough camera over Link (`AfterStepCamera.captureViewCameraInEditor = false`) and hides placeholder props. To test without a headset, explicitly assign **Editor Test Image** or enable **Capture View Camera In Editor**. Automatic supply detection, per-step object detection and touch-triggered relocalization are off for this baseline; **Look again** / **Find items** remain available manually.

This baseline borrows the periodic decision cadence from [RegulAR](https://arxiv.org/abs/2608.26715). RegulAR uses a 1 fps frame window and graph state in its 5-second decision cycle. Here, each check uses one fresh image with `after_step` evidence; it does not accumulate a video window or implement graph-based action recognition. `before_step`, `whole_step`, or nonvisual requirements remain unknown when the evidence is insufficient; repeated snapshots cannot establish that a technique or constraint held throughout the step.

Run `pwsh -NoProfile -File Tools/Test-RequirementsPrototype.ps1` for the requirement, step progression and polling checks without making API calls. The polling checks also appear under **Tools → Home Care → Run Verification Polling Checks**.

| Hands | Controllers | Editor |
| --- | --- | --- |
| Hand ray + pinch, or touch a button | A check step / next · B skip (after a failed check) · X find items · Y home | → / Space next · ← back/skip · R find items · H home |

**Care cases.** **AHC → Care Case → Simple Wound Dressing (prop test)** switches the flow to `wound_dressing_procedure.json`: 4 steps (5 checks) a patient can do at home with 4 props: gloves, the practice skin pad (the wound), non-stick pads and a zip bag. A procedure file may list its own `supplies` and a `completion_note`. **AHC → Care Case → Burn Dressing** switches back.

**UI stays where it appears.** The panels are placed once, in front of the first tracked view, and do not follow the head. Labels, cards and the ghost's speech bubble turn toward the user once, when they appear, and then stay fixed.

**Voice (Meta Voice SDK + Wit.ai, free).** The guide reads its lines aloud, and you can talk to it: press **V** (Editor), click the left thumbstick, or press **Talk**, then say one sentence: "next" / "check", "find the scissors", "repeat", "skip", or "home". Setup: create a Wit.ai app (English), paste its Server Access Token in **Meta → Voice SDK → Get Started**, then run **AHC → Set Up Voice (Meta Voice SDK)**. `ProjectSettings/wit.config` holds that token and is git-ignored. Do not commit it.

This legacy demo uses exclusive bridge requests. The app waits for it (up to 60 s) instead of failing. In the Editor, turn off the console's **Error Pause**: a Pipeline/CLI timeout logs an error, and Error Pause then freezes Play mode. Screenshots of an Editor run are in `Reports/full_demo/`.

## Real-object detection (Find items)

Code: `Assets/_Project/Runtime/Detection/`. Added automatically to the V2 controller.

1. **Find items** on the panel (or `F` in the Editor) captures the passthrough frame, its camera pose, and a grid of depth samples (Quest depth API via `EnvironmentRaycastManager`).
2. Through the same PC bridge, Gemini rewrites the request into a short key-object phrase (prompt enhancement from the open-set detection study), returns `box_2d = [y_min, x_min, y_max, x_max]` (0–1000) for each object, and picks a visual type plus guidance text for the current step.
3. Each box becomes a 3D box in the room. Objects smaller than 5 cm get a pulsing dot instead. `move_to_target` / `apply_to_target` adds an arrow and a ghost box that moves to the target, and `wait` adds a countdown.

The request defaults to the items the current step names. `FindItems("any object name")` takes free text, so voice input can call it later. Inspector (`ObjectDetectionGuidance`): `testPrompt` (used by `F`), `findOnNewStep`, `defaultDistance` (used when there is no depth), `minBoxEdge`. Each request is saved in the session report with its image (`detect_step*.jpg`), boxes, 3D position, and depth source. The headset asks for the spatial data permission (`USE_SCENE`) for depth. Without it, boxes are placed at `defaultDistance`.
