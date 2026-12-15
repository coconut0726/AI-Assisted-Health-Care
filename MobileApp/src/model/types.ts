// action_requirements_v1, as defined by the headset (Assets/_Project/Runtime/Procedures/ActionProcedure.cs),
// plus the optional mobile fields decided in docs/SCHEMA_mobile.md (supplies, notify_nurse).
// Field names stay snake_case so the JSON round-trips to the headset unchanged.

export const SCHEMA_VERSION = 'action_requirements_v1';

export type RequirementSource = 'explicit_instruction' | 'graph_dependency' | 'expert_prior' | 'inferred' | 'author_edit';

export type ErrorType = 'wrong_object' | 'spatial_error' | 'technique_error' | 'measurement_error' | 'timing_parameter_error';

/** Question wording has no effect on the current headset or the underlying check's review. */
export interface VisualQuestion {
  error_assistance?: {
    error: string;
    correction: string;
    recovery_type: 'correct_and_recheck' | 'retry_action' | 'human_confirmation';
    source_reference: string;
    reviewed?: boolean;
  };
  vqa_question?: string;
  vqa_reviewed?: boolean;
}

export interface ActionRequirement extends VisualQuestion {
  requirement_id: string;
  condition: string;
  source: RequirementSource;
  source_reference: string;
  requires_expert_review: boolean;
}

export interface ActionErrorCriterion extends VisualQuestion {
  criterion_id: string;
  /** Empty while the server's AI has not filled it in yet (nurse-added "Watch out" items). */
  error_type: ErrorType | '';
  violation_condition: string;
  compliance_condition: string;
  applicability_condition: string;
  related_requirement_ids: string[];
  /** Global rules (procedure_error_criteria) only. */
  relevant_action_ids?: string[];
  source: RequirementSource;
  source_reference: string;
  requires_expert_review: boolean;
}

export interface ConditionalActionDependency {
  action_id: string;
  condition: string;
}

/** Optional cue for the start or end of an attempt. Review status applies to the wording. */
export interface AttemptCondition extends VisualQuestion {
  kind: 'initiation' | 'end';
  earlier: string;
  later: string;
  source: 'explicit_instruction' | 'expert_prior';
  source_reference: string;
  reviewed: boolean;
}

/** Reviewed violation_only items can block an attempt. They never certify completion. */
export interface ProcessReview extends VisualQuestion {
  mode: 'violation_only' | 'manual_confirmation';
  description: string;
  source: 'explicit_instruction' | 'expert_prior' | 'author_edit';
  source_reference: string;
  reviewed: boolean;
}

export interface ProcedureAction {
  action_id: string;
  instruction: string;
  original_text: string;
  dependencies: string[];
  conditional_dependencies: ConditionalActionDependency[];
  applicability_condition: string;
  actor: string[];
  tools: string[];
  materials: string[];
  contact_media: string[];
  targets: string[];
  associated_constraints: string[];
  manual_completion_required: boolean;
  preconditions: ActionRequirement[];
  postconditions: ActionRequirement[];
  error_criteria: ActionErrorCriterion[];
  attempt_conditions?: AttemptCondition[];
  process_reviews?: ProcessReview[];
  /** Mobile: this action is the "Call the nurse if" card on Safety Rules. Set by the server. */
  notify_nurse?: boolean;
}

export interface ActionStep {
  step_id: string;
  step_name: string;
  step_description: string;
  dependencies: string[];
  actions: ProcedureAction[];
}

export interface SupplyItem {
  itemId: string;
  displayName: string;
  keywords: string[];
}

export interface ActionProcedure {
  schema_version: string;
  linear_execution?: boolean;
  procedure_title: string;
  task_goal: string;
  instruction: string;
  completion_note?: string;
  steps: ActionStep[];
  procedure_error_criteria: ActionErrorCriterion[];
  context_notes: string[];
  review_notes: string[];
  /** Mobile: items the headset looks for at the start of a session. */
  supplies?: SupplyItem[];
}

/** A patient as the server describes it. */
export interface PatientInfo {
  id: string;
  name: string;
  /** For example "Discharged Oct 6 · Week 1 at home". */
  note: string;
  nurse_name: string;
  procedure_title: string;
}

export interface NursePatient extends PatientInfo {
  needs_review: boolean;
  headset_paired: boolean;
  /** A recorded instruction waits for this nurse's decision. */
  has_draft: boolean;
}

export interface Nurse {
  id: string;
  name: string;
  unit: string;
}

export interface Device {
  id: string;
  name: string;
  /** Unix seconds. */
  paired_at: number;
  paired_by: string;
}

export interface Devices {
  headset: Device | null;
  phones: Device[];
}

/** A plan made from a nurse's recording. It is not in use until the nurse accepts it. */
export interface Draft {
  id: string;
  created_at: string;
  procedure_title: string;
  steps: number;
  actions: number;
  transcript: string;
  recorded_with: string;
  plan: ActionProcedure;
}

export interface InvitePreview {
  name: string;
  procedure_title: string;
  nurse_name: string;
}

/** One stored version of a patient's care plan, as the server returns it. */
export interface PlanVersion {
  patient_id: string;
  version: number;
  updated_at: string;
  updated_by: 'ai' | 'nurse';
  plan: ActionProcedure;
  /** Step ids that changed compared with the previous version. */
  changed_step_ids: string[];
}
