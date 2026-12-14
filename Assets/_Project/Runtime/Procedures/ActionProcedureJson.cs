using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace HomeCare.Procedures.Actions
{
    public static class ActionProcedureJson
    {
        public const string Version = "action_requirements_v1";
        static readonly string[] ErrorTypes = { "wrong_object", "spatial_error", "technique_error", "measurement_error", "timing_parameter_error" };
        public static string[] SupportedErrorTypes => ErrorTypes.ToArray();
        public static string Serialize(object value) => JsonConvert.SerializeObject(value, Formatting.Indented);
        public static JObject Object(string json) => JObject.Parse(json,
            new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });

        public static ActionProcedure Parse(string json, bool requireRequirements = true)
        {
            var root = Object(json);
            foreach (var property in root.Descendants().OfType<JProperty>())
            {
                if (property.Name == "error_assistance") ValidateAssistanceFields(property.Value, false);
                if (property.Name.StartsWith("evidence", StringComparison.OrdinalIgnoreCase) || property.Name == "execution_constraints")
                    throw new ArgumentException("This action-flow format does not contain " + property.Name + ".");
                if ((property.Name == "vqa_question" && property.Value.Type != JTokenType.String) ||
                    (property.Name == "vqa_reviewed" && property.Value.Type != JTokenType.Boolean))
                    throw new ArgumentException("Expected a text VQA question and a boolean review flag.");
            }
            var procedure = root.ToObject<ActionProcedure>();
            Validate(procedure, requireRequirements);
            return procedure;
        }

        public static void Validate(ActionProcedure p, bool requirements = true)
        {
            if (p == null || p.schema_version != Version) throw new ArgumentException("Expected " + Version + ".");
            Need(p.procedure_title, "procedure_title"); Need(p.instruction, "instruction");
            if (p.steps == null || p.steps.Length == 0 || p.steps.Any(s => s == null || s.actions == null || s.actions.Length == 0))
                throw new ArgumentException("A procedure must have steps containing actions.");
            var steps = Unique(p.steps, s => s.step_id, "step");
            var all = p.steps.SelectMany(s => s.actions).ToArray();
            if (all.Any(a => a == null)) throw new ArgumentException("Null action.");
            var actions = Unique(all, a => a.action_id, "action");
            var predicates = new HashSet<string>();
            var requirementsById = new HashSet<string>();
            foreach (var step in p.steps)
            {
                Need(step.step_name, "step_name"); Refs(step.dependencies, steps.Keys, step.step_id);
                foreach (var a in step.actions)
                {
                    Need(a.instruction, a.action_id + " instruction"); Quote(a.original_text, p.instruction);
                    Refs(a.dependencies, actions.Keys, a.action_id);
                    if (a.conditional_dependencies == null || a.preconditions == null || a.postconditions == null || a.error_criteria == null ||
                        a.associated_constraints == null || a.actor == null || a.tools == null || a.materials == null || a.contact_media == null || a.targets == null)
                        throw new ArgumentException(a.action_id + ": arrays cannot be null.");
                    foreach (var edge in a.conditional_dependencies)
                    {
                        if (edge == null) throw new ArgumentException("Null conditional dependency.");
                        Refs(new[] { edge.action_id }, actions.Keys, a.action_id); Need(edge.condition, "conditional dependency condition");
                    }
                    foreach (var text in a.associated_constraints) Quote(text, p.instruction);
                    if (requirements && a.postconditions.Length == 0 && !a.manual_completion_required)
                        throw new ArgumentException(a.action_id + " needs an image postcondition or explicit manual completion.");
                    if (a.manual_completion_required && a.postconditions.Length != 0)
                        throw new ArgumentException(a.action_id + ": manual completion is reserved for Actions without image postconditions.");
                    foreach (var q in a.preconditions.Concat(a.postconditions))
                    {
                        if (q == null) throw new ArgumentException("Null requirement.");
                        Id(q.requirement_id, predicates); requirementsById.Add(q.requirement_id);
                        Need(q.condition, "condition"); Provenance(q.source, q.source_reference, q.requires_expert_review, p.instruction);
                        ValidateQuestion(q, q.requirement_id);
                    }
                    foreach (var e in a.error_criteria) CheckError(e, p, predicates, false, actions.Keys);
                    ValidateAttemptConditions(a, a.attempt_conditions, a.preconditions.Concat(a.postconditions).Select(q => q.condition));
                    ValidateProcessReviews(a.process_reviews, p.instruction, a.action_id);
                }
            }
            if (p.procedure_error_criteria == null) throw new ArgumentException("Null procedure_error_criteria.");
            foreach (var e in p.procedure_error_criteria) CheckError(e, p, predicates, true, actions.Keys);
            foreach (var e in all.SelectMany(a => a.error_criteria).Concat(p.procedure_error_criteria))
                Refs(e.related_requirement_ids, requirementsById, null);
            var localClaims = new HashSet<string>(all.SelectMany(a => a.preconditions.Concat(a.postconditions)).Select(q => ClaimKey(q.condition))
                .Concat(all.SelectMany(a => a.error_criteria).Select(e => ClaimKey(e.compliance_condition))));
            foreach (var error in p.procedure_error_criteria)
                if (localClaims.Contains(ClaimKey(error.compliance_condition)))
                    throw new ArgumentException("A shared rule duplicates an existing local condition; keep the local check and omit this global copy: " + error.criterion_id);
            foreach (var action in all)
            {
                var claims = new HashSet<string>(action.preconditions.Concat(action.postconditions).Select(q => ClaimKey(q.condition)));
                if (action.error_criteria.Any(e => claims.Contains(ClaimKey(e.compliance_condition))))
                    throw new ArgumentException(action.action_id + ": an error criterion duplicates a requirement.");
            }
            var edges = new Dictionary<string, HashSet<string>>();
            foreach (var step in p.steps)
                foreach (var a in step.actions)
                    edges[a.action_id] = new HashSet<string>(a.dependencies.Concat(a.conditional_dependencies.Select(d => d.action_id))
                        .Concat(step.dependencies.SelectMany(s => steps[s].actions).Select(x => x.action_id)));
            var visiting = new HashSet<string>(); var done = new HashSet<string>();
            foreach (var id in actions.Keys) Visit(id, edges, visiting, done);
        }

        public static bool IsSingleQuestion(string text)
        {
            var q = text?.Trim();
            return !string.IsNullOrEmpty(q) && q.Any(char.IsLetterOrDigit) &&
                q.IndexOfAny(new[] { '?', '？', '\n', '\r' }) == q.Length - 1 && (q.EndsWith("?") || q.EndsWith("？"));
        }

        static void ValidateAssistanceFields(JToken token, bool generated)
        {
            var fields = new[] { "error", "correction", "recovery_type", "source_reference" };
            if (!(token is JObject draft) || fields.Any(k => draft[k]?.Type != JTokenType.String) ||
                draft.Properties().Any(x => !fields.Contains(x.Name) && (generated || x.Name != "reviewed" || x.Value.Type != JTokenType.Boolean)) ||
                !ErrorAssistance.Modes.Contains((string)draft["recovery_type"]))
                throw new ArgumentException("Invalid error_assistance fields, approval or recovery_type.");
        }

        public static bool CanApprove(ErrorAssistance d) => d != null && !string.IsNullOrWhiteSpace(d.error) &&
            !string.IsNullOrWhiteSpace(d.correction) && !string.IsNullOrWhiteSpace(d.source_reference);

        public static void ValidateAssistanceDrafts(JObject batch, string instruction, string nursePrior)
        {
            foreach (var action in batch["action_updates"])
                if (action["attempt_conditions"] != null && (!(action["attempt_conditions"] is JArray cues) || cues.Count != 0))
                    throw new ArgumentException("Do not generate start or end conditions.");
            foreach (var row in batch.Descendants().OfType<JObject>().Where(o => o["vqa_question"] != null))
            {
                if ((string)row["mode"] == ProcessReview.Manual && row["error_assistance"] == null) continue;
                ValidateAssistanceFields(row["error_assistance"], true);
                var draft = row["error_assistance"].ToObject<ErrorAssistance>();
                string quote = draft.source_reference;
                if (quote.Length > 0 && (string.IsNullOrWhiteSpace(quote) || (!instruction.Contains(quote) && !(nursePrior ?? "").Contains(quote))))
                    throw new ArgumentException("Correction source must quote the instruction or supplied nurse note.");
                if ((draft.correction.Length > 0 || draft.recovery_type != "human_confirmation") && !CanApprove(draft))
                    throw new ArgumentException("Unsupported guidance must use human_confirmation and an empty correction.");
            }
        }

        static void ValidateQuestion(VisualQuestion item, string id)
        {
            var d = item.error_assistance;
            if (d != null && (item is AttemptCondition || item is ProcessReview process && process.mode == ProcessReview.Manual ||
                !ErrorAssistance.Modes.Contains(d.recovery_type) || d.reviewed && !CanApprove(d)))
                throw new ArgumentException(id + " invalid guidance or missing approved correction and source.");
            if (string.IsNullOrEmpty(item.vqa_question) && !item.vqa_reviewed) return;
            if (item is ProcessReview review && review.mode == ProcessReview.Manual)
                throw new ArgumentException(id + " human confirmation cannot have a VQA question.");
            if (!IsSingleQuestion(item.vqa_question))
                throw new ArgumentException(id + " needs one visual question ending in ? or ？.");
        }

        // New authoring responses must be complete. Existing saved plans may omit VQA entirely.
        public static void ValidateGeneratedQuestions(JObject batch)
        {
            if (batch.Descendants().OfType<JProperty>().Any(p =>
                p.Name.Equals("reviewed", StringComparison.OrdinalIgnoreCase) ||
                (p.Name.Equals("error_assistance", StringComparison.OrdinalIgnoreCase) && p.Name != "error_assistance")))
                throw new ArgumentException("A model cannot approve error_assistance or other review fields.");
            if (batch.Descendants().OfType<JProperty>().Any(p => p.Name.Equals("vqa_reviewed", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Only a human may set vqa_reviewed. Omit it from generated JSON.");
            void Check(JToken owner, string field)
            {
                if (!(owner[field] is JArray rows)) throw new ArgumentException("Missing " + field + " array.");
                foreach (var row in rows)
                {
                    if (!(row is JObject item) || item["vqa_question"]?.Type != JTokenType.String)
                        throw new ArgumentException(field + " entries need a string vqa_question.");
                    var question = (string)item["vqa_question"];
                    bool manual = field == "process_reviews" && (string)item["mode"] == ProcessReview.Manual;
                    if (manual ? question != "" : !IsSingleQuestion(question))
                        throw new ArgumentException(field + " needs one visual question per item ending in ?, or an empty string for manual_confirmation.");
                }
            }
            foreach (var action in batch["action_updates"])
                foreach (var name in new[] { "preconditions", "postconditions", "error_criteria", "process_reviews" })
                    Check(action, name);
            Check(batch, "procedure_error_criteria");
        }

        static void ValidateAttemptConditions(ProcedureAction action, AttemptCondition[] items, IEnumerable<string> states)
        {
            var id = action.action_id;
            if (items == null) throw new ArgumentException(id + " needs an attempt_conditions array.");
            if (items.Length == 0) return;
            var kinds = new HashSet<string>();
            var changes = new HashSet<(string, string)>();
            var checks = new HashSet<string>(states.Select(ClaimKey));
            foreach (var item in items)
            {
                if (item == null || (item.kind != AttemptCondition.Initiation && item.kind != AttemptCondition.End) || !kinds.Add(item.kind))
                    throw new ArgumentException(id + " allows at most one initiation and one end condition.");
                if (item.source != "explicit_instruction" && item.source != "expert_prior")
                    throw new ArgumentException(id + " needs a quote from this Action or a supplied nurse note.");
                Provenance(item.source, item.source_reference, false, action.original_text);
                Need(item.earlier, id + " " + item.kind + " earlier observation");
                Need(item.later, id + " " + item.kind + " later observation");
                ValidateQuestion(item, id + " " + item.kind);
                string earlier = ClaimKey(item.earlier), later = ClaimKey(item.later);
                if (earlier.Length == 0 || later.Length == 0 || earlier == later || !changes.Add((earlier, later)))
                    throw new ArgumentException(id + " needs distinct earlier and later observations for each transition.");
                if (checks.Contains(later))
                    throw new ArgumentException(id + " " + item.kind + " must describe a change in interaction, not repeat a precondition or postcondition.");
            }
        }

        public static void ValidateProcessReviews(ProcessReview[] reviews, string instruction, string actionId)
        {
            if (reviews == null) throw new ArgumentException(actionId + " needs a process_reviews array.");
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in reviews)
            {
                if (item == null || (item.mode != ProcessReview.ViolationOnly && item.mode != ProcessReview.Manual))
                    throw new ArgumentException(actionId + " has an invalid process review mode.");
                Need(item.description, actionId + " process review description");
                ValidateQuestion(item, actionId + " " + item.mode);
                if (!seen.Add(item.description.Trim())) throw new ArgumentException(actionId + " duplicates a process review.");
                if (item.source != "explicit_instruction" && item.source != "expert_prior")
                    throw new ArgumentException(actionId + " needs an instruction or supplied nurse quote for each process review.");
                Provenance(item.source, item.source_reference, false, instruction);
            }
        }

        static void Visit(string id, Dictionary<string, HashSet<string>> edges, HashSet<string> visiting, HashSet<string> done)
        {
            if (done.Contains(id)) return;
            if (!visiting.Add(id)) throw new ArgumentException("Dependency cycle at " + id);
            foreach (var dep in edges[id]) Visit(dep, edges, visiting, done);
            visiting.Remove(id); done.Add(id);
        }

        static void CheckError(ActionErrorCriterion e, ActionProcedure p, HashSet<string> ids, bool global, IEnumerable<string> actions)
        {
            if (e == null) throw new ArgumentException("Null error criterion.");
            Id(e.criterion_id, ids); Need(e.violation_condition, "violation_condition"); Need(e.compliance_condition, "compliance_condition");
            ValidateQuestion(e, e.criterion_id);
            if (!ErrorTypes.Contains(e.error_type)) throw new ArgumentException("Order/Missing are checked by the session, not generated VQA rules: " + e.error_type);
            Provenance(e.source, e.source_reference, e.requires_expert_review, p.instruction);
            if (e.related_requirement_ids == null || e.relevant_action_ids == null) throw new ArgumentException("Null criterion references.");
            if (global && e.relevant_action_ids.Length == 0) throw new ArgumentException("A global rule must identify relevant actions.");
            Refs(e.relevant_action_ids, actions, null);
        }

        static Dictionary<string, T> Unique<T>(IEnumerable<T> values, Func<T, string> id, string kind)
        {
            var result = new Dictionary<string, T>();
            foreach (var value in values) { var key = id(value); Need(key, kind + " id"); if (result.ContainsKey(key)) throw new ArgumentException("Duplicate " + kind + " ID: " + key); result.Add(key, value); }
            return result;
        }
        static void Id(string id, HashSet<string> ids) { Need(id, "requirement/criterion id"); if (!ids.Add(id)) throw new ArgumentException("Duplicate predicate ID: " + id); }
        static void Refs(IEnumerable<string> refs, IEnumerable<string> valid, string self)
        {
            if (refs == null) throw new ArgumentException("Null dependencies/references.");
            var allowed = new HashSet<string>(valid); var seen = new HashSet<string>();
            foreach (var id in refs) if (id == null || id == self || !allowed.Contains(id) || !seen.Add(id)) throw new ArgumentException("Invalid reference: " + id);
        }
        static void Need(string text, string name) { if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("Missing " + name); }
        static string ClaimKey(string text) => new string(text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        static void Quote(string quote, string source) { Need(quote, "source quotation"); if (!source.Contains(quote)) throw new ArgumentException("Not an exact source quotation: " + quote); }
        static void Provenance(string source, string reference, bool review, string instruction)
        {
            Need(reference, "source_reference");
            if (source == "explicit_instruction") Quote(reference, instruction);
            else if (source != "graph_dependency" && source != "expert_prior" && source != "inferred" && source != "author_edit") throw new ArgumentException("Invalid requirement source: " + source);
            if (source == "inferred" && !review) throw new ArgumentException("Inferred requirements need expert review.");
        }

        public static JObject TaskGraph(ActionProcedure p) => JObject.FromObject(new
        {
            p.procedure_title, p.instruction, p.context_notes, p.review_notes,
            steps = p.steps.Select(s => new
            {
                s.step_id, s.step_name, s.step_description,
                actions = s.actions.Select(a => new
                {
                    a.action_id, a.instruction, a.original_text, a.applicability_condition,
                    a.actor, a.tools, a.materials, a.contact_media, a.targets, a.associated_constraints
                })
            })
        });

        // Keep the published v1 plan compatible with existing Unity and mobile readers.
        // Derived flags stay out of the model response.
        public static JObject NormalizeLinearUpdate(JObject response, ProcedureAction action)
        {
            void RequireFields(JObject obj, params string[] fields)
            {
                if (obj == null || obj.Count != fields.Length || fields.Any(name => !obj.ContainsKey(name)))
                    throw new ArgumentException("Expected fields: " + string.Join(", ", fields) + ".");
            }
            JArray ArrayField(JObject obj, string name) =>
                obj[name] as JArray ?? throw new ArgumentException("Missing " + name + " array.");

            RequireFields(response, "action_updates", "review_notes");
            var updates = ArrayField(response, "action_updates");
            if (updates.Count != 1 || !(updates[0] is JObject update) ||
                update["action_id"]?.Type != JTokenType.String || (string)update["action_id"] != action.action_id)
                throw new ArgumentException("The response must contain only the requested Action " + action.action_id + ".");
            RequireFields(update, "action_id", "pre", "post", "execution_rules", "manual_confirmations", "review_notes");
            var pre = update["pre"] as JObject;
            RequireFields(pre, "applies_if", "readiness_checks");
            if (pre["applies_if"]?.Type != JTokenType.String ||
                (string)pre["applies_if"] != (action.applicability_condition ?? ""))
                throw new ArgumentException("pre.applies_if must exactly preserve the Action's applicability condition.");

            var readiness = ArrayField(pre, "readiness_checks");
            var post = ArrayField(update, "post");
            var reviews = new JArray();
            foreach (var row in ArrayField(update, "execution_rules"))
            {
                var item = row as JObject;
                RequireFields(item, "description", "source", "source_reference", "vqa_question", "error_assistance");
                var process = (JObject)item.DeepClone();
                process["mode"] = ProcessReview.ViolationOnly;
                reviews.Add(process);
            }
            foreach (var row in ArrayField(update, "manual_confirmations"))
            {
                var item = row as JObject;
                RequireFields(item, "description", "source", "source_reference");
                var process = (JObject)item.DeepClone();
                process["mode"] = ProcessReview.Manual;
                process["vqa_question"] = "";
                reviews.Add(process);
            }

            return new JObject
            {
                ["action_updates"] = new JArray(new JObject
                {
                    ["action_id"] = action.action_id,
                    ["preconditions"] = readiness.DeepClone(),
                    ["postconditions"] = post.DeepClone(),
                    ["error_criteria"] = new JArray(),
                    ["manual_completion_required"] = post.Count == 0,
                    ["process_reviews"] = reviews,
                    ["review_notes"] = ArrayField(update, "review_notes").DeepClone()
                }),
                ["procedure_error_criteria"] = new JArray(),
                ["review_notes"] = ArrayField(response, "review_notes").DeepClone()
            };
        }

        public static ActionProcedure Merge(ActionProcedure graph, IEnumerable<string> batches)
        {
            var copy = Parse(Serialize(graph), false);
            var byId = copy.steps.SelectMany(s => s.actions).ToDictionary(a => a.action_id);
            var seen = new HashSet<string>(); var globals = new List<ActionErrorCriterion>();
            var notes = new List<string>(copy.review_notes ?? Array.Empty<string>());
            var aliases = new Dictionary<string, HashSet<string>>();
            foreach (var json in batches)
            {
                var batch = Object(json);
                ValidateGeneratedQuestions(batch);
                foreach (var draft in batch.Descendants().OfType<JProperty>().Where(x => x.Name == "error_assistance"))
                    ValidateAssistanceFields(draft.Value, true);
                foreach (var token in (JArray)batch["action_updates"])
                {
                    string id = (string)token["action_id"];
                    if (id == null || !byId.ContainsKey(id) || !seen.Add(id)) throw new ArgumentException("Unknown or duplicate Action update: " + id);
                    if (((JObject)token).Properties().Any(x => !new[] { "action_id", "manual_completion_required", "preconditions", "postconditions", "error_criteria", "process_reviews", "attempt_conditions", "review_notes" }.Contains(x.Name)))
                        throw new ArgumentException("An update tried to change the task graph.");
                    if (token["manual_completion_required"]?.Type != JTokenType.Boolean)
                        throw new ArgumentException(id + " needs an explicit manual_completion_required flag.");
                    byId[id].manual_completion_required = (bool)token["manual_completion_required"];
                    var normalized = NamespaceRequirementIds((JObject)token, aliases);
                    byId[id].preconditions = normalized["preconditions"].ToObject<ActionRequirement[]>();
                    byId[id].postconditions = normalized["postconditions"].ToObject<ActionRequirement[]>();
                    byId[id].error_criteria = normalized["error_criteria"].ToObject<ActionErrorCriterion[]>();
                    byId[id].process_reviews = ReadProcessReviews(token, copy.instruction);
                    // New batches omit timing. Preserve previously authored cues on existing plans.
                    if (token["attempt_conditions"] is JArray legacy && legacy.Count > 0)
                        byId[id].attempt_conditions = ReadAttemptConditions(token, byId[id]);
                    if (token["review_notes"] is JArray localNotes)
                        notes.AddRange(localNotes.Values<string>().Select(n => id + ": " + n));
                }
                globals.AddRange(batch["procedure_error_criteria"].ToObject<ActionErrorCriterion[]>());
                if (batch["review_notes"] is JArray batchNotes) notes.AddRange(batchNotes.Values<string>());
            }
            if (seen.Count != byId.Count) throw new ArgumentException("Not every Action was enriched.");
            var known = new HashSet<string>(byId.Values.SelectMany(a => a.preconditions.Concat(a.postconditions)).Select(q => q.requirement_id));
            foreach (var error in byId.Values.SelectMany(a => a.error_criteria).Concat(globals))
            {
                if (error == null || error.related_requirement_ids == null) throw new ArgumentException("Null error/reference array.");
                error.related_requirement_ids = error.related_requirement_ids.Select(id =>
                {
                    if (known.Contains(id)) return id;
                    if (aliases.TryGetValue(id, out var targets) && targets.Count == 1) return targets.Single();
                    throw new ArgumentException("Unknown or ambiguous requirement reference: " + id);
                }).ToArray();
            }
            copy.procedure_error_criteria = globals.ToArray(); copy.review_notes = notes.Distinct().ToArray(); Validate(copy); return copy;
        }

        // Validate locally so a bad quote is repaired in its own request, before the global pass.
        public static AttemptCondition[] ReadAttemptConditions(JToken update, ProcedureAction action)
        {
            if (!(update["attempt_conditions"] is JArray rows))
                throw new ArgumentException(action.action_id + " must supply attempt_conditions, using [] when none apply.");
            foreach (var row in rows)
                if (!(row is JObject item) || item.Properties().Any(p => p.Value.Type != JTokenType.String ||
                    (p.Name != "kind" && p.Name != "earlier" && p.Name != "later" && p.Name != "source" && p.Name != "source_reference" && p.Name != "vqa_question")))
                    throw new ArgumentException(action.action_id + " has unexpected attempt fields. Only a human can mark them reviewed.");
            var items = rows.ToObject<AttemptCondition[]>();
            if (!(update["preconditions"] is JArray pre) || !(update["postconditions"] is JArray post))
                throw new ArgumentException(action.action_id + " needs preconditions and postconditions arrays.");
            ValidateAttemptConditions(action, items, pre.Concat(post).Select(q => (string)q["condition"] ?? ""));
            return items;
        }

        public static ProcessReview[] ReadProcessReviews(JToken update, string instruction)
        {
            string id = (string)update["action_id"];
            if (!(update["process_reviews"] is JArray rows))
                throw new ArgumentException(id + " must supply process_reviews, using [] when none apply.");
            foreach (var row in rows)
                if (!(row is JObject item) || item.Properties().Where(p => p.Name != "error_assistance").Any(p => p.Value.Type != JTokenType.String ||
                    (p.Name != "mode" && p.Name != "description" && p.Name != "source" && p.Name != "source_reference" && p.Name != "vqa_question")))
                    throw new ArgumentException(id + " has unexpected process fields. Only a human can mark them reviewed.");
            var reviews = rows.ToObject<ProcessReview[]>();
            foreach (var r in reviews.Where(r => r.mode == ProcessReview.Manual)) r.error_assistance = null;
            ValidateProcessReviews(reviews, instruction, id);
            if (update["manual_completion_required"]?.Type == JTokenType.Boolean && (bool)update["manual_completion_required"] &&
                !reviews.Any(r => r.mode == ProcessReview.Manual))
                throw new ArgumentException(id + " needs a manual_confirmation entry describing what a person must confirm.");
            return reviews;
        }

        // Each request sees one Action, so model-local IDs such as R1 need an Action namespace.
        // Only identifiers/references change; source conditions and the task graph remain untouched.
        static JObject NamespaceRequirementIds(JObject input, Dictionary<string, HashSet<string>> aliases)
        {
            var update = (JObject)input.DeepClone();
            string prefix = (string)update["action_id"] + "_";
            var local = new Dictionary<string, string>();
            foreach (var q in ((JArray)update["preconditions"]).Concat((JArray)update["postconditions"]))
            {
                string old = (string)q["requirement_id"]; Need(old, "requirement_id");
                if (local.ContainsKey(old)) throw new ArgumentException("Duplicate requirement ID within one Action: " + old);
                string id = old.StartsWith(prefix, StringComparison.Ordinal) ? old : prefix + old;
                local.Add(old, id); q["requirement_id"] = id;
                if (!aliases.TryGetValue(old, out var targets)) aliases[old] = targets = new HashSet<string>();
                targets.Add(id);
            }
            foreach (var error in (JArray)update["error_criteria"])
            {
                string id = (string)error["criterion_id"]; Need(id, "criterion_id");
                error["criterion_id"] = id.StartsWith(prefix, StringComparison.Ordinal) ? id : prefix + id;
                error["related_requirement_ids"] = new JArray(((JArray)error["related_requirement_ids"]).Values<string>()
                    .Select(reference => local.TryGetValue(reference, out var target) ? target : reference));
            }
            return update;
        }

        static JObject Text() => new JObject { ["type"] = "string" };
        static JObject Bool() => new JObject { ["type"] = "boolean" };
        static JObject Choice(params string[] values) => new JObject { ["type"] = "string", ["enum"] = new JArray(values) };
        static JObject List(JObject item) => new JObject { ["type"] = "array", ["items"] = item };
        static JObject Strings() => List(Text());
        static JObject Obj(params object[] pairs)
        {
            var props = new JObject(); for (int i = 0; i < pairs.Length; i += 2) props[(string)pairs[i]] = (JToken)pairs[i + 1];
            return new JObject { ["type"] = "object", ["properties"] = props, ["required"] = new JArray(props.Properties().Select(x => x.Name)), ["additionalProperties"] = false };
        }
        static JObject Requirement() => Obj("requirement_id", Text(), "condition", Text(), "vqa_question", Text(), "error_assistance", Assistance(), "source", Choice("explicit_instruction", "graph_dependency", "expert_prior", "inferred"),
            "source_reference", Text(), "requires_expert_review", Bool());
        static JObject Error(bool global)
        {
            var schema = Obj("criterion_id", Text(), "error_type", Choice(ErrorTypes), "violation_condition", Text(), "compliance_condition", Text(),
                "applicability_condition", Text(), "vqa_question", Text(), "error_assistance", Assistance(), "related_requirement_ids", Strings(), "source", Choice("explicit_instruction", "graph_dependency", "expert_prior", "inferred"),
                "source_reference", Text(), "requires_expert_review", Bool());
            if (global) { schema["properties"]["relevant_action_ids"] = Strings(); ((JArray)schema["required"]).Add("relevant_action_ids"); }
            return schema;
        }
        static JObject Assistance() => Obj("error", Text(), "correction", Text(),
            "recovery_type", Choice(ErrorAssistance.Modes), "source_reference", Text());
        public static string GraphSchema => Obj("procedure_title", Text(), "instruction", Text(), "steps", List(Obj(
            "step_id", Text(), "step_name", Text(), "step_description", Text(), "actions", List(Obj(
                "action_id", Text(), "instruction", Text(), "original_text", Text(), "applicability_condition", Text(),
                "actor", Strings(), "tools", Strings(), "materials", Strings(), "contact_media", Strings(), "targets", Strings(), "associated_constraints", Strings())))),
            "context_notes", Strings(), "review_notes", Strings()).ToString(Formatting.None);
        public static string LinearUpdateSchema(ProcedureAction action)
        {
            var sources = Choice("explicit_instruction", "expert_prior");
            var stateCheck = Requirement();
            stateCheck["properties"]["source"] = sources.DeepClone();
            var updates = List(Obj("action_id", Choice(action.action_id),
                "pre", Obj("applies_if", Choice(action.applicability_condition ?? ""), "readiness_checks", List(stateCheck)),
                "post", List((JObject)stateCheck.DeepClone()),
                "execution_rules", List(Obj("description", Text(), "source", sources, "source_reference", Text(),
                    "vqa_question", Text(), "error_assistance", Assistance())),
                "manual_confirmations", List(Obj("description", Text(), "source", sources, "source_reference", Text())),
                "review_notes", Strings()));
            updates["minItems"] = updates["maxItems"] = 1;
            return Obj("action_updates", updates, "review_notes", Strings()).ToString(Formatting.None);
        }

        public static string EnrichmentSchema => Obj("action_updates", List(Obj("action_id", Text(), "manual_completion_required", Bool(), "preconditions", List(Requirement()),
            "postconditions", List(Requirement()), "error_criteria", List(Error(false)),
            "process_reviews", List(Obj("mode", Choice(ProcessReview.ViolationOnly, ProcessReview.Manual), "description", Text(), "vqa_question", Text(), "error_assistance", Assistance(),
                "source", Choice("explicit_instruction", "expert_prior"), "source_reference", Text())), "review_notes", Strings())),
            "procedure_error_criteria", List(Error(true)), "review_notes", Strings()).ToString(Formatting.None);

        public static string QuestionSchema(string[] ids)
        {
            var rows = List(Obj("id", Choice(ids), "vqa_question", Text()));
            rows["minItems"] = rows["maxItems"] = ids.Length;
            return Obj("questions", rows).ToString(Formatting.None);
        }

        public static string EnrichmentSchemaFor(string[] requestedIds, bool includeGlobal)
        {
            var schema = Object(EnrichmentSchema);
            var updates = schema["properties"]["action_updates"];
            updates["minItems"] = requestedIds.Length; updates["maxItems"] = requestedIds.Length;
            if (requestedIds.Length > 0) updates["items"]["properties"]["action_id"] = Choice(requestedIds);
            if (!includeGlobal) schema["properties"]["procedure_error_criteria"]["maxItems"] = 0;
            else schema["properties"]["procedure_error_criteria"]["items"]["properties"]["relevant_action_ids"]["minItems"] = 2;
            return schema.ToString(Formatting.None);
        }

        public static string ReplySchema(ActionVerificationTicket ticket)
        {
            var requirements = ticket.Checks.Where(c => !c.IsViolationOnly).Select(c => c.requirement_id).ToArray();
            var events = ticket.Checks.Where(c => c.IsViolationOnly).Select(c => c.requirement_id).ToArray();
            var separate = ticket.SeparateProcessEvidence;
            var processIds = ticket.Checks.Where(c => c.IsProcess).Select(c => c.requirement_id).ToArray();
            var statuses = separate && ticket.Checks.All(c => c.IsProcess)
                ? Choice("satisfied", "not_satisfied", "not_applicable")
                : Choice("satisfied", "not_satisfied", "unknown", "not_applicable");
            var results = List(Obj("requirement_id", requirements.Length == 0 ? Text() : Choice(requirements),
                "frame_ids", FrameIdsSchema(ticket), "reason", Text(), "status", statuses));
            var schema = Obj("request_id", Choice(ticket.RequestId), "step_id", Choice(ticket.StepId),
                "action_id", Choice(ticket.ActionId), "phase", Choice(ticket.Phase), "action_applicability", Choice("applies", "not_applicable", "unknown"),
                "results", results);
            if (ActionSupplyChecks.Supplies(ticket).Length > 0)
            {
                schema["properties"]["supply_boxes"] = SupplyBoxesSchema(ticket);
                ((JArray)schema["required"]).Add("supply_boxes");
            }
            if (events.Length > 0)
            {
                if (requirements.Length == 0) results["maxItems"] = 0;
                var observations = List(Obj("requirement_id", Choice(events), "frame_ids", FrameIdsSchema(ticket), "reason", Text(),
                    "status", separate ? Choice(ActionRequirementSession.Observed, ActionRequirementSession.NotObserved) :
                        Choice(ActionRequirementSession.Observed, ActionRequirementSession.NotObserved, ActionRequirementSession.Unknown)));
                observations["maxItems"] = events.Length;
                if (!separate) observations["minItems"] = events.Length;
                schema["properties"]["violation_observations"] = observations;
                ((JArray)schema["required"]).Add("violation_observations");
            }
            if (separate && processIds.Length > 0)
            {
                var gaps = List(Obj("requirement_id", Choice(processIds), "reason", Text()));
                gaps["maxItems"] = processIds.Length;
                schema["properties"]["unassessed_process_checks"] = gaps;
                ((JArray)schema["required"]).Add("unassessed_process_checks");
            }
            return schema.ToString(Formatting.None);
        }

        static JObject FrameIdsSchema(ActionVerificationTicket ticket)
        {
            var ids = ticket.RecentFrameIds.Concat(ticket.CurrentFrameId == null ? Array.Empty<string>() : new[] { ticket.CurrentFrameId }).Distinct().ToArray();
            var schema = List(ids.Length == 0 ? Text() : Choice(ids));
            if (ids.Length > 0) schema["maxItems"] = ids.Length;
            return schema;
        }

        static JObject SupplyBoxesSchema(ActionVerificationTicket ticket)
        {
            var ids = ActionSupplyChecks.Supplies(ticket).Select(q => q.requirement_id).ToArray();
            var boxes = List(Obj("requirement_id", ids.Length == 0 ? Text() : Choice(ids), "box_2d",
                new JObject { ["type"] = "array", ["minItems"] = 4, ["maxItems"] = 4,
                    ["items"] = new JObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 1000 } }));
            boxes["maxItems"] = ids.Length;
            return boxes;
        }
    }
}
