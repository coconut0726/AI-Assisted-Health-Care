using System;
using System.Collections.Generic;
using System.Linq;

namespace HomeCare.Procedures.Actions
{
    /// <summary>Build a whole-plan inventory. Older combined sessions can still request per-action checks.</summary>
    public static class ActionSupplyChecks
    {
        public static string[] Inventory(ActionProcedure plan) =>
            plan.steps.SelectMany(step => step.actions).SelectMany(a => a.tools.Concat(a.materials))
                .Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        public static IEnumerable<string[]> InventoryBatches(string[] names, int limit)
        {
            if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit));
            for (int first = 0; first < names.Length; first += limit)
                yield return names.Skip(first).Take(limit).ToArray();
        }

        public static ActiveActionCheck[] Create(ProcedureAction action, ISet<string> reservedIds)
        {
            var names = action.tools.Concat(action.materials).Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            int index = 0;
            return names.Select(name =>
            {
                string id;
                do { id = action.action_id + "__supply_" + ++index; } while (!reservedIds.Add(id));
                return new ActiveActionCheck { requirement_id = id, category = "precondition", object_query = name,
                    condition = "The required item is visible and identifiable: " + name + " (presence only).",
                    applicability_condition = "", observation_scope = "current_frame" };
            }).ToArray();
        }

        public static ActiveActionCheck[] Supplies(ActionVerificationTicket ticket) =>
            ticket.Checks.Where(q => !string.IsNullOrWhiteSpace(q.object_query)).ToArray();

        /// <summary>Only a complete, unambiguous set of visible supplies may produce spatial markers.</summary>
        public static void ValidateBoxes(ActionVerificationTicket ticket, ActionVerificationReply reply)
        {
            var supplies = Supplies(ticket);
            var boxes = reply.supply_boxes ?? throw new ArgumentException("Missing supply_boxes array.");
            bool allVisible = supplies.Length > 0 && reply.action_applicability == "applies" && supplies.All(q =>
                reply.results.Count(r => r?.requirement_id == q.requirement_id && r.status == ActionRequirementSession.Yes &&
                    !string.IsNullOrWhiteSpace(r.reason)) == 1);
            if (!allVisible)
            {
                if (boxes.Length != 0) throw new ArgumentException("Supply boxes require all requested supplies to be visibly confirmed.");
                return;
            }
            if (boxes.Length != supplies.Length) throw new ArgumentException("Return one box for every required supply when all are visible.");
            var expected = new HashSet<string>(supplies.Select(q => q.requirement_id));
            foreach (var box in boxes)
            {
                if (box == null || box.requirement_id == null || !expected.Remove(box.requirement_id))
                    throw new ArgumentException("Unknown or duplicate supply box ID.");
                var b = box.box_2d;
                if (b == null || b.Length != 4 || b.Any(v => v < 0 || v > 1000) || b[0] >= b[2] || b[1] >= b[3])
                    throw new ArgumentException("Supply box must be [y_min,x_min,y_max,x_max], ordered within 0–1000.");
            }
        }
    }
}
