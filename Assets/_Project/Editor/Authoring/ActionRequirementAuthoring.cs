using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HomeCare.Procedures;
using HomeCare.Procedures.Actions;
using Newtonsoft.Json.Linq;

namespace HomeCare.Authoring
{
    public static class ActionRequirementAuthoring
    {
        public static async Task<ActionProcedure> Decompose(Func<string, string, string, Task<string>> complete, string instruction, string goal, CancellationToken cancellation)
        {
            var input = new JObject { ["procedure_title"] = goal, ["original_instruction"] = instruction };
            for (int attempt = 0; ; attempt++)
            {
                cancellation.ThrowIfCancellationRequested();
                string json = await complete(RequirementsPrompts.DecomposeActions, input.ToString(), ActionProcedureJson.GraphSchema);
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    if (ActionProcedureJson.Object(json).Descendants().OfType<JProperty>().Any(p => p.Name.StartsWith("vqa_", StringComparison.OrdinalIgnoreCase)))
                        throw new ArgumentException("Visual questions belong to requirements generation, outside the task graph.");
                    var graph = ActionProcedureJson.Parse(json, false);
                    if (graph.instruction != instruction) throw new ArgumentException("The model changed the original instruction.");
                    if (graph.steps.SelectMany(s => s.actions).Any(a => a.process_reviews.Length > 0 || a.attempt_conditions.Length > 0))
                        throw new ArgumentException("Process reviews and attempt conditions belong to requirements generation, not the task graph.");
                    if (graph.steps.Any(s => s.dependencies.Length != 0 ||
                        s.actions.Any(a => a.dependencies.Length != 0 || a.conditional_dependencies.Length != 0)))
                        throw new ArgumentException("Encode the prescribed order in the Step and Action lists, with no dependency edges.");
                    graph.linear_execution = true;
                    graph.task_goal = goal;
                    return graph;
                }
                catch (Exception error) when (attempt < 2 && (error is ArgumentException || error is Newtonsoft.Json.JsonException))
                {
                    input["previous_response"] = json;
                    input["review_feedback"] = new JArray("Correct the entire ordered plan, preserving source content: " + error.Message);
                }
            }
        }

        public static async Task<ActionProcedure> Enrich(Func<string, string, string, Task<string>> complete, ActionProcedure graph, string nursePrior,
            Action<string> progress, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            var snapshot = ActionProcedureJson.Parse(ActionProcedureJson.Serialize(graph), false);
            var batches = new List<string>();
            var actions = snapshot.steps.SelectMany(s => s.actions).ToArray();
            var positions = actions.Select((a, index) => new { a.action_id, index })
                .ToDictionary(a => a.action_id, a => a.index);
            var stepsById = snapshot.steps.ToDictionary(s => s.step_id);
            foreach (var step in snapshot.steps)
            {
                foreach (var a in step.actions)
                {
                    var prerequisites = a.dependencies.Concat(a.conditional_dependencies.Select(d => d.action_id))
                        .Concat(step.dependencies.SelectMany(id => stepsById[id].actions).Select(x => x.action_id));
                    if (prerequisites.Any(id => positions[id] >= positions[a.action_id]))
                        throw new ArgumentException("A legacy prerequisite occurs later in the plan. Run Stage 1 again to generate a valid ordered sequence.");
                    a.dependencies = Array.Empty<string>();
                    a.conditional_dependencies = Array.Empty<ConditionalActionDependency>();
                    a.attempt_conditions = Array.Empty<AttemptCondition>();
                    a.completion_boundary_review = null;
                }
                step.dependencies = Array.Empty<string>();
            }
            snapshot.linear_execution = true;
            var orderedPlan = ActionProcedureJson.TaskGraph(snapshot);
            for (int i = 0; i < actions.Length; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                var action = actions[i];
                progress?.Invoke($"Checks for {action.action_id} ({i + 1}/{actions.Length})…");
                var request = JObject.FromObject(new { original_instruction = snapshot.instruction, task_graph = orderedPlan,
                    nurse_prior = string.IsNullOrWhiteSpace(nursePrior) ? null : nursePrior, requested_action_id = action.action_id });
                string schema = ActionProcedureJson.LinearUpdateSchema(action);
                for (int attempt = 0; ; attempt++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    string json = await complete(RequirementsPrompts.GenerateActionRequirements, request.ToString(), schema);
                    cancellation.ThrowIfCancellationRequested();
                    try
                    {
                        var response = ActionProcedureJson.Object(json);
                        if (response.Descendants().OfType<JObject>().Any(o => (string)o["source"] == "author_edit"))
                            throw new ArgumentException("author_edit is reserved for actual edits in the authoring window, not model-generated claims.");
                        if (response.Descendants().OfType<JObject>().Any(o =>
                            o["source"] != null && (string)o["source"] != "explicit_instruction" && (string)o["source"] != "expert_prior"))
                            throw new ArgumentException("Every generated check must quote the instruction or an actually supplied nurse note.");
                        foreach (var obj in response.Descendants().OfType<JObject>().Where(o => (string)o["source"] == "expert_prior"))
                            if (string.IsNullOrWhiteSpace(nursePrior) || string.IsNullOrWhiteSpace((string)obj["source_reference"]) || !nursePrior.Contains((string)obj["source_reference"]))
                                throw new ArgumentException("The model cited expert knowledge not present in the supplied nurse prior.");
                        if (response.Descendants().OfType<JProperty>().Any(p => p.Name.StartsWith("evidence", StringComparison.OrdinalIgnoreCase)))
                            throw new ArgumentException("The model added an observation specification to the no-specification format.");
                        var normalized = ActionProcedureJson.NormalizeLinearUpdate(response, action);
                        ActionProcedureJson.ValidateGeneratedQuestions(normalized);
                        ActionProcedureJson.ValidateAssistanceDrafts(normalized, snapshot.instruction, nursePrior);
                        ActionProcedureJson.ReadProcessReviews(normalized["action_updates"][0], snapshot.instruction);
                        batches.Add(normalized.ToString());
                        break;
                    }
                    catch (Exception error) when (attempt < 2 && (error is ArgumentException || error is Newtonsoft.Json.JsonException))
                    {
                        request["previous_response"] = json;
                        request["review_feedback"] = new JArray("Correct the actual JSON fields: " + error.Message);
                        progress?.Invoke("Correcting an invalid authoring response (attempt " + (attempt + 2) + "/3)…");
                    }
                }
            }
            return ActionProcedureJson.Merge(snapshot, batches);
        }

        public static IEnumerable<(VisualQuestion item, string kind)> VisualChecks(ProcedureAction action)
        {
            foreach (var q in action.preconditions) yield return (q, "precondition");
            foreach (var q in action.postconditions) yield return (q, "postcondition");
            foreach (var q in action.error_criteria) yield return (q, "error_compliance");
            foreach (var q in action.attempt_conditions) yield return (q, q.kind);
            foreach (var q in action.process_reviews.Where(r => r.mode == ProcessReview.ViolationOnly)) yield return (q, q.mode);
        }

        // Work on a copy so even a malformed last batch cannot partially rewrite the open plan.
        public static async Task<ActionProcedure> FillMissingQuestions(Func<string, string, string, Task<string>> complete,
            ActionProcedure plan, Action<string> progress, CancellationToken cancellation)
        {
            var copy = ActionProcedureJson.Parse(ActionProcedureJson.Serialize(plan));
            async Task Fill(string context, IEnumerable<(VisualQuestion item, string kind)> checks)
            {
                var targets = checks.Where(x => string.IsNullOrEmpty(x.item.vqa_question))
                    .Select((x, i) => new { id = "Q" + (i + 1), x.kind, check = x.item }).ToArray();
                if (targets.Length == 0) return;
                var byId = targets.ToDictionary(x => x.id, x => x.check);
                var request = JObject.FromObject(new { context, checks = targets });
                var schema = ActionProcedureJson.QuestionSchema(byId.Keys.ToArray());
                for (int attempt = 0; ; attempt++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    progress?.Invoke($"Drafting {targets.Length} visual questions · {context}");
                    var json = await complete(RequirementsPrompts.FillVisualQuestions, request.ToString(), schema);
                    cancellation.ThrowIfCancellationRequested();
                    try
                    {
                        var response = ActionProcedureJson.Object(json);
                        if (response.Count != 1 || !(response["questions"] is JArray rows) || rows.Count != targets.Length)
                            throw new ArgumentException("Return exactly one question for each requested ID.");
                        var answers = new Dictionary<string, string>();
                        foreach (var row in rows)
                        {
                            if (!(row is JObject item) || item.Count != 2 || item["id"]?.Type != JTokenType.String ||
                                !byId.ContainsKey((string)item["id"]) || item["vqa_question"]?.Type != JTokenType.String ||
                                !ActionProcedureJson.IsSingleQuestion((string)item["vqa_question"]))
                                throw new ArgumentException("Supply only the given id and one vqa_question ending in ? for each check.");
                            answers.Add((string)item["id"], (string)item["vqa_question"]);
                        }
                        foreach (var pair in answers) byId[pair.Key].vqa_question = pair.Value.Trim();
                        return;
                    }
                    catch (Exception error) when (attempt < 2 && (error is ArgumentException || error is Newtonsoft.Json.JsonException))
                    {
                        request["previous_response"] = json;
                        request["review_feedback"] = error.Message;
                    }
                }
            }
            foreach (var a in copy.steps.SelectMany(s => s.actions))
                await Fill(a.instruction, VisualChecks(a));
            await Fill("Shared execution rules", copy.procedure_error_criteria.Select(q => ((VisualQuestion)q, "error_compliance")));
            return copy;
        }
    }

}
