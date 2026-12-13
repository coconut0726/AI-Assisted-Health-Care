import type { ActionProcedure, VisualQuestion } from './types';

export function isSingleQuestion(value: string): boolean {
  return /^[^?？\r\n]+[?？]$/u.test(value.trim()) && /[\p{L}\p{Nd}]/u.test(value);
}

export function resetQuestionReview<T extends VisualQuestion>(row: T): T {
  const reset = row.vqa_reviewed ? { ...row, vqa_reviewed: false } : row;
  return row.error_assistance?.reviewed
    ? { ...reset, error_assistance: { ...row.error_assistance, reviewed: false } }
    : reset;
}

export interface QuestionRow {
  owner: string;
  kind: string;
  claim: string;
  meaning: string;
  target: VisualQuestion & { source_reference: string };
}

// Each question belongs to its own check. IDs need not be invented for timing or process entries.
export function questionRows(plan: ActionProcedure): QuestionRow[] {
  const rows: QuestionRow[] = [];
  const state = 'Yes means this state is visible in the current image.';
  const compliance = 'Yes means the rule is followed during the action.';
  for (const step of plan.steps) {
    for (const a of step.actions) {
      const owner = a.action_id + ' · ' + a.instruction;
      for (const q of a.preconditions) rows.push({ owner, kind: 'Before', claim: q.condition, meaning: state, target: q });
      for (const q of a.postconditions) rows.push({ owner, kind: 'Done when', claim: q.condition, meaning: state, target: q });
      for (const e of a.error_criteria) rows.push({ owner, kind: 'Watch out', claim: e.compliance_condition, meaning: compliance, target: e });
      for (const cue of a.attempt_conditions ?? []) {
        rows.push({ owner, kind: cue.kind === 'initiation' ? 'Start' : 'End', claim: cue.earlier + ' → ' + cue.later,
          meaning: 'Yes means this transition is visible in order.', target: cue });
      }
      for (const item of a.process_reviews ?? []) {
        if (item.mode === 'violation_only') rows.push({ owner, kind: 'Visible violation', claim: item.description,
          meaning: 'Yes means this wrong event was observed.', target: item });
      }
    }
  }
  for (const e of plan.procedure_error_criteria) {
    rows.push({ owner: 'Shared rule · ' + e.criterion_id, kind: 'Safety rule', claim: e.compliance_condition, meaning: compliance, target: e });
  }
  return rows;
}

export type GuidanceDraft = NonNullable<VisualQuestion['error_assistance']>;
export function validGuidance(d: GuidanceDraft): boolean {
  return !!(d.error.trim() && d.correction.trim() && d.source_reference.trim());
}
export function pendingReview(q: VisualQuestion): boolean {
  return !!((q.vqa_question?.trim() && !q.vqa_reviewed) || (q.error_assistance && !q.error_assistance.reviewed));
}

// Keep the question and guidance approvals independent on a copy of the same plan.
export function withQuestionEdits(plan: ActionProcedure, edits: Record<number, VisualQuestion>): ActionProcedure {
  const draft: ActionProcedure = JSON.parse(JSON.stringify(plan));
  const rows = questionRows(draft);
  for (const [index, edit] of Object.entries(edits)) {
    const { target } = rows[Number(index)];
    if ('error_assistance' in edit) {
      if (edit.error_assistance?.reviewed && !validGuidance(edit.error_assistance)) throw new Error('Check the error, correction and source.');
      if (edit.error_assistance) target.error_assistance = { ...edit.error_assistance };
      else delete target.error_assistance;
    }
    if (!('vqa_question' in edit)) continue;
    const text = edit.vqa_question?.trim();
    if (!text) {
      delete target.vqa_question;
      delete target.vqa_reviewed;
    } else {
      if (!isSingleQuestion(text)) throw new Error('Write one visual question ending in ? or ？.');
      target.vqa_question = text;
      target.vqa_reviewed = !!edit.vqa_reviewed;
    }
  }
  return draft;
}
