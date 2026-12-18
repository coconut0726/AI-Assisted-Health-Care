using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HomeCare.Procedures;
using HomeCare.Procedures.Actions;
using Newtonsoft.Json.Linq;

namespace HomeCare.Authoring
{
    // Invoked by the existing command-line checks, without adding another Tools menu.
    public static class ActionFlowChecks
    {
        public static int Run(string directory)
        {
            int count = 0;
            Action<bool, string> check = (value, name) => { if (!value) throw new Exception("Action flow: " + name); count++; };
            Action<System.Action, string> rejects = (body, name) => { bool failed = false; try { body(); } catch (ArgumentException) { failed = true; } check(failed, name); };
            Action<System.Action, string> blocks = (body, name) => { bool failed = false; try { body(); } catch (InvalidOperationException) { failed = true; } check(failed, name); };
            Func<ActionProcedure> example = () => ActionProcedureJson.Parse(File.ReadAllText(Path.Combine(directory, "tabletop_action_requirements.json")));
            CheckSupplies(example, check, rejects, blocks);
            CheckBurnCareStart(directory, check);
            CheckProcessReviews(directory, check, rejects);
            CheckAttemptConditions(example(), check, rejects);
            CheckVisualQuestions(example(), check, rejects);
            foreach (var name in new[] { "tabletop", "burn", "wound" })
            {
                var p = ActionProcedureJson.Parse(File.ReadAllText(Path.Combine(directory, name + "_action_requirements.json")));
                check(p.steps.SelectMany(s => s.actions).All(a => a.postconditions.Length > 0 || a.manual_completion_required), name + " explicit image or manual completions");
                check(!JObject.FromObject(p).Descendants().OfType<JProperty>().Any(v => v.Name.StartsWith("evidence")), name + " no observation specification");
            }
            foreach (var name in new[] { "burn", "wound" })
                foreach (bool applies in new[] { false, true })
                {
                    var walkthrough = new ActionRequirementSession(ActionProcedureJson.Parse(File.ReadAllText(Path.Combine(directory, name + "_action_requirements.json"))));
                    for (int guard = 0; guard < 300 && !walkthrough.Completed; guard++)
                    {
                        if (walkthrough.CheckingApplicability) walkthrough.ConfirmApplicability(applies);
                        foreach (var q in walkthrough.CurrentChecks.ToArray()) walkthrough.Confirm(q.requirement_id);
                        if (walkthrough.Phase == ActionCheckPhase.Completion && walkthrough.Applicability != ActionRequirementSession.NotApplicable &&
                            walkthrough.CurrentAction.manual_completion_required && !walkthrough.ActionCompletionConfirmed)
                            walkthrough.ConfirmActionCompletion();
                        if (walkthrough.CanAdvance) walkthrough.Advance();
                    }
                    check(walkthrough.Completed && walkthrough.History.Count(h => h.event_type == "action_finished") == walkthrough.ActionCount,
                        name + " operator-confirmation walkthrough completes, conditional applicability=" + applies);
                }
            var duplicate = example(); duplicate.steps[1].actions[0].action_id = "A1";

            var editable = example();
            var editAction = editable.steps.SelectMany(s => s.actions).First(a => a.action_id == "A2");
            var added = ActionRequirementEditing.AddCondition(editable, editAction, true);
            added.condition = "The author-specified work surface is visible.";
            check(added.source == ActionRequirementEditing.AuthorSource && !string.IsNullOrEmpty(added.source_reference), "form additions have honest author provenance without fabricated source quotes");
            var editedExisting = editAction.postconditions[0]; string originalQuote = editedExisting.source_reference;
            editedExisting.condition = "The red block rests in the author-specified central region.";
            ActionRequirementEditing.MarkEdited(editedExisting, editAction.action_id);
            check(editedExisting.source == ActionRequirementEditing.AuthorSource && editedExisting.source_reference.Contains(originalQuote), "editing a generated condition retains its earlier source as history");
            string once = editedExisting.source_reference; ActionRequirementEditing.MarkEdited(editedExisting, editAction.action_id);
            check(once == editedExisting.source_reference, "repeated typing does not grow provenance endlessly");
            var editableSaved = ActionRequirementEditing.ReadyToSave(editable);
            check(ActionProcedureJson.Parse(ActionProcedureJson.Serialize(editableSaved)).steps.Length == editable.steps.Length, "form edits outside exact source wording remain loadable as author edits");
            var authorSession = new ActionRequirementSession(editableSaved);
            check(!authorSession.CanAdvance && !authorSession.History.Any(h => h.source == "human_confirmation"), "authoring a condition is never mistaken for confirming execution");
            check(!ActionProcedureJson.EnrichmentSchema.Contains(ActionRequirementEditing.AuthorSource), "model schema cannot claim author-edit provenance");

            var references = example();
            var referencedAction = references.steps.SelectMany(s => s.actions).First(a => a.action_id == "A2");
            var ruleOwner = references.steps.SelectMany(s => s.actions).First(a => a.action_id == "A3");
            var removed = referencedAction.postconditions[0];
            ruleOwner.error_criteria[0].related_requirement_ids = new[] { removed.requirement_id };
            var sharedEdit = ActionRequirementEditing.AddError(references, ruleOwner, "spatial_error", true);
            sharedEdit.violation_condition = "The author-specified spare object is inside the tray.";
            sharedEdit.compliance_condition = "The author-specified spare object is outside the tray.";
            sharedEdit.related_requirement_ids = new[] { removed.requirement_id };
            ActionRequirementEditing.RemoveCondition(references, referencedAction, removed, false);
            check(referencedAction.manual_completion_required, "removing the last image postcondition automatically enables manual completion");
            check(ruleOwner.error_criteria[0].related_requirement_ids.Length == 0 && sharedEdit.related_requirement_ids.Length == 0, "condition deletion repairs local and shared references");
            var newPost = ActionRequirementEditing.AddCondition(references, referencedAction, false); newPost.condition = "The author-specified result is visible.";
            check(!referencedAction.manual_completion_required, "adding an image postcondition automatically disables manual-only mode");
            ActionRequirementEditing.ReadyToSave(references);
            check(ActionRequirementEditing.Issues(references).Length == 0, "reference cleanup and completion mode produce a valid runtime file");
            var typesEdit = example(); var typesOwner = typesEdit.steps[0].actions[0];
            foreach (var type in ActionProcedureJson.SupportedErrorTypes)
            {
                var error = ActionRequirementEditing.AddError(typesEdit, typesOwner, type);
                error.violation_condition = "Author-defined wrong state for " + type;
                error.compliance_condition = "Author-defined correct visible state for " + type;
            }
            var typeSnapshot = ActionRequirementEditing.ReadyToSave(typesEdit);
            check(typeSnapshot.steps[0].actions[0].error_criteria.Select(e => e.error_type).Distinct().Count() == 5, "form supports all five error types and valid serialization");
            var emptyRow = ActionRequirementEditing.AddCondition(typesEdit, typesOwner, false);
            check(ActionRequirementEditing.Issues(typesEdit).Any(message => message.Contains("empty condition")), "unfinished rows get a plain-language prompt before save");
            ActionRequirementEditing.RemoveCondition(typesEdit, typesOwner, emptyRow, false);
            sharedEdit.relevant_action_ids = Array.Empty<string>();
            check(ActionRequirementEditing.Issues(references).Any(message => message.Contains("select at least one Action")), "missing shared scope gets an actionable field hint");
            rejects(() => ActionProcedureJson.Validate(duplicate), "duplicate Action IDs");
            var cycle = example(); cycle.steps[0].actions[0].dependencies = new[] { "A3" };
            rejects(() => ActionProcedureJson.Validate(cycle), "combined dependency cycle");
            var unknown = example(); unknown.steps[0].actions[0].dependencies = new[] { "missing" };
            rejects(() => ActionProcedureJson.Validate(unknown), "dangling dependency");
            var badQuote = example(); badQuote.steps[0].actions[0].postconditions[0].source_reference = "unsupported invented phrase";
            rejects(() => ActionProcedureJson.Validate(badQuote), "source quotation");
            var observed = JObject.FromObject(example()); observed["evidence_specification"] = new JObject();
            rejects(() => ActionProcedureJson.Parse(observed.ToString()), "removed field rejected");
            rejects(() => ActionProcedureJson.Parse(File.ReadAllText(Path.Combine(directory, "wound_dressing_procedure.json"))), "legacy JSON not silently reinterpreted");
            rejects(() => RequirementsJson.Parse(ActionProcedureJson.Serialize(example())), "legacy parser remains independent");

            var emptyRubric = example(); emptyRubric.steps[0].actions[0].postconditions = Array.Empty<ActionRequirement>();
            rejects(() => ActionProcedureJson.Validate(emptyRubric), "empty rubric never silently becomes complete");
            emptyRubric.steps[0].actions[0].manual_completion_required = true;
            ActionProcedureJson.Validate(emptyRubric);
            var manual = new ActionRequirementSession(emptyRubric);
            bool prematureManual = false; try { manual.ConfirmActionCompletion(); } catch (InvalidOperationException) { prematureManual = true; }
            check(prematureManual, "manual completion cannot bypass preconditions");
            Pass(manual);
            check(manual.Phase == ActionCheckPhase.Completion && manual.CurrentChecks.Length == 0 && !manual.CanAdvance, "manual action waits after preconditions");
            bool noEmptyRequest = false; try { manual.BeginVerification(); } catch (InvalidOperationException) { noEmptyRequest = true; }
            check(noEmptyRequest, "no empty VLM request for manual-only completion");
            manual.ConfirmActionCompletion();
            check(manual.CanAdvance && manual.ActionCompletionConfirmed, "explicit manual completion unlocks Next");
            check(manual.History.Any(h => h.event_type == "action_completion_confirmed" && h.source == "human_confirmation"), "manual completion never labeled VLM");
            manual.RefreshAfterPause(); check(!manual.CanAdvance, "pause refreshes pending operator completion");
            manual.ConfirmActionCompletion(); manual.RetryCurrentAction();
            check(!manual.CanAdvance && !manual.ActionCompletionConfirmed, "retry invalidates operator completion");
            Pass(manual); manual.ConfirmActionCompletion(); manual.Advance();
            check(manual.CurrentAction.action_id == "A2" && manual.DependenciesMet(), "manual completion resolves actual dependency history");
            manual.Restart(); check(!manual.ActionCompletionConfirmed && !manual.CanAdvance, "manual completion does not leak to new run");
            var contradictory = example(); contradictory.steps[0].actions[0].manual_completion_required = true;
            rejects(() => ActionProcedureJson.Validate(contradictory), "manual-only flag cannot hide existing image postconditions");

            var source = example(); var session = new ActionRequirementSession(source);
            source.steps[0].actions[0].preconditions[0].condition = "mutated outside session";
            check(session.CurrentChecks[0].condition != "mutated outside session", "snapshot isolation");
            check(session.Phase == ActionCheckPhase.Preconditions && !session.CanAdvance, "starts before action");
            PassStatus(session, ActionRequirementSession.Unknown);
            check(session.Phase == ActionCheckPhase.Preconditions && session.CurrentChecks.All(q => q.category == "precondition"), "unknown preconditions do not expose postconditions or execution rules");
            blocks(session.Advance, "unknown preconditions cannot advance the Action");
            PassStatus(session, ActionRequirementSession.No);
            check(session.Phase == ActionCheckPhase.Preconditions, "failed preconditions stay in the precondition phase");
            blocks(session.Advance, "failed preconditions cannot advance the Action");
            var pre = session.BeginVerification(); check(session.Busy, "one request in flight");
            bool busyRejected = false; try { session.BeginVerification(); } catch (InvalidOperationException) { busyRejected = true; }
            check(busyRejected, "overlapping request rejected");
            check(session.Accept(pre, Reply(pre, ActionRequirementSession.Yes)), "matching response accepted");
            check(session.Phase == ActionCheckPhase.Completion && !session.CanAdvance, "pre success requires fresh completion check");
            rejects(() => ActionVerificationProtocol.CreateRequest(session, pre, new byte[] { 1 }, "test"), "a precondition capture cannot be reused as completion evidence");
            check(session.CurrentChecks.All(q => q.category != "precondition"), "active phase selection");
            var completion = session.BeginVerification(); session.Accept(completion, Reply(completion, ActionRequirementSession.Unknown));
            check(!session.CanAdvance, "unknown cannot advance");
            blocks(session.Advance, "unknown completion cannot advance the Action");
            completion = session.BeginVerification(); session.Accept(completion, Reply(completion, ActionRequirementSession.Yes));
            check(session.CanAdvance, "completion confirms action");
            session.RefreshAfterPause();
            check(!session.CanAdvance && session.Phase == ActionCheckPhase.Completion, "resume refreshes current phase without rewinding preconditions");
            Pass(session);
            completion = session.BeginVerification(); session.Fail(completion, "network failure");
            check(!session.CanAdvance, "failed fresh request clears old model pass");
            Pass(session); var refresh = session.BeginVerification();
            check(session.CanAdvance, "background refresh cannot starve manual Next");
            session.Advance(); check(session.CurrentAction.action_id == "A2", "next action in same procedure");
            check(!session.Accept(refresh, Reply(refresh, ActionRequirementSession.No)), "cancelled refresh cannot overwrite next action");
            check(session.History.Any(h => h.event_type == "action_finished" && h.action_id == "A1"), "confirmed progression recorded");
            var stale = session.BeginVerification(); session.RetryCurrentAction();
            check(!session.Accept(stale, Reply(stale, ActionRequirementSession.Yes)), "old response ignored after retry");
            var ticket = session.BeginVerification(); var wrong = Reply(ticket, ActionRequirementSession.Yes); wrong.action_id = "wrong";
            rejects(() => session.Accept(ticket, wrong), "wrong action response rejected"); session.Fail(ticket, "bad response");
            ticket = session.BeginVerification(); var doubled = Reply(ticket, ActionRequirementSession.Yes); doubled.results = new[] { doubled.results[0], doubled.results[0] };
            rejects(() => session.Accept(ticket, doubled), "duplicate result rejected"); session.Fail(ticket, "duplicate");
            ticket = session.BeginVerification(); var omitted = Reply(ticket, ActionRequirementSession.Yes); omitted.results = Array.Empty<ActionCheckResult>(); session.Accept(ticket, omitted);
            check(!session.CanAdvance && session.Result("A2_POST1").status == ActionRequirementSession.Unknown, "omitted result becomes unknown");
            Pass(session); session.Advance();
            check(session.CurrentChecks.Any(q => q.category == "error_compliance"), "execution rules checked with completion");
            ticket = session.BeginVerification(); var fail = Reply(ticket, ActionRequirementSession.Yes); fail.results.Last().status = ActionRequirementSession.No; session.Accept(ticket, fail);
            check(session.HasLatchedViolation && !session.CanAdvance, "rule violation blocks completion");
            blocks(session.Advance, "a detected rule violation cannot enter the next Action");
            Pass(session); check(!session.CanAdvance, "later clean frame cannot erase violation");
            blocks(session.Advance, "a later visual pass cannot bypass an unresolved rule violation");
            session.RetryCurrentAction(); Pass(session); check(session.CanAdvance, "explicit local retry permits a new attempt");
            session.Advance(); check(session.Completed, "procedure completes only after all actions");

            var review = example(); review.steps[0].actions[0].preconditions[0].requires_expert_review = true;
            var reviewSession = new ActionRequirementSession(review); Pass(reviewSession);
            check(reviewSession.Phase == ActionCheckPhase.Preconditions, "author review flag cannot be self-approved by model");
            reviewSession.Confirm("A1_PRE1"); check(reviewSession.Phase == ActionCheckPhase.Completion, "explicit human confirmation tracked separately");
            check(reviewSession.History.Any(h => h.source == "human_confirmation"), "human provenance");
            string oldRun = reviewSession.RunId; reviewSession.Restart();
            reviewSession.Confirm("A1_PRE1");
            var requestTicket = reviewSession.BeginVerification();
            var request = JObject.Parse(ActionVerificationProtocol.CreateRequest(reviewSession, requestTicket, new byte[] { 1, 2, 3 }, "2026-11-23T00:00:00Z"));
            var context = JObject.Parse((string)request["input"][0]["text"]);
            check(context["task_goal"] != null && context["current_step"] != null && context["current_action"] != null &&
                context["current_requirements"] != null, "request retains the current task, Action and active checks");
            check(context["dependency_history"] == null && context["confirmed_step_history"] == null && context["task_outline"] == null,
                "image verification does not send graph states, confirmation history or the task outline");
            check(reviewSession.History.Any(h => h.run_id == oldRun && h.source == "human_confirmation") &&
                reviewSession.History.Any(h => h.run_id == reviewSession.RunId && h.event_type == "precondition_confirmed"),
                "removing history from the prompt preserves local confirmations and run boundaries");
            check((string)context["request_id"] == requestTicket.RequestId && (string)context["run_id"] == reviewSession.RunId &&
                (string)context["current_step"]["step_id"] == requestTicket.StepId && (string)context["current_action"]["action_id"] == requestTicket.ActionId &&
                (string)context["phase"] == requestTicket.Phase && (string)context["established_action_applicability"] == "applies",
                "request retains result-matching metadata and established applicability");
            check(context["current_requirements"].All(q => (string)q["category"] == "postcondition") &&
                reviewSession.History.Any(h => h.event_type == "precondition_confirmed"), "passed preconditions remain local instead of being rechecked by the VLM");
            check(request["input"].Count(i => (string)i["type"] == "image") == 1 &&
                (string)request["input"][1]["data"] == Convert.ToBase64String(new byte[] { 1, 2, 3 }) &&
                context["current_frame"]["captured_at_utc"].Value<DateTime>().ToUniversalTime() == new DateTime(2026, 11, 23, 0, 0, 0, DateTimeKind.Utc),
                "exactly one current frame and its capture time are attached");
            check(!context.Descendants().OfType<JProperty>().Any(p => p.Name.StartsWith("evidence")), "no removed fields in request context");
            reviewSession.Fail(requestTicket, "end test");

            var conditional = example(); conditional.steps[0].actions[0].applicability_condition = "The test condition holds.";
            var c = new ActionRequirementSession(conditional);
            check(c.CheckingApplicability, "conditional applicability checked first");
            ticket = c.BeginVerification(); var unresolved = Reply(ticket, ActionRequirementSession.Unknown); unresolved.action_applicability = ActionRequirementSession.Unknown; c.Accept(ticket, unresolved);
            check(!c.CanAdvance && c.CheckingApplicability, "unknown condition never skips");
            blocks(c.Advance, "unknown applicability cannot advance the Action");
            c.ConfirmApplicability(false); check(c.CanAdvance, "explicit inapplicable branch can advance");
            c.Advance(); check(c.DependenciesMet(), "inapplicable predecessor does not block dependent");

            var combined = new ActionRequirementSession(conditional);
            Pass(combined);
            check(combined.Phase == ActionCheckPhase.Completion && combined.Applicability == "applies", "one response satisfies trigger and readiness");
            combined = new ActionRequirementSession(conditional);
            PassStatus(combined, ActionRequirementSession.No);
            check(!combined.CanAdvance && !combined.CheckingApplicability && combined.Phase == ActionCheckPhase.Preconditions, "readiness failure cannot skip an applicable action");
            var modelConditional = new ActionRequirementSession(conditional);
            var applicabilityTicket = modelConditional.BeginVerification();
            var applicabilityRequest = JObject.Parse(ActionVerificationProtocol.CreateRequest(modelConditional, applicabilityTicket,
                new byte[] { 4, 5, 6 }, "2026-11-23T00:00:00Z"));
            var applicabilityContext = JObject.Parse((string)applicabilityRequest["input"][0]["text"]);
            check((string)applicabilityContext["phase"] == "Preconditions" &&
                (string)applicabilityContext["current_action"]["applicability_condition"] == conditional.steps[0].actions[0].applicability_condition &&
                applicabilityContext["current_requirements"].Any() && (string)applicabilityRequest["input"][1]["type"] == "image",
                "single preparation request includes trigger and readiness on one image");
            var notApplicableReply = Reply(applicabilityTicket, ActionRequirementSession.Yes);
            notApplicableReply.action_applicability = ActionRequirementSession.NotApplicable;
            modelConditional.Accept(applicabilityTicket, notApplicableReply);
            check(modelConditional.CurrentAction.action_id == "A1" && modelConditional.CanAdvance && modelConditional.CurrentChecks.Length == 0,
                "VLM not_applicable exposes skip eligibility without verifying or passing the Action's conditions");
            blocks(() => modelConditional.BeginVerification(), "a resolved inapplicable Action does not send further image checks");
            modelConditional.Advance();
            check(modelConditional.History.Any(h => h.event_type == "action_finished" && h.action_id == "A1" && h.status == ActionRequirementSession.NotApplicable) &&
                !modelConditional.History.Any(h => h.action_id == "A1" && (h.event_type == "precondition_confirmed" || h.event_type == "requirement_confirmed")),
                "skipping records not_applicable rather than fabricated successful pre/post checks");
            check(modelConditional.CurrentAction.action_id == "A2" && modelConditional.DependenciesMet(),
                "the same progression path reaches the dependent Action after an explicit model skip decision");

            var contingency = example();
            var notification = contingency.steps[1].actions[1];
            notification.applicability_condition = "The supplied conditional trigger holds.";
            notification.dependencies = Array.Empty<string>(); notification.error_criteria = Array.Empty<ActionErrorCriterion>();
            var early = new ActionRequirementSession(contingency);
            early.SelectConditionalAction("A3"); early.ConfirmApplicability(true); Pass(early); early.Advance();
            check(!early.Completed && early.CurrentAction.action_id == "A1", "early conditional completion returns to pending work");
            check(!early.Accept(stale, Reply(stale, ActionRequirementSession.Yes)), "selection invalidates old action ticket");
            var recheck = new ActionRequirementSession(contingency);
            recheck.SelectConditionalAction("A3"); recheck.ConfirmApplicability(false); recheck.Advance();
            recheck.SelectConditionalAction("A3");
            check(recheck.CheckingApplicability, "conditional false can be explicitly reassessed later");

            var pendingDependency = example();
            var dependentAction = pendingDependency.steps[1].actions[1];
            dependentAction.applicability_condition = "The supplied conditional trigger holds.";
            var pending = new ActionRequirementSession(pendingDependency);
            pending.SelectConditionalAction("A3"); pending.ConfirmApplicability(true); Pass(pending);
            check(!pending.DependenciesMet() && !pending.CanAdvance, "a visible completion pass does not resolve a missing graph prerequisite");
            blocks(pending.Advance, "local dependencies block progression without VLM graph context");
            var prerequisite = ActionRequirementEditing.AddCondition(pendingDependency, dependentAction, true);
            prerequisite.condition = "The yellow strap is visible.";
            var pendingPre = new ActionRequirementSession(pendingDependency);
            pendingPre.SelectConditionalAction("A3"); pendingPre.ConfirmApplicability(true); Pass(pendingPre);
            check(pendingPre.Phase == ActionCheckPhase.Preconditions && pendingPre.CurrentChecks.All(q => q.category == "precondition"),
                "a precondition pass with unresolved dependencies cannot unlock postconditions or execution rules");
            blocks(pendingPre.Advance, "unresolved prerequisites cannot bypass precondition phase gates");
            dependentAction.dependencies = Array.Empty<string>(); pendingDependency.steps[1].dependencies = new[] { "S1" };
            var pendingStep = new ActionRequirementSession(pendingDependency);
            pendingStep.SelectConditionalAction("A3"); pendingStep.ConfirmApplicability(true); Pass(pendingStep);
            check(!pendingStep.DependenciesMet() && pendingStep.Phase == ActionCheckPhase.Preconditions,
                "Step-level graph dependencies are also enforced locally");

            var global = example(); var rule = global.steps[1].actions[1].error_criteria[0];
            global.steps[1].actions[1].error_criteria = Array.Empty<ActionErrorCriterion>();
            rule.criterion_id = "P_KEEP"; rule.relevant_action_ids = new[] { "A3" }; global.procedure_error_criteria = new[] { rule };
            var g = new ActionRequirementSession(global); Pass(g); Pass(g); g.Advance(); Pass(g); g.Advance();
            ticket = g.BeginVerification(); fail = Reply(ticket, ActionRequirementSession.Yes); fail.results.Last().status = ActionRequirementSession.No; g.Accept(ticket, fail);
            var blockedAttempt = g.AttemptId;
            check(g.HasGlobalViolation && g.AssistanceChecks.Single().is_global && !g.NeedsRecentFrames, "global assistance stops sampling for a blocked attempt");
            g.RetryCurrentAction(); Pass(g); check(!g.CanAdvance, "global rule failure survives local retry");
            check(g.AssistanceFor("P_KEEP").attempt_id == blockedAttempt && !g.CanConfirmRequirement("P_KEEP"),
                "global assistance preserves the original evidence across local retries");
            blocks(g.Advance, "a global violation cannot advance after local retry and a fresh pass");
            g.Restart(); check(!g.HasLatchedViolation && !g.HasAssistance, "new run explicitly resets global latch and assistance");

            var authored = example(); int calls = 0;
            var oneActionSchema = JObject.Parse(ActionProcedureJson.EnrichmentSchemaFor(new[] { "A1" }, false));
            check((int)oneActionSchema["properties"]["action_updates"]["maxItems"] == 1 &&
                (string)oneActionSchema["properties"]["action_updates"]["items"]["properties"]["action_id"]["enum"][0] == "A1", "generation schema pins the selected Action");
            var sharedSchema = JObject.Parse(ActionProcedureJson.EnrichmentSchemaFor(Array.Empty<string>(), true));
            check((int)sharedSchema["properties"]["action_updates"]["maxItems"] == 0, "shared-rule schema cannot rewrite Actions");
            authored.steps.SelectMany(s => s.actions).Last().applicability_condition = "The source condition applies.";
            Func<string, string, string, Task<string>> client = (prompt, inputJson, schema) =>
            {
                calls++;
                var input = JObject.Parse(inputJson);
                if (prompt == RequirementsPrompts.DecomposeActions)
                {
                    check(!schema.Contains("dependencies"), "decomposition uses an ordered sequence without dependency fields");
                    return Task.FromResult(ActionProcedureJson.TaskGraph(authored).ToString());
                }
                check(prompt == RequirementsPrompts.GenerateActionRequirements, "uses second-stage prompt");
                check(input["task_graph"]["steps"][0]["actions"][0]["preconditions"] == null &&
                    !input.ToString().Contains("dependencies"), "generation context excludes the previous rubric and edges");
                var a = authored.steps.SelectMany(s => s.actions).First(x => x.action_id == (string)input["requested_action_id"]);
                var update = WithQuestions(JObject.FromObject(new { action_id = a.action_id,
                    preconditions = a.preconditions, postconditions = a.postconditions, error_criteria = a.error_criteria,
                    attempt_conditions = new JArray(), process_reviews = new JArray(), review_notes = new[] { "Image scope reviewed." } }));
                return Task.FromResult(LinearFixture(a, update).ToString());
            };
            var graph = ActionRequirementAuthoring.Decompose(client, authored.instruction, authored.task_goal, CancellationToken.None).GetAwaiter().GetResult();
            check(graph.steps.SelectMany(s => s.actions).All(a => a.postconditions.Length == 0), "stage one does not generate requirements");
            var generated = ActionRequirementAuthoring.Enrich(client, graph, "", null, CancellationToken.None).GetAwaiter().GetResult();
            check(calls == 4 && generated.linear_execution && generated.steps.Sum(s => s.actions.Length) == 3 &&
                generated.procedure_error_criteria.Length == 0 &&
                generated.steps.SelectMany(s => s.actions).All(a => a.error_criteria.Length == 0 && a.dependencies.Length == 0),
                "two logical stages with one per-Action check request and no shared generation pass");
            var sequence = new ActionRequirementSession(generated);
            check(sequence.ConditionalActions.Length == 0, "linear plans hide cross-Action shortcuts");
            rejects(() => sequence.SelectConditionalAction("A3"), "linear plans reject conditional jumps");
            var alteredTrigger = LinearFixture(authored.steps.SelectMany(s => s.actions).Last(),
                JObject.FromObject(new { action_id = "A3", preconditions = new JArray(), postconditions = new JArray(), process_reviews = new JArray() }));
            alteredTrigger["action_updates"][0]["pre"]["applies_if"] = "A changed trigger";
            rejects(() => ActionProcedureJson.NormalizeLinearUpdate(alteredTrigger, authored.steps.SelectMany(s => s.actions).Last()),
                "Stage 2 cannot change the conditional trigger");
            if (sequence.Phase == ActionCheckPhase.Preconditions) Pass(sequence);
            Pass(sequence);
            sequence.Advance();
            check(sequence.CurrentAction.action_id == "A2", "linear advancement follows authored order");
            if (sequence.Phase == ActionCheckPhase.Preconditions) Pass(sequence);
            Pass(sequence);
            sequence.Advance();
            check(sequence.CurrentAction.action_id == "A3" && sequence.CheckingApplicability && !sequence.CanAdvance,
                "a conditional action checks its trigger only when the sequence reaches it");
            sequence.ConfirmApplicability(false);
            check(sequence.CanAdvance, "explicitly inapplicable actions can be skipped in order");
            check(ActionRequirementEditing.Actions(generated).SelectMany(ActionRequirementAuthoring.VisualChecks)
                .All(x => ActionProcedureJson.IsSingleQuestion(x.item.vqa_question) && !x.item.vqa_reviewed),
                "authoring includes pending visual questions in the original requests");
            check(graph.steps[0].actions[0].postconditions.Length == 0, "merging does not edit the reviewed graph");
            var repeatedLocalIds = authored.steps.SelectMany(s => s.actions).Select(a =>
            {
                var update = JObject.FromObject(new { action_id = a.action_id, manual_completion_required = a.manual_completion_required,
                    preconditions = a.preconditions, postconditions = a.postconditions, error_criteria = a.error_criteria,
                    attempt_conditions = new JArray(), process_reviews = new JArray(), review_notes = Array.Empty<string>() });
                if (a.action_id == "A2" || a.action_id == "A3") update["postconditions"][0]["requirement_id"] = "R1";
                if (a.action_id == "A3") update["error_criteria"][0]["related_requirement_ids"] = new JArray("R1");
                return new JObject { ["action_updates"] = new JArray(WithQuestions(update)), ["procedure_error_criteria"] = new JArray(), ["review_notes"] = new JArray() }.ToString();
            }).ToArray();
            var namespaced = ActionProcedureJson.Merge(authored, repeatedLocalIds);
            var secondAction = namespaced.steps.SelectMany(s => s.actions).First(a => a.action_id == "A2");
            var thirdAction = namespaced.steps.SelectMany(s => s.actions).First(a => a.action_id == "A3");
            check(secondAction.postconditions[0].requirement_id == "A2_R1" &&
                thirdAction.postconditions[0].requirement_id == "A3_R1", "per-Action generation cannot collide on model-local R1");
            check(thirdAction.error_criteria[0].related_requirement_ids.Single() == "A3_R1", "local rule references follow ID normalization");
            var ambiguousRule = JObject.FromObject(authored.steps.SelectMany(s => s.actions).First(a => a.action_id == "A3").error_criteria[0]);
            ambiguousRule["criterion_id"] = "P_AMBIGUOUS"; ambiguousRule["relevant_action_ids"] = new JArray("A2", "A3");
            ambiguousRule["related_requirement_ids"] = new JArray("R1");
            ambiguousRule["vqa_question"] = "Is the block on the pad during wrapping?";
            var ambiguousBatch = new JObject { ["action_updates"] = new JArray(), ["procedure_error_criteria"] = new JArray(ambiguousRule), ["review_notes"] = new JArray() };
            rejects(() => ActionProcedureJson.Merge(authored, repeatedLocalIds.Concat(new[] { ambiguousBatch.ToString() })), "ambiguous cross-Action reference is rejected rather than guessed");
            check(generated.review_notes.Contains("A1: Image scope reviewed."), "Action exclusion/review notes survive merging");
            int repairs = 0;
            Func<string, string, string, Task<string>> repairable = (prompt, inputJson, schema) =>
            {
                repairs++;
                var candidate = ActionProcedureJson.TaskGraph(authored);
                if (repairs == 1) candidate["steps"][0]["actions"][0]["original_text"] = "invented source quotation";
                else
                {
                    var repairInput = JObject.Parse(inputJson);
                    check(repairInput["previous_response"] != null && repairInput["review_feedback"].ToString().Contains("source quotation"), "invalid graph is retried with concrete validation feedback");
                }
                return Task.FromResult(candidate.ToString());
            };
            var repaired = ActionRequirementAuthoring.Decompose(repairable, authored.instruction, authored.task_goal, CancellationToken.None).GetAwaiter().GetResult();
            check(repairs == 2 && repaired.instruction == authored.instruction, "bounded graph repair preserves original source");
            rejects(() => ActionRequirementAuthoring.Decompose(client, "changed input", "goal", CancellationToken.None).GetAwaiter().GetResult(), "changed source rejected at authoring boundary");
            var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            bool stopped = false; int beforeCancel = calls;
            try { ActionRequirementAuthoring.Enrich(client, graph, "", null, cancelled.Token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { stopped = true; }
            check(stopped && calls == beforeCancel, "cancelled authoring never starts another request");
            Func<string, string, string, Task<string>> inventedExpert = (prompt, input, schema) => Task.FromResult(
                "{\"action_updates\":[{\"action_id\":\"A1\",\"preconditions\":[{\"source\":\"expert_prior\",\"source_reference\":\"general medical practice\"}],\"postconditions\":[],\"error_criteria\":[]}],\"procedure_error_criteria\":[],\"review_notes\":[]}");
            rejects(() => ActionRequirementAuthoring.Enrich(inventedExpert, graph, "", null, CancellationToken.None).GetAwaiter().GetResult(), "empty nurse prior cannot become medical authority");
            Func<string, string, string, Task<string>> falseAuthor = (prompt, input, schema) => Task.FromResult(
                "{\"action_updates\":[{\"action_id\":\"A1\",\"manual_completion_required\":false,\"preconditions\":[],\"postconditions\":[{\"source\":\"author_edit\",\"source_reference\":\"model pretended an author edited this\"}],\"error_criteria\":[]}],\"procedure_error_criteria\":[],\"review_notes\":[]}");
            bool authorRejected = false;
            try { ActionRequirementAuthoring.Enrich(falseAuthor, graph, "", null, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (ArgumentException error) { authorRejected = error.Message.Contains("reserved for actual edits"); }
            check(authorRejected, "model cannot use the manual-edit provenance exception");
            return count;
        }

        static JObject LinearFixture(ProcedureAction action, JObject previous)
        {
            var events = new JArray();
            var manual = new JArray();
            foreach (var review in previous["process_reviews"].OfType<JObject>())
            {
                var item = (JObject)review.DeepClone();
                item.Remove("mode");
                if ((string)review["mode"] == ProcessReview.Manual)
                {
                    item.Remove("vqa_question");
                    item.Remove("error_assistance");
                    manual.Add(item);
                }
                else events.Add(item);
            }
            return new JObject
            {
                ["action_updates"] = new JArray(new JObject
                {
                    ["action_id"] = action.action_id,
                    ["pre"] = new JObject { ["applies_if"] = action.applicability_condition ?? "", ["readiness_checks"] = previous["preconditions"].DeepClone() },
                    ["post"] = previous["postconditions"].DeepClone(),
                    ["execution_rules"] = events,
                    ["manual_confirmations"] = manual,
                    ["review_notes"] = previous["review_notes"]?.DeepClone() ?? new JArray()
                }),
                ["review_notes"] = new JArray()
            };
        }

        static JObject WithQuestions(JObject update)
        {
            foreach (var row in update["preconditions"].Concat(update["postconditions"]).Concat(update["error_criteria"]))
                row["vqa_question"] = "Is the specified object in place?";
            foreach (var row in update["attempt_conditions"])
                row["vqa_question"] = (string)row["kind"] == "initiation" ? "Does wrapping begin?" : "Does the hand release the strap?";
            foreach (var row in update["process_reviews"])
                row["vqa_question"] = (string)row["mode"] == "violation_only" ? "Is a different applicator in use?" : "";
            foreach (var q in update.Descendants().OfType<JObject>().Where(o => o["vqa_question"] != null).ToArray())
                q["error_assistance"] = JObject.FromObject(new { error = "Check item", correction = "", source_reference = "", recovery_type = "human_confirmation" });
            if (!update["attempt_conditions"].Any()) update.Remove("attempt_conditions");
            return update;
        }

        static void CheckVisualQuestions(ActionProcedure plan, Action<bool, string> check, Action<System.Action, string> rejects)
        {
            check(!ActionProcedureJson.Serialize(plan).Contains("vqa_"), "older plans need no VQA migration");
            var spec = JObject.Parse(ActionProcedureJson.EnrichmentSchema)["properties"];
            var fields = spec["action_updates"]["items"]["properties"];
            foreach (var group in fields.Children<JProperty>().Where(p => p.Value["items"]?["properties"] != null)
                .Select(p => p.Value).Append(spec["procedure_error_criteria"]))
                check(group["items"]["required"].Values<string>().Contains("vqa_question") &&
                    group["items"]["properties"]["vqa_reviewed"] == null, "question required without a model approval field");
            var action = plan.steps[0].actions[0];
            var pre = action.preconditions.Single();
            pre.vqa_question = "Is the tray empty?"; pre.vqa_reviewed = true;
            var original = ActionProcedureJson.Serialize(plan);
            int calls = 0;
            Func<string, string, string, Task<string>> client = (prompt, input, schema) =>
            {
                var request = JObject.Parse(input);
                var rows = request["checks"].Reverse().Select(row => new JObject {
                    ["id"] = row["id"], ["vqa_question"] = "Is the visible target in place?"
                }).ToArray();
                check(!input.Contains("Is the tray empty?") && prompt.Contains("Yes means the violation") &&
                    (int)JObject.Parse(schema)["properties"]["questions"]["maxItems"] == rows.Length,
                    "fill requests only the missing checks and explains violation polarity");
                if (++calls == 1) rows[0]["vqa_reviewed"] = true;
                if (calls == 2)
                {
                    check(request["review_feedback"] != null, "model approval is rejected and repaired");
                    rows[0]["vqa_question"] = "Is it placed? Is it closed?";
                }
                return Task.FromResult(new JObject { ["questions"] = new JArray(rows) }.ToString());
            };
            var draft = ActionRequirementAuthoring.FillMissingQuestions(client, plan, null, CancellationToken.None).GetAwaiter().GetResult();
            var first = draft.steps[0].actions[0];
            check(calls == 5 && first.preconditions[0].vqa_reviewed && first.preconditions[0].vqa_question == pre.vqa_question &&
                !first.postconditions[0].vqa_reviewed && original == ActionProcedureJson.Serialize(plan),
                "question-only drafting preserves the input and existing approvals");
            ActionRequirementAuthoring.FillMissingQuestions(client, draft, null, CancellationToken.None).GetAwaiter().GetResult();
            check(calls == 5, "no generation request for already populated questions");
            int attempted = 0;
            Func<string, string, string, Task<string>> wrongIds = (prompt, input, schema) =>
            {
                attempted++;
                var checks = JObject.Parse(input)["checks"];
                // Allow two good batches before the final batch tries to overwrite another check.
                var rows = checks.Select(q => new JObject { ["id"] = checks.Count() == 1 ? (string)q["id"] : "other",
                    ["vqa_question"] = "Is the target in place?" });
                return Task.FromResult(new JObject { ["questions"] = new JArray(rows) }.ToString());
            };
            rejects(() => ActionRequirementAuthoring.FillMissingQuestions(wrongIds, plan, null, CancellationToken.None)
                .GetAwaiter().GetResult(), "backfill cannot attach questions to unknown IDs");
            check(attempted == 5 && original == ActionProcedureJson.Serialize(plan),
                "failed backfill retries only the broken batch and leaves the whole original unchanged");
            var saved = ActionRequirementEditing.ReadyToSave(draft);
            check(saved.steps[0].actions[0].preconditions[0].vqa_reviewed && !ActionProcedureJson.TaskGraph(saved).ToString().Contains("vqa_"),
                "review survives saving and stays outside the task graph");
            var s = new ActionRequirementSession(saved);
            var payload = ActionVerificationProtocol.CreateRequest(s, s.BeginVerification(), new byte[] { 1 }, "test");
            check(!payload.Contains("vqa_") && !payload.Contains(pre.vqa_question) && payload.Contains(pre.condition),
                "V3 verification still sends only the original condition");
            var changed = ActionProcedureJson.Parse(ActionProcedureJson.Serialize(saved));
            changed.steps[0].actions[0].preconditions[0].vqa_question = "Is there a pad on the tray?";
            ActionRequirementEditing.ResetChangedQuestions(saved, changed);
            check(!changed.steps[0].actions[0].preconditions[0].vqa_reviewed, "advanced JSON cannot retain approval on edited wording");
            var savedPre = saved.steps[0].actions[0].preconditions[0];
            savedPre.error_assistance = new ErrorAssistance { error = "Item on tray", correction = "Check tray", source_reference = savedPre.source_reference, reviewed = true };
            var edit = ActionProcedureJson.Parse(ActionProcedureJson.Serialize(saved));
            var editPre = edit.steps[0].actions[0].preconditions[0];
            editPre.error_assistance.correction = "Check the other tray";
            ActionRequirementEditing.ResetChangedQuestions(saved, edit);
            check(editPre.vqa_reviewed && !editPre.error_assistance.reviewed, "correction edit resets only the guidance approval");
            edit = ActionProcedureJson.Parse(ActionProcedureJson.Serialize(saved));
            editPre = edit.steps[0].actions[0].preconditions[0];
            editPre.vqa_question = "Is this the empty tray?";
            ActionRequirementEditing.ResetChangedQuestions(saved, edit);
            check(!editPre.vqa_reviewed && editPre.error_assistance.reviewed, "wording edit leaves independent nurse guidance approved");
            editPre.condition = "The tray is covered.";
            ActionRequirementEditing.ResetChangedQuestions(saved, edit);
            check(!editPre.error_assistance.reviewed, "claim edit resets both approvals");
            savedPre.condition = "The tray is visible.";
            ActionRequirementEditing.ResetChangedQuestions(draft, saved);
            check(!savedPre.vqa_reviewed, "advanced JSON edits invalidate a changed target");
            ActionRequirementEditing.EditQuestion(pre, "托盘是空的吗？");
            check(!pre.vqa_reviewed && ActionProcedureJson.IsSingleQuestion(pre.vqa_question), "editing a question clears review and accepts Chinese punctuation");
            pre.vqa_reviewed = true; ActionRequirementEditing.MarkEdited(pre, "A1");
            check(!pre.vqa_reviewed, "editing the underlying condition resets approval");
            foreach (var invalid in new[] { "?", "A statement.", "One? Two?", "One\nTwo?" })
            {
                pre.vqa_question = invalid;
                rejects(() => ActionProcedureJson.Validate(plan), "malformed question rejected before saving");
            }
            pre.vqa_question = ""; pre.vqa_reviewed = true;
            rejects(() => ActionProcedureJson.Validate(plan), "empty question cannot be approved");
            var batch = new JObject { ["action_updates"] = new JArray(), ["procedure_error_criteria"] = new JArray(new JObject()) };
            rejects(() => ActionProcedureJson.ValidateGeneratedQuestions(batch), "missing global question rejected");
            batch["procedure_error_criteria"][0]["vqa_question"] = "Is the block on the pad?";
            batch["procedure_error_criteria"][0]["vqa_reviewed"] = false;
            rejects(() => ActionProcedureJson.ValidateGeneratedQuestions(batch), "approval flag is reserved for the reviewer");
        }

        static void CheckAttemptConditions(ActionProcedure plan, Action<bool, string> check, Action<System.Action, string> rejects)
        {
            var action = ActionRequirementEditing.Actions(plan).Single(a => a.action_id == "A3");
            check(action.attempt_conditions.Length == 0 && !ActionProcedureJson.Serialize(plan).Contains("attempt_conditions"),
                "old plans need no migration for optional attempt conditions");
            action.dependencies = Array.Empty<string>();
            plan.steps = new[] { new ActionStep { step_id = "S1", step_name = "Wrap", actions = new[] { action } } };
            var start = new JObject { ["kind"] = "initiation", ["earlier"] = "The strap is beside the block.",
                ["later"] = "The hand draws the strap around the first edge of the block.",
                ["source"] = "explicit_instruction", ["source_reference"] = "wrapping the yellow strap around it" };
            var end = new JObject { ["kind"] = "end", ["earlier"] = "The hands are guiding the strap around the block.",
                ["later"] = "The hands release the visible strap and withdraw from the block.",
                ["source"] = "explicit_instruction", ["source_reference"] = action.original_text };
            JObject Update(params JObject[] cues) => JObject.FromObject(new { action.action_id, action.manual_completion_required,
                action.preconditions, action.postconditions, action.error_criteria, attempt_conditions = cues,
                process_reviews = new JArray(), review_notes = new JArray() });
            AttemptCondition[] Read(params JObject[] cues) => ActionProcedureJson.ReadAttemptConditions(Update(cues), action);
            check(Read().Length == 0 && Read(start).Single().kind == "initiation" && Read(end).Single().kind == "end",
                "either boundary can be independently omitted");
            rejects(() => Read(start, start), "duplicate initiation rejected");
            var duplicate = (JObject)start.DeepClone(); duplicate["kind"] = "end";
            rejects(() => Read(start, duplicate), "the same transition cannot signify both initiation and end");
            void Invalid(string field, JToken value, string reason)
            {
                var cue = (JObject)end.DeepClone(); cue[field] = value;
                rejects(() => Read(cue), reason);
            }
            Invalid("kind", "completed", "success is never a timing cue");
            Invalid("reviewed", true, "the model cannot review a timing cue");
            Invalid("earlier", "", "missing earlier observation rejected");
            Invalid("later", end["earlier"], "unchanged observations rejected");
            Invalid("later", action.postconditions.Single().condition, "an end cue cannot copy completion");
            Invalid("source_reference", "Place the blue pad on the tray.", "a different action cannot ground timing");
            int calls = 0;
            Func<string, string, string, Task<string>> client = (prompt, json, schema) =>
            {
                var input = JObject.Parse(json);
                var fields = JObject.Parse(schema)["properties"]["action_updates"]["items"]["properties"];
                check(fields["attempt_conditions"] == null && fields["manual_completion_required"] == null,
                    "timing and derived manual-completion fields stay out of the generation contract");
                var candidate = WithQuestions(Update());
                if (++calls == 1) candidate["postconditions"][0]["error_assistance"]["reviewed"] = true;
                else check(input["review_feedback"].ToString().Contains("error_assistance"), "self-approved draft is rejected");
                return Task.FromResult(LinearFixture(action, candidate).ToString());
            };
            var invalidDraft = WithQuestions(Update());
            invalidDraft["postconditions"][0]["error_assistance"]["source_reference"] = "Never supplied.";
            var invalidBatch = new JObject { ["action_updates"] = new JArray(invalidDraft), ["procedure_error_criteria"] = new JArray() };
            rejects(() => ActionProcedureJson.ValidateAssistanceDrafts(invalidBatch, plan.instruction, ""), "unsupported correction source rejected");
            invalidDraft["postconditions"][0]["error_assistance"]["source_reference"] = "";
            invalidDraft["attempt_conditions"] = new JArray(start);
            rejects(() => ActionProcedureJson.ValidateAssistanceDrafts(invalidBatch, plan.instruction, ""), "new plans cannot add timing cues");
            var result = ActionRequirementAuthoring.Enrich(client, plan, "", null, CancellationToken.None).GetAwaiter().GetResult();
            var generated = result.steps[0].actions[0];
            check(calls == 2 && generated.attempt_conditions.Length == 0 && !generated.postconditions[0].error_assistance.reviewed,
                "new authoring has pending guidance without timing cues");
            var guidance = generated.postconditions[0].error_assistance;
            guidance.reviewed = true;
            rejects(() => ActionProcedureJson.Validate(result), "cannot approve missing correction");
            guidance.correction = "Check placement."; guidance.source_reference = action.original_text;
            check(ActionRequirementEditing.ReadyToSave(result).steps[0].actions[0].postconditions[0].error_assistance.reviewed, "approved guidance round trips");
            generated.attempt_conditions = Read(start, end); // legacy plan compatibility
            generated.attempt_conditions[0].reviewed = true;
            var saved = ActionRequirementEditing.ReadyToSave(result);
            check(saved.steps[0].actions[0].attempt_conditions[0].reviewed && !ActionProcedureJson.TaskGraph(saved).ToString().Contains("attempt_conditions"),
                "human timing approval survives saving and stays out of regeneration");
            var reviewed = new ActionRequirementSession(saved);
            check(reviewed.Phase == ActionCheckPhase.Ready && reviewed.CurrentChecks.Single().category == AttemptCondition.Initiation,
                "a reviewed start cue enables timing with an unreviewed end");
            var pending = new ActionRequirementSession(plan);
            check(pending.Phase == ActionCheckPhase.Completion, "legacy plan still monitors completion directly");
            generated.attempt_conditions[0].reviewed = false;
            var session = new ActionRequirementSession(result);
            check(session.Phase == ActionCheckPhase.Completion && session.CurrentChecks.Select(q => q.category)
                .SequenceEqual(new[] { "postcondition" }), "pending timing is ignored, and new plans have no positive process rule");
            var frame = new ActionObservationFrame { FrameId = "f1", ScopeId = session.RunId + "/A3/current",
                CapturedAtUtc = "2026-01-01T00:00:00Z", Jpeg = new byte[] { 1 } };
            var request = ActionVerificationProtocol.CreateRequest(session, session.BeginVerification(), frame, Array.Empty<ActionObservationFrame>());
            check(!request.Contains("vqa_") && !request.Contains("Is the specified object in place?") &&
                !request.Contains("attempt_conditions") && !request.Contains((string)start["later"]) && !request.Contains((string)end["later"]),
                "unreviewed timing observations never enter the verifier");
            generated.postconditions = Array.Empty<ActionRequirement>();
            check(ActionRequirementEditing.ReadyToSave(result).steps[0].actions[0].manual_completion_required,
                "neither an end cue nor approval can replace manual completion");
        }

        static void CheckProcessReviews(string directory, Action<bool, string> check, Action<System.Action, string> rejects)
        {
            var plan = ActionProcedureJson.Parse(File.ReadAllText(Path.Combine(directory, "burn_action_requirements.json")));
            var action = ActionRequirementEditing.Actions(plan).Single(a => a.action_id == "A5");
            check(action.process_reviews.Length == 0 && !ActionProcedureJson.Serialize(plan).Contains("process_reviews"),
                "legacy plans round-trip without new review fields");
            // Isolate one Action for the mock authoring requests. Do not modify the saved example.
            action.dependencies = Array.Empty<string>();
            plan.steps = new[] { new ActionStep { step_id = "S1", step_name = "Test", actions = new[] { action } } };
            const string note = "Confirm which material was used.";
            var rows = new JArray(
                new JObject { ["mode"] = "violation_only", ["description"] = "A different applicator visibly applies the layer instead of a gloved finger.",
                    ["source"] = "explicit_instruction", ["source_reference"] = "with a gloved finger" },
                new JObject { ["mode"] = "manual_confirmation", ["description"] = "Confirm the layer was thin.",
                    ["source"] = "explicit_instruction", ["source_reference"] = "a thin layer" },
                new JObject { ["mode"] = "manual_confirmation", ["description"] = note,
                    ["source"] = "expert_prior", ["source_reference"] = note });
            var update = JObject.FromObject(new { action.action_id, action.manual_completion_required, action.preconditions,
                action.postconditions, action.error_criteria, attempt_conditions = new JArray(), process_reviews = rows, review_notes = Array.Empty<string>() });
            var bad = (JObject)update.DeepClone();
            bad["process_reviews"][0]["reviewed"] = true;
            rejects(() => ActionProcedureJson.ReadProcessReviews(bad, plan.instruction), "a model cannot self-approve a process review");
            bad = (JObject)update.DeepClone();
            bad["process_reviews"][0]["source"] = "author_edit";
            rejects(() => ActionProcedureJson.ReadProcessReviews(bad, plan.instruction), "a model cannot claim a nurse authored a rule");
            bad["process_reviews"] = new JArray(rows[0], rows[0]);
            rejects(() => ActionProcedureJson.ReadProcessReviews(bad, plan.instruction), "duplicate process review rejected");
            bad["process_reviews"][0]["mode"] = "automatic";
            rejects(() => ActionProcedureJson.ReadProcessReviews(bad, plan.instruction), "review mode cannot become an automatic gate");
            bad.Remove("process_reviews");
            rejects(() => ActionProcedureJson.ReadProcessReviews(bad, plan.instruction), "new authoring responses must explicitly account for process reviews");
            bad["manual_completion_required"] = true;
            bad["process_reviews"] = new JArray();
            rejects(() => ActionProcedureJson.ReadProcessReviews(bad, plan.instruction), "a manual-only Action needs a concrete confirmation item");
            int attempts = 0;
            Func<string, string, string, Task<string>> client = (prompt, json, schema) =>
            {
                var input = JObject.Parse(json);
                var fields = JObject.Parse(schema)["properties"]["action_updates"]["items"]["properties"];
                check(fields["execution_rules"]["items"]["properties"]["reviewed"] == null &&
                    fields["manual_confirmations"]["items"]["properties"]["vqa_question"] == null,
                    "execution events have no model approvals and manual confirmations have no VQA fields");
                var candidate = WithQuestions((JObject)update.DeepClone());
                attempts++;
                if (attempts == 1) candidate["process_reviews"][0]["source_reference"] = "not an instruction quote";
                if (attempts == 2)
                {
                    check(input["review_feedback"].ToString().Contains("source quotation"), "bad process quote retried locally");
                    candidate["process_reviews"][2]["source_reference"] = "not a supplied nurse note";
                }
                if (attempts == 3) check(input["review_feedback"].ToString().Contains("nurse prior"), "nurse note must be supplied");
                return Task.FromResult(LinearFixture(action, candidate).ToString());
            };
            var result = ActionRequirementAuthoring.Enrich(client, plan, note, null, CancellationToken.None).GetAwaiter().GetResult();
            var edited = result.steps[0].actions[0];
            check(attempts == 3 && edited.process_reviews.Length == 3 && edited.process_reviews.All(r => !r.reviewed),
                "generated reviews start pending and preserve both modes");
            check(edited.process_reviews[0].vqa_question.EndsWith("?") && !edited.process_reviews[0].vqa_reviewed &&
                edited.process_reviews.Skip(1).All(r => string.IsNullOrEmpty(r.vqa_question)), "only visible events receive questions");
            edited.process_reviews[0].vqa_reviewed = true;
            edited.process_reviews[1].vqa_question = "Is the layer thin?";
            rejects(() => ActionProcedureJson.Validate(result), "manual confirmations cannot be reclassified as visual questions");
            edited.process_reviews[1].vqa_question = "";
            var pending = new ActionRequirementSession(result);
            Pass(pending);
            check(!pending.HasViolationChecks && pending.CurrentChecks.Single().category == "postcondition",
                "unreviewed process items do not enter verification");
            edited.process_reviews[0].reviewed = true;
            edited.process_reviews[1].reviewed = true;
            var saved = ActionRequirementEditing.ReadyToSave(result);
            check(saved.steps[0].actions[0].process_reviews[0].reviewed && !ActionProcedureJson.TaskGraph(saved).ToString().Contains("process_reviews"),
                "review decisions persist without leaking into regeneration");
            var session = new ActionRequirementSession(saved);
            Pass(session);
            check(session.Phase == ActionCheckPhase.Completion && session.CurrentChecks.Select(q => q.category)
                .SequenceEqual(new[] { "postcondition", "violation_only" }) && session.NeedsRecentFrames &&
                !session.CurrentAction.manual_completion_required, "only approved wrong events join the ordinary postcondition");
            var frame = new ActionObservationFrame { FrameId = "f1", ScopeId = session.FrameScope,
                CapturedAtUtc = "2026-01-01T00:00:00Z", Jpeg = new byte[] { 1 } };
            var ticket = session.BeginVerification();
            var request = ActionVerificationProtocol.CreateRequest(session, ticket, frame, Array.Empty<ActionObservationFrame>());
            var payload = JObject.Parse(request);
            var context = JObject.Parse((string)payload["input"][0]["text"]);
            check(!request.Contains("vqa_") && !request.Contains(edited.process_reviews[0].vqa_question) &&
                !request.Contains("process_reviews") && !request.Contains(note) && !request.Contains(edited.process_reviews[1].description) &&
                (string)context["violation_only_checks"].Single()["description"] == edited.process_reviews[0].description &&
                context["current_requirements"].Count() == 1 && context["execution_rule_checks"].Count() == 0,
                "only the reviewed event description is sent, separately from ordinary claims and without nurse notes");
            var schema = payload["response_format"]["schema"]["properties"];
            var events = schema["violation_observations"]["items"]["properties"];
            check(events["status"]["enum"].Values<string>().SequenceEqual(new[] { "observed", "not_observed", "unknown" }) &&
                (string)events["requirement_id"]["enum"].Single() == ticket.Checks[1].requirement_id &&
                (string)schema["results"]["items"]["properties"]["requirement_id"]["enum"].Single() == ticket.Checks[0].requirement_id,
                "the schema separates wrong-event IDs and verdicts from compliance");
            var reply = Reply(ticket, ActionRequirementSession.Yes);
            var observation = reply.results.Last(); reply.results = reply.results.Take(1).ToArray();
            reply.violation_observations = new[] { observation };
            rejects(() => session.Accept(ticket, reply), "a violation-only observation cannot be satisfied");
            observation.status = ActionRequirementSession.NotObserved;
            session.Accept(ticket, reply);
            check(!session.CanAdvance && !session.HasLatchedViolation && session.ManualConfirmationItems.Length == 2,
                "visual completion still waits for the required manual items on a linear plan");
            session.ConfirmActionCompletion();
            check(session.CanAdvance, "manual items and visual completion can both be required");
            session.Advance();
            check(!session.History.Any(h => h.requirement_id == observation.requirement_id && h.event_type == "requirement_confirmed"),
                "absence of observed violations is never logged as compliance");
            var monitored = new ActionRequirementSession(saved, splitVerification: true);
            monitored.ConfigureInference(true);
            if (monitored.Phase == ActionCheckPhase.Preconditions) Pass(monitored);
            ActionObservationFrame Observation(string id, double time, string hands = null) => new()
            { FrameId = id, ScopeId = monitored.FrameScope, CapturedAtUtc = "2026-01-01T00:00:00Z",
                CapturedAtRealtime = time, Jpeg = new byte[] { 1 }, VisibleHands = hands };
            var process = monitored.BeginVerification(lane: VerificationLane.Temporal);
            var crops = new[] { Observation("hands-1", 1, "both"), Observation("hands-2", 2, "both") };
            ActionVerificationProtocol.CreateRequest(monitored, process, crops[1], crops);
            var state = monitored.BeginVerification(lane: VerificationLane.Static);
            ActionVerificationProtocol.CreateRequest(monitored, state, Observation("result-2", 2), null);
            monitored.Accept(state, Reply(state, ActionRequirementSession.Yes));
            check(monitored.CanConfirmActionCompletion, "linear manual confirmation remains available with a process window in flight");
            monitored.ConfirmActionCompletion(3);
            check(monitored.IsCurrent(process) && !monitored.CanAdvance,
                "human confirmation does not cancel a pending violation check");
            var breach = Reply(process, ActionRequirementSession.Observed);
            breach.violation_observations = breach.results;
            breach.results = Array.Empty<ActionCheckResult>();
            check(monitored.Accept(process, breach) && monitored.HasLatchedViolation && !monitored.CanAdvance,
                "a late violation still blocks a manually confirmed action");

            const string customRule = "The applicator touches the work surface during transfer.";
            var savedAction = saved.steps[0].actions[0];
            savedAction.process_reviews = savedAction.process_reviews.Append(new ProcessReview { mode = ProcessReview.ViolationOnly,
                source = "author_edit", source_reference = customRule, description = customRule, reviewed = true }).ToArray();
            monitored = new ActionRequirementSession(saved, splitVerification: true);
            if (monitored.Phase == ActionCheckPhase.Preconditions) Pass(monitored);
            process = monitored.BeginVerification(lane: VerificationLane.Temporal);
            crops = new[] { Observation("custom-1", 1, "both"), Observation("custom-2", 2, "both") };
            request = ActionVerificationProtocol.CreateRequest(monitored, process, crops[1], crops);
            context = JObject.Parse((string)JObject.Parse(request)["input"][0]["text"]);
            var customCheck = process.Checks.Single(q => q.condition == customRule);
            check(context["violation_only_checks"].Any(q => (string)q["description"] == customRule),
                "the headset sends a nurse-authored Watch out without an instruction quote");
            breach = Reply(process, ActionRequirementSession.Observed);
            breach.violation_observations = breach.results.Where(q => q.requirement_id == customCheck.requirement_id).ToArray();
            breach.results = Array.Empty<ActionCheckResult>();
            check(monitored.Accept(process, breach) && monitored.HasLatchedViolation && !monitored.CanAdvance,
                "a witnessed violation of a nurse-authored rule blocks progression");

            edited.postconditions = Array.Empty<ActionRequirement>();
            var manual = new ActionRequirementSession(ActionRequirementEditing.ReadyToSave(result));
            Pass(manual);
            check(!manual.CanAdvance && manual.CurrentAction.manual_completion_required, "review cannot replace required manual completion");
        }

        static void CheckBurnCareStart(string directory, Action<bool, string> check)
        {
            string file = Path.Combine(directory, "burn_care_action_requirements.json");
            var source = JObject.Parse(File.ReadAllText(Path.Combine(directory, "burn_care_procedure.json")));
            var plan = ActionProcedureJson.Parse(File.ReadAllText(file));
            var actions = plan.steps.SelectMany(step => step.actions).ToArray();
            check(plan.linear_execution && plan.steps.Select(step => step.step_name)
                .SequenceEqual(source["steps"].Select(step => (string)step["title"])) &&
                plan.instruction == (string)source["instruction"] && plan.instruction.EndsWith(plan.completion_note, StringComparison.Ordinal),
                "the linear Burn Care plan preserves the original steps, instruction and closing note");
            check(actions.Select(a => a.action_id).SequenceEqual(Enumerable.Range(1, 6).Select(n => "A" + n)) &&
                actions.All(a => a.dependencies.Length == 0 && a.conditional_dependencies.Length == 0) &&
                actions.Sum(a => a.process_reviews.Count(r => r.mode == ProcessReview.ViolationOnly && r.reviewed)) == 3,
                "Burn Care contains six ordered actions and three enabled demo violation rules");
            check(actions.All(a => a.roi_attempt_tracking && a.attempt_conditions.Length == 2),
                "Every action in the Burn Care demo has ROI activity and end cues");
            var names = ActionSupplyChecks.Inventory(plan);
            check(names.SequenceEqual(new[] { "Gloves", "Burn ointment", "Non-stick pad" }), "one entry per tabletop supply");
            var batches = ActionSupplyChecks.InventoryBatches(names, 4).ToArray();
            check(batches.Select(b => b.Length).SequenceEqual(new[] { 3 }) && batches.SelectMany(b => b).SequenceEqual(names),
                "all three items fit one start-screen batch");
            // The ointment action has both a result check and a Watch out rule, so it carries the failure and breach cases.
            const string Ruled = "A5";
            double time = 0;
            ActionObservationFrame Frame(ActionRequirementSession session, string hands = null) => new()
            {
                FrameId = "frame-" + (++time), ScopeId = session.FrameScope, CapturedAtUtc = "time",
                CapturedAtRealtime = time, Jpeg = new byte[] { 1 }, VisibleHands = hands
            };

            void AcceptState(ActionRequirementSession session, VerificationLane lane, string applicability = "applies")
            {
                var ticket = session.BeginVerification(ActionVerificationMode.Condition, lane);
                var request = JObject.Parse(ActionVerificationProtocol.CreateRequest(session, ticket, Frame(session), null));
                var reply = Reply(ticket, ActionRequirementSession.Yes);
                reply.action_applicability = applicability;
                check(request["input"].Count(row => (string)row["type"] == "image") == 1 &&
                    !request.ToString().Contains("supply_boxes") && session.Accept(ticket, reply),
                    "Burn Care state check uses one current image without localization");
            }

            ActionVerificationTicket HandWindow(ActionRequirementSession session, out ActionObservationFrame[] frames)
            {
                var ticket = session.BeginVerification(ActionVerificationMode.AtomicVQA, VerificationLane.Temporal);
                frames = new[] { Frame(session, "both"), Frame(session, "both") };
                var request = JObject.Parse(ActionVerificationProtocol.CreateRequest(session, ticket, frames[1], frames));
                var payload = JObject.Parse((string)request["input"][0]["text"]);
                check((string)payload["verification_scope"] == "hand_roi_sequence" && payload["current_frame"] == null &&
                    request["input"].Count(row => (string)row["type"] == "image") == 2 &&
                    ticket.Checks.Any(q => q.category == "end") && ticket.Checks.All(q => q.UsesRecentFrames),
                    "The Burn Care process request carries one ROI sequence with timing and any process rules");
                return ticket;
            }

            ActionVerificationReply HandReply(ActionVerificationTicket ticket, string start, string end,
                string ruleStatus = ActionRequirementSession.NotObserved, bool activeAtLastFrame = false)
            {
                var reply = Reply(ticket, ActionRequirementSession.Yes);
                var checks = ticket.Checks.ToDictionary(q => q.requirement_id);
                foreach (var result in reply.results)
                {
                    var q = checks[result.requirement_id];
                    result.status = q.IsViolationOnly ? ruleStatus : q.category == "initiation" ? start : end;
                    result.frame_ids = q.category == "end" ? ticket.RecentFrameIds :
                        new[] { activeAtLastFrame ? ticket.RecentFrameIds.Last() : ticket.RecentFrameIds[0] };
                }
                reply.violation_observations = reply.results.Where(r => checks[r.requirement_id].IsViolationOnly).ToArray();
                reply.results = reply.results.Where(r => !checks[r.requirement_id].IsViolationOnly).ToArray();
                return reply;
            }

            void AcceptHand(ActionRequirementSession session, ActionVerificationTicket ticket, ActionVerificationReply reply)
            {
                var envelope = new JObject
                {
                    ["status"] = "completed",
                    ["steps"] = new JArray(new JObject { ["type"] = "model_output", ["content"] = new JArray(
                        new JObject { ["type"] = "text", ["text"] = JObject.FromObject(reply).ToString() }) })
                };
                check(session.Accept(ticket, ActionVerificationProtocol.Parse(envelope.ToString(), ticket), time),
                    "Burn Care parses and accepts a simulated model reply");
            }

            void CheckFinalResult(ActionRequirementSession session, bool ruled)
            {
                const string blockedView = "Your hand covers the lower edge of the pad. Move your hand aside so the whole pad is visible.";

                void AcceptOutcome(string status, string failedRequirement = null)
                {
                    var ticket = session.BeginVerification(ActionVerificationMode.Condition, VerificationLane.Static);
                    var frame = Frame(session);
                    var request = JObject.Parse(ActionVerificationProtocol.CreateRequest(session, ticket, frame, null));
                    var reply = Reply(ticket, ActionRequirementSession.Yes);
                    foreach (var result in reply.results.Where(r => r.requirement_id == failedRequirement))
                    {
                        result.status = status;
                        if (status == ActionRequirementSession.Unknown) result.reason = blockedView;
                    }
                    check(ticket.Checks.All(q => q.category == "postcondition") &&
                        request["input"].Count(row => (string)row["type"] == "image") == 1 &&
                        ((string)request["system_instruction"]).Contains("State the visible cause when supported") &&
                        frame.CapturedAtRealtime > session.LastResultTime && session.Accept(ticket, reply, time),
                        "A fresh full image checks the outcome and asks for the cause of any unclear view");
                }

                if (ruled)
                {
                    AcceptOutcome(ActionRequirementSession.No, Ruled + "_POST1");
                    check(session.RecheckingResult && session.AwaitingManualRecheck && !session.CanAdvance &&
                        session.History.Any(h => h.event_type == "correction_needed" && h.frame_ids.Length == 1),
                        "The first definite Post failure asks for correction and pauses automatic checks");
                    AcceptOutcome(ActionRequirementSession.Unknown, Ruled + "_POST1");
                    check(session.AwaitingBetterView && session.AwaitingManualRecheck && !session.CanAdvance &&
                        session.Result(Ruled + "_POST1").reason == blockedView,
                        "An unclear manual recheck keeps the visible cause and waits for a better view");
                }
                AcceptOutcome(ActionRequirementSession.Yes);
                check(!session.AwaitingManualRecheck && !session.RecheckingResult, "A passing Post clears manual recheck");
            }

            void CheckAttempt(ActionRequirementSession session, bool useLaterWindow, bool manualEnd = false)
            {
                var ready = HandWindow(session, out var first);
                check(session.Phase == ActionCheckPhase.Ready && !session.CanCheckStatic &&
                    ready.Checks[0].category == "initiation" &&
                    ready.Checks.Count(q => q.IsViolationOnly) == session.CurrentAction.process_reviews.Count(r => r.mode == ProcessReview.ViolationOnly),
                    "Ready requests activity, end and applicable process rules in one call");

                if (manualEnd) session.RequestResultCheck(time);
                AcceptHand(session, ready, HandReply(ready, ActionRequirementSession.Yes,
                    manualEnd ? ActionRequirementSession.Unknown : ActionRequirementSession.Yes, activeAtLastFrame: useLaterWindow));
                if (useLaterWindow)
                {
                    check(session.Phase == ActionCheckPhase.InProgress && !session.CanCheckStatic,
                        "A claimed release cannot override work seen in the same or a later crop");
                    check(session.RetryWindow == null && session.TemporalThrough == first.Last().CapturedAtRealtime,
                        "The accepted Ready window is consumed without replay");
                    var next = HandWindow(session, out var later);
                    check(!next.Checks.Any(q => q.category == "initiation") && !later.Intersect(first).Any(),
                        "InProgress checks the end and rules on a new sequence");
                    AcceptHand(session, next, HandReply(next, ActionRequirementSession.Unknown, ActionRequirementSession.Yes));
                }

                check(session.Phase == ActionCheckPhase.AttemptEnded &&
                    session.CanCheckStatic == session.HasStaticChecks && !session.CanCheckHandWindow &&
                    !session.CanAdvance && !session.ResultCheckRequested,
                    "An end in the same Ready window or a later window opens the outcome gate");
                if (manualEnd)
                {
                    session.ResumeAttempt();
                    check(session.Phase == ActionCheckPhase.InProgress && session.CanCheckHandWindow && !session.CanCheckStatic,
                        "Still working reopens temporal monitoring on the same attempt");
                    session.RequestResultCheck(time);
                }
                if (session.HasStaticChecks) CheckFinalResult(session, session.CurrentAction.action_id == Ruled);
                if (session.RequiresManualConfirmation)
                {
                    check(session.CanConfirmActionCompletion && session.ManualConfirmationItems.Length != 0 && !session.CanAdvance,
                        "An observed end and a passing visual result cannot replace the caregiver's confirmation");
                    session.ConfirmActionCompletion(time);
                }
            }

            foreach (bool stuck in new[] { false, true })
            {
                var run = new ActionRequirementSession(plan, splitVerification: true);
                run.ConfigureInference(stuck);
                foreach (var action in actions)
                {
                    check(run.CurrentAction.action_id == action.action_id && run.RequiredSupplies.Count == 0 && !run.CanAdvance,
                        "Burn Care starts each ordered action without a per-action inventory gate");
                    if (run.CheckingApplicability)
                    {
                        check(action.action_id == "A3", "the stuck-dressing action has the conditional trigger");
                        AcceptState(run, VerificationLane.Combined, ActionRequirementSession.Unknown);
                        check(run.CheckingApplicability && !run.CanAdvance, "an unclear trigger waits for the caregiver");
                        run.ConfirmApplicability(stuck);
                        if (!stuck)
                        {
                            check(run.CanAdvance && run.Applicability == ActionRequirementSession.NotApplicable,
                                "a dressing that is not stuck skips the optional action");
                            run.Advance();
                            continue;
                        }
                    }
                    if (run.Phase == ActionCheckPhase.Preconditions) AcceptState(run, VerificationLane.Combined);
                    if (action.action_id == Ruled)
                    {
                        var undecided = HandWindow(run, out _);
                        AcceptHand(run, undecided, HandReply(undecided, ActionRequirementSession.Unknown,
                            ActionRequirementSession.Yes, ActionRequirementSession.Observed));
                        check(run.Phase == ActionCheckPhase.Ready && !run.CanAdvance && !run.HasLatchedViolation &&
                            run.RetryWindow == null, "Unknown activity keeps Ready and discards out-of-phase end and violation results");
                        if (stuck)
                        {
                            var violation = HandWindow(run, out _);
                            AcceptHand(run, violation, HandReply(violation, ActionRequirementSession.Yes,
                                ActionRequirementSession.Yes, ActionRequirementSession.Observed));
                            check(run.HasLatchedViolation && !run.CanAdvance && !run.CanCheckStatic &&
                                !run.History.Any(h => h.event_type == "attempt_ended" && h.attempt_id == run.AttemptId),
                                "A witnessed breach in the first active window blocks even when the response reports an end");
                            run.RetryCurrentAction();
                            check(!run.HasLatchedViolation && run.Phase == ActionCheckPhase.Ready &&
                                run.History.Any(h => h.event_type == "rule_violation"), "Retry keeps the original breach on record");
                        }
                    }
                    CheckAttempt(run, useLaterWindow: action.action_id == Ruled && !stuck,
                        manualEnd: stuck && (action.action_id == "A1" || action.action_id == Ruled));
                    check(run.CanAdvance && run.ShouldAutoAdvance(true, false),
                        "A successfully verified Burn Care action can advance automatically");
                    run.Advance();
                }
                check(run.Completed, "both conditional branches reach the Burn Care completion screen");
            }

            var session = new ActionRequirementSession(plan, splitVerification: true);
            session.Restart();
            check(session.StepIndex == 0 && session.CurrentAction.action_id == "A1" && !session.CanAdvance && !session.Completed,
                "Burn Care restarts at handwashing with manual confirmation pending");
        }

        static void CheckSupplies(Func<ActionProcedure> example, Action<bool, string> check,
            Action<System.Action, string> rejects, Action<System.Action, string> blocks)
        {
            Func<ActionProcedure> withSupplies = () =>
            {
                var p = example(); var a = p.steps[0].actions[0];
                a.preconditions = Array.Empty<ActionRequirement>();
                a.tools = new[] { "scissors", " SCISSORS ", "" }; a.materials = new[] { "gauze", "scissors" };
                return p;
            };
            var plan = withSupplies(); var s = new ActionRequirementSession(plan);
            check(s.Phase == ActionCheckPhase.Preconditions && s.CurrentChecks.Length == 2,
                "tools/materials create a preparation phase even without authored preconditions");
            check(s.RequiredSupplies.Select(q => q.object_query).SequenceEqual(new[] { "scissors", "gauze" }),
                "supply names are trimmed and deduplicated across tools/materials");
            check(plan.steps[0].actions[0].preconditions.Length == 0 && s.Procedure.steps[0].actions[0].preconditions.Length == 0,
                "runtime presence checks do not rewrite the reviewed plan");
            blocks(s.Advance, "supplies must be confirmed before action completion");
            var t = s.BeginVerification(); var unknown = Reply(t, ActionRequirementSession.Unknown);
            s.Accept(t, unknown);
            check(s.Phase == ActionCheckPhase.Preconditions && !s.CanAdvance, "out-of-view supplies remain unresolved");
            t = s.BeginVerification(); var partial = Reply(t, ActionRequirementSession.Yes);
            partial.results[1].status = ActionRequirementSession.Unknown;
            rejects(() => s.Accept(t, partial), "partial visibility cannot publish spatial boxes");
            partial.supply_boxes = Array.Empty<ActionSupplyBox>(); s.Accept(t, partial);
            check(s.Phase == ActionCheckPhase.Preconditions, "one visible item cannot pass all required supplies");
            t = s.BeginVerification(); var valid = Reply(t, ActionRequirementSession.Yes);
            valid.supply_boxes = Array.Empty<ActionSupplyBox>();
            rejects(() => s.Accept(t, valid), "all-visible reply must localize every required supply");
            s.Fail(t, "Malformed locations");
            check(s.CurrentChecks.All(q => s.Result(q.requirement_id).status == ActionRequirementSession.Unknown),
                "malformed localization revokes previous automated presence results");
            t = s.BeginVerification(); valid = Reply(t, ActionRequirementSession.Yes);
            var boxes = valid.supply_boxes;
            valid.supply_boxes = new[] { boxes[0], boxes[0] };
            rejects(() => s.Accept(t, valid), "duplicate box IDs rejected");
            valid.supply_boxes = boxes;
            boxes[0].box_2d = new[] { 100, 200, 100, 400 };
            rejects(() => s.Accept(t, valid), "zero-height box rejected");
            boxes[0].box_2d = new[] { -1, 200, 300, 400 };
            rejects(() => s.Accept(t, valid), "out-of-range box rejected instead of clamped");
            boxes[0].box_2d = new[] { 300, 400, 100, 200 };
            rejects(() => s.Accept(t, valid), "reversed box rejected");
            boxes[0].box_2d = new[] { 100, 200, 300, 400 };
            var schema = JObject.Parse(ActionProcedureJson.ReplySchema(t));
            check((int)schema["properties"]["supply_boxes"]["maxItems"] == 2 &&
                (int)schema["properties"]["supply_boxes"]["items"]["properties"]["box_2d"]["minItems"] == 4,
                "reply schema bounds box count and coordinate length");
            var request = JObject.Parse(ActionVerificationProtocol.CreateRequest(s, t, new byte[] { 1 }, "test-time"));
            var context = JObject.Parse((string)request["input"][0]["text"]);
            check(((JArray)context["required_supplies"]).Count == 2 && (string)context["required_supplies"][0]["name"] == "scissors",
                "same verification request carries the supply names and check IDs");
            check(((string)context["supply_box_format"]).StartsWith("[y_min,x_min,y_max,x_max]"),
                "both backends receive the V2 y-first coordinate convention");
            s.Accept(t, valid);
            check(s.Phase == ActionCheckPhase.Completion && !s.CanAdvance,
                "all supplies and boxes permit execution without claiming action completion");
            check(s.History.Count(h => h.event_type == "precondition_confirmed") == 2,
                "supply confirmations are recorded in precondition history");
            Pass(s); check(s.CanAdvance, "action result still requires its own fresh verification");
            t = s.BeginVerification(); var extra = Reply(t, ActionRequirementSession.Yes);
            extra.supply_boxes = boxes;
            rejects(() => s.Accept(t, extra), "completion cannot introduce unrequested spatial boxes");
            s.Fail(t, "Unexpected boxes");
            check(JObject.Parse(ActionProcedureJson.ReplySchema(t))["properties"]["supply_boxes"] == null,
                "non-supply phases omit the localization schema");

            s = new ActionRequirementSession(withSupplies()); t = s.BeginVerification(); valid = Reply(t, ActionRequirementSession.Yes);
            s.RetryCurrentAction();
            check(!s.Accept(t, valid) && s.Phase == ActionCheckPhase.Preconditions, "old supply reply cannot resolve a retried action");
            foreach (var q in s.CurrentChecks.ToArray()) s.Confirm(q.requirement_id);
            check(s.Phase == ActionCheckPhase.Completion && s.RequiredSupplies.All(q => s.IsHumanConfirmed(q.requirement_id)),
                "explicit supply confirmations retain human provenance without manufactured boxes");
            var conditional = withSupplies(); conditional.steps[0].actions[0].applicability_condition = "The source condition holds.";
            s = new ActionRequirementSession(conditional); s.ConfirmApplicability(false);
            check(s.CanAdvance && s.CurrentChecks.Length == 0, "inapplicable action skips its unused supplies");
            s = new ActionRequirementSession(conditional); s.ConfirmApplicability(true);
            check(s.Phase == ActionCheckPhase.Preconditions && s.CurrentChecks.Length == 2, "applicable action checks supplies before execution");
            var collision = withSupplies(); var original = example().steps[0].actions[0].preconditions[0];
            original.requirement_id = "A1__supply_1"; collision.steps[0].actions[0].preconditions = new[] { original };
            s = new ActionRequirementSession(collision);
            check(s.CurrentChecks.Select(q => q.requirement_id).Distinct().Count() == 3, "runtime supply IDs cannot collide with authored criteria");
        }

        static ActionVerificationReply Reply(ActionVerificationTicket t, string status) => new()
        { request_id = t.RequestId, step_id = t.StepId, action_id = t.ActionId, phase = t.Phase, action_applicability = "applies",
            results = t.Checks.Select(q => new ActionCheckResult { requirement_id = q.requirement_id, status = status, reason = "Test observation for " + q.requirement_id,
                frame_ids = q.category == "error_compliance" && t.RecentFrameIds.Length > 0 ? t.RecentFrameIds : new[] { t.CurrentFrameId ?? "current" } }).ToArray(),
            supply_boxes = status == ActionRequirementSession.Yes ? ActionSupplyChecks.Supplies(t).Select(q =>
                new ActionSupplyBox { requirement_id = q.requirement_id, box_2d = new[] { 100, 200, 300, 400 } }).ToArray() : Array.Empty<ActionSupplyBox>() };
        static void PassStatus(ActionRequirementSession s, string status) { var t = s.BeginVerification(); s.Accept(t, Reply(t, status)); }
        static void Pass(ActionRequirementSession s) => PassStatus(s, ActionRequirementSession.Yes);
    }
}
