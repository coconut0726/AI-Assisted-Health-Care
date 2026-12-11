using System;
using System.Linq;

namespace HomeCare.Procedures.Actions
{
    /// <summary>Source-grounded presentation context. Spatial cues never confirm execution checks.</summary>
    public sealed class ActionObjectGuidance
    {
        public string ActionId { get; }
        public string Instruction { get; }
        public string Caution { get; }
        public string[] Items { get; }
        public string[] Targets { get; }
        public string[] Names => Items.Concat(Targets).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        public bool HasNamedObjects => Names.Length > 0;
        public string FallbackHint => Items.Length > 0 ? "Required item" : Targets.Length > 0 ? "Action target" : "Current action";
        readonly string _source;
        readonly bool _keepFullHint;

        public const string PromptRules = @"For this Action-level guidance request, use the exact entries of items_named_in_step for query when that list is nonempty; do not rewrite those names. If the list is empty, query must be a contiguous object phrase actually present in the action instruction. Do not invent implicit tools.
Prioritize the manipulated item and its actual target within the object limit. Use move_to_target or apply_to_target only for an explicit positive placement/application relation in the action. A region the instruction says to avoid is not a destination. For inspection, removal or closure use highlight. A target may be returned alone for an inspection.
For hint, quote a short contiguous phrase from the action instruction while preserving conditions and negations, or return an empty string. This locates objects for guidance only; never confirm an action or infer task completion.";

        public ActionObjectGuidance(ProcedureAction action)
        {
            ActionId = action.action_id; Instruction = action.instruction;
            _source = action.original_text ?? "";
            Items = Clean(action.tools.Concat(action.materials)); Targets = Clean(action.targets);
            Caution = string.Join("\n", Clean(action.associated_constraints));
            _keepFullHint = !string.IsNullOrWhiteSpace(action.applicability_condition) || !string.IsNullOrWhiteSpace(Caution);
        }

        static string[] Clean(System.Collections.Generic.IEnumerable<string> names) => names
            .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        public string Request => HasNamedObjects ? "Required items: " + string.Join(", ", Items) +
            ". Action targets: " + string.Join(", ", Targets) + "." : "Objects explicitly named in the current action instruction.";

        public bool AllowsObject(string name, string role)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || (role != "use" && role != "target")) return false;
            name = name.Trim();
            var names = role == "target" ? Targets : Items;
            // A missing role list is common in older authored plans: accept only exact source phrases.
            return names.Length > 0 ? names.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) :
                Instruction.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0 || _source.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public bool AllowsArrow(string visualType, string item, string target) =>
            (visualType == "move_to_target" || visualType == "apply_to_target") &&
            AllowsObject(item, "use") && AllowsObject(target, "target") &&
            !string.Equals(item.Trim(), target.Trim(), StringComparison.OrdinalIgnoreCase);

        public string ResolveHint(string hint)
        {
            hint = hint?.Trim();
            if (!_keepFullHint && !string.IsNullOrEmpty(hint) && hint.Length <= 48 &&
                hint.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Length <= 5 &&
                Instruction.IndexOf(hint, StringComparison.OrdinalIgnoreCase) >= 0) return hint;
            return FallbackHint;
        }
    }
}
