using System;
using System.IO;
using System.Linq;
using HomeCare.Guidance;
using HomeCare.Procedures;
using HomeCare.Procedures.Actions;
using Newtonsoft.Json.Linq;

namespace AHC.VR.EditorTools
{
    public static class ActionObjectGuidanceChecks
    {
        [UnityEditor.MenuItem("AHC/Checks/Action object guidance")]
        public static void RunBatch() => UnityEngine.Debug.Log("Action object guidance: " +
            Run("Assets/_Project/Content/Procedures") + " checks passed.");

        // This suite needs Unity types for the real detection protocol, but does not call engine/native methods.
        public static int Run(string directory)
        {
            int count = 0;
            Action<bool, string> check = (ok, name) => { if (!ok) throw new Exception("Object guidance: " + name); count++; };
            var wound = ActionProcedureJson.Parse(File.ReadAllText(Path.Combine(directory, "wound_action_requirements.json")));
            var a = wound.steps.SelectMany(s => s.actions).Single(x => x.action_id == "A4");
            var cue = new ActionObjectGuidance(a);
            string item = a.materials[0], target = a.targets[0];
            Func<bool, DetectionResult> response = foundTarget => new DetectionResult
            {
                visual_type = "apply_to_target", guidance_text = "Invented care advice", caution = "Invented warning",
                hint = "Apply antibiotics", timer_seconds = 100,
                objects = new System.Collections.Generic.List<DetectedObject>
                {
                    new() { query = item, label = "Invented label", found = true, role = "use", box_2d = new[] { 100, 100, 300, 300 } },
                    new() { query = target, label = "Invented target", found = foundTarget, role = "target", box_2d = new[] { 500, 500, 800, 800 } }
                }
            };
            var result = ObjectDetectionGuidance.PrepareActionGuidance(response(true), cue);
            check(result.objects.Count == 2 && result.visual_type == "apply_to_target", "visible item and target retain placement guidance");
            check(result.guidance_text == a.instruction && result.caution == cue.Caution && result.timer_seconds == 0,
                "model-generated care text, warnings and timers cannot replace the reviewed instruction");
            check(result.hint == cue.FallbackHint && result.objects.All(o => o.label == o.query),
                "invented hint and labels are replaced by source-grounded text");
            var simple = new ActionObjectGuidance(new ProcedureAction { action_id = "T0", instruction = "Place gauze over the marked target.",
                original_text = "Place gauze over the marked target." });
            check(simple.ResolveHint("over the marked target") == "over the marked target", "a short source quotation can be a contextual chip");
            result = ObjectDetectionGuidance.PrepareActionGuidance(response(false), cue);
            check(result.objects.Count == 1 && result.visual_type == "highlight" && result.Target == null,
                "an unseen target yields an item outline and card without an arrow");
            var missingItem = response(true); missingItem.objects[0].found = false;
            result = ObjectDetectionGuidance.PrepareActionGuidance(missingItem, cue);
            check(result.objects.Count == 1 && result.visual_type == "highlight" && result.Primary == null && result.hint == "Action target",
                "target-only guidance cannot invent an arrow source");
            var unrelated = response(true); unrelated.objects[1].query = "an unrelated body part";
            result = ObjectDetectionGuidance.PrepareActionGuidance(unrelated, cue);
            check(result.Target == null && result.visual_type == "highlight", "an unrequested target cannot receive a movement arrow");
            var noObjects = response(false); noObjects.objects[0].found = false;
            result = ObjectDetectionGuidance.PrepareActionGuidance(noObjects, cue);
            check(result.objects.Count == 0 && result.visual_type == "none", "no clear objects means no anchored cues");
            check(!cue.AllowsArrow("highlight", item, target) && !cue.AllowsArrow("move_to_target", target, item),
                "an arrow requires movement intent and the correct object roles");
            var same = wound.steps.SelectMany(s => s.actions).Single(x => x.action_id == "A6");
            var bagCue = new ActionObjectGuidance(same);
            check(!bagCue.AllowsArrow("move_to_target", "zip bag", "zip bag"), "closure does not draw an arrow from an object to itself");
            var duplicate = new DetectionResult { visual_type = "move_to_target", objects = new System.Collections.Generic.List<DetectedObject>
            {
                new() { query = "zip bag", role = "use", found = true },
                new() { query = "zip bag", role = "target", found = true }
            } };
            result = ObjectDetectionGuidance.PrepareActionGuidance(duplicate, bagCue);
            check(result.objects.Count == 1 && result.visual_type == "highlight", "source/target aliases do not create duplicate markers");
            var guarded = new ActionObjectGuidance(new ProcedureAction { action_id = "T1", instruction = "Place tape without touching the red area.",
                original_text = "Place tape without touching the red area.", associated_constraints = new[] { "without touching the red area" } });
            check(guarded.ResolveHint("touching the red area") == guarded.FallbackHint && guarded.Caution == "without touching the red area",
                "constraints remain visible and cannot become an abbreviated positive instruction");
            var conditional = new ActionObjectGuidance(new ProcedureAction { action_id = "T2", instruction = "If the source condition holds, use the pad.",
                original_text = "If the source condition holds, use the pad.", applicability_condition = "the source condition holds" });
            check(conditional.ResolveHint("use the pad") == conditional.FallbackHint, "conditional hints cannot drop the source guard");

            var tabletop = ActionProcedureJson.Parse(File.ReadAllText(Path.Combine(directory, "tabletop_action_requirements.json")));
            var legacyAction = tabletop.steps[0].actions[0]; var legacyCue = new ActionObjectGuidance(legacyAction);
            check(!legacyCue.HasNamedObjects && legacyCue.AllowsObject("blue pad", "use") && legacyCue.AllowsObject("tray", "target"),
                "older plans can explicitly locate objects quoted from their action text");
            check(!legacyCue.AllowsObject("scissors", "use") && !legacyCue.AllowsObject("tray", "context"),
                "older plans do not acquire unmentioned tools or background clutter");
            var step = new ProcedureStep { id = a.action_id, instruction = a.instruction };
            var request = JObject.Parse(DetectionProtocol.CreateRequest(new ProcedureRequirements { procedure_title = "Test" }, step,
                cue.Request, cue.Names, new byte[] { 1 }, "project-backend", actionGuidance: true));
            var schemaNames = (JArray)request["response_format"]["schema"]["properties"]["objects"]["items"]["properties"]["query"]["enum"];
            check(schemaNames.Values<string>().SequenceEqual(cue.Names), "the model schema pins object queries to the action's named items/targets");
            check(((string)request["system_instruction"]).Contains(ActionObjectGuidance.PromptRules),
                "action constraints are system instructions, separate from the user's object request");
            check((int)request["response_format"]["schema"]["properties"]["objects"]["items"]["properties"]["box_2d"]["items"]["maximum"] == 1000,
                "the action-guidance schema bounds normalized coordinates");
            var invalidBox = response(true); invalidBox.objects[0].box_2d[0] = -100;
            string invalidText = ActionProcedureJson.Serialize(new { invalidBox.visual_type, invalidBox.guidance_text, invalidBox.caution,
                invalidBox.hint, invalidBox.timer_seconds, objects = invalidBox.objects.Select(o => new { o.query, o.label, o.found, o.role, o.box_2d }).ToArray() });
            var envelope = new JObject { ["status"] = "completed", ["steps"] = new JArray(new JObject
            { ["type"] = "model_output", ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = invalidText }) }) };
            var invalidParsed = DetectionProtocol.Parse(envelope.ToString(), strictBoxes: true);
            check(!invalidParsed.objects[0].found, "out-of-range boxes are rejected before coordinate clamping");
            var inventoryNames = new[] { "Gloves", "Clean towel", "Cotton swab", "Soap" };
            var inventory = JObject.Parse(DetectionProtocol.CreateInventoryRequest("Burn Care", inventoryNames, new byte[] { 1 }));
            var inventoryInput = JObject.Parse((string)inventory["input"][0]["text"]);
            check(inventoryInput["current_step"].Type == JTokenType.Null && inventory["input"].Count(i => (string)i["type"] == "image") == 1 &&
                inventoryInput["items_named_in_step"].Values<string>().SequenceEqual(inventoryNames),
                "supply search takes one scene before any action");
            check(inventory["response_format"]["schema"]["properties"]["objects"]["items"]["properties"]["query"]["enum"]
                .Values<string>().SequenceEqual(inventoryNames), "global scan query names stay within the active batch");
            var repeated = new[] { "gloves", "Soap", "Soap", "other" };
            envelope["steps"][0]["content"][0]["text"] = ActionProcedureJson.Serialize(new {
                objects = repeated.Select(query => new { query, found = true, box_2d = new[] { 50, 80, 100, 190 } }).ToArray()
            });
            var validInventory = DetectionProtocol.InventoryMatches(DetectionProtocol.Parse(envelope.ToString(), strictBoxes: true), inventoryNames).ToArray();
            check(validInventory.Length == 1 && validInventory[0].query == "Gloves" && validInventory[0].label == "Gloves",
                "duplicates, omitted items and unrequested names never become inventory markers");
            check(!DetectionProtocol.InventoryMatches(invalidParsed, new[] { invalidParsed.objects[0].query }).Any(),
                "invalid coordinates remain unconfirmed during preparation");
            var legacyRequest = JObject.Parse(DetectionProtocol.CreateRequest(null, step, "find an item", cue.Names, new byte[] { 1 }, "project-backend"));
            check((string)legacyRequest["system_instruction"] == DetectionProtocol.Prompt &&
                legacyRequest["response_format"]["schema"]["properties"]["objects"]["items"]["properties"]["query"]["enum"] == null,
                "the V2 request keeps its existing open query contract");
            var inspect = new ActionObjectGuidance(wound.steps.SelectMany(s => s.actions).Single(x => x.action_id == "A3"));
            check(inspect.HasNamedObjects && inspect.Items.Length == 0 && inspect.Targets.Length > 0,
                "target-only inspection actions can request a card without supply preconditions");
            var session = new ActionRequirementSession(wound); var phase = session.Phase;
            ObjectDetectionGuidance.PrepareActionGuidance(response(true), cue);
            check(session.Phase == phase && !session.CanAdvance && !session.History.Any(),
                "spatial localization does not confirm an execution check or progress the procedure");
            return count;
        }
    }
}
