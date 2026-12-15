import { router, useLocalSearchParams } from 'expo-router';
import { useMemo, useState } from 'react';
import { KeyboardAvoidingView, Platform, StyleSheet, View } from 'react-native';
import { CONDITION_COLOR } from '@/features/CarePlan';
import { PlanStatus } from '@/features/status';
import {
  editAttemptView,
  findAction,
  newCriterion,
  newId,
  newRequirement,
  planProblems,
  reviewedCriterion,
  reviewedRequirement,
} from '@/model/plan';
import type { ActionErrorCriterion, ActionProcedure, ActionRequirement, AttemptCondition, ProcedureAction, ProcessReview } from '@/model/types';
import { resetQuestionReview } from '@/model/visualQuestions';
import { usePlan } from '@/store/PlanStore';
import { ActionBar, Banner, Body, Button, goBack, Label, LinkText, Nav, Screen, T } from '@/ui/components';
import { confirm, notify } from '@/ui/dialogs';
import { Input, Note, Switch } from '@/ui/fields';
import { color } from '@/ui/theme';

// N4 Edit Action (switch off) and N4b (switch on: "Caregiver confirms", no Done-when checks).

type Item<O> = { key: string; orig?: O; text: string };

let keySeq = 0;
const key = () => `k${++keySeq}`;

export default function EditAction() {
  const { patientId, actionId } = useLocalSearchParams<{ patientId: string; actionId: string }>();
  const { current } = usePlan();
  const found = current ? findAction(current.plan, actionId) : null;
  if (!current) return <Screen><PlanStatus /></Screen>;
  if (!found)
    return (
      <Screen>
        <Nav title="Edit Action" back />
        <Body>
          <Banner tone="red">This action is no longer in the care plan.</Banner>
        </Body>
      </Screen>
    );
  return <Editor key={`${current.version}-${actionId}`} patientId={patientId} plan={current.plan} stepIndex={found.stepIndex} action={found.action} />;
}

function Editor({ patientId, plan, stepIndex, action }: { patientId: string; plan: ActionProcedure; stepIndex: number; action: ProcedureAction }) {
  const { save } = usePlan();
  const step = plan.steps[stepIndex];
  const [instruction, setInstruction] = useState(action.instruction);
  const [pre, setPre] = useState<Item<ActionRequirement>[]>(() => action.preconditions.map((q) => ({ key: key(), orig: q, text: q.condition })));
  const [post, setPost] = useState<Item<ActionRequirement>[]>(() => action.postconditions.map((q) => ({ key: key(), orig: q, text: q.condition })));
  const [err, setErr] = useState<Item<ActionErrorCriterion>[]>(() => action.error_criteria.map((e) => ({ key: key(), orig: e, text: e.compliance_condition })));
  const [reviews, setReviews] = useState(() => (action.process_reviews ?? []).map((item) => ({ key: key(), item })));
  const [attempts, setAttempts] = useState<AttemptCondition[]>(action.attempt_conditions ?? []);
  const [manual, setManual] = useState(action.manual_completion_required);
  const [onlyIf, setOnlyIf] = useState<string | null>(action.applicability_condition.trim() ? action.applicability_condition : null);
  const [saving, setSaving] = useState(false);

  const quote = useMemo(() => action.original_text.trim(), [action.original_text]);

  const changeReview = (id: string, patch: Partial<Pick<ProcessReview, 'description' | 'mode' | 'reviewed'>>) => {
    setReviews((rows) => rows.map((row) => {
      if (row.key !== id) return row;
      const item = { ...row.item, reviewed: false, ...patch };
      if (item.mode === 'manual_confirmation') {
        delete item.error_assistance;
        delete item.vqa_question;
        delete item.vqa_reviewed;
      }
      return { ...row, item: patch.description === undefined ? item : resetQuestionReview(item) };
    }));
  };

  const renderReview = ({ key: id, item }: (typeof reviews)[number]) => {
    const visible = item.mode === 'violation_only';
    return (
      <View key={id} style={styles.review}>
        <T size={13} c={color.muted}>
          {item.source === 'author_edit' ? 'Nurse-authored' :
            `${item.source === 'expert_prior' ? 'Nurse note' : 'Instruction'} · “${item.source_reference}”`}
        </T>
        <Input
          value={item.description}
          placeholder={visible ? 'Describe the visible mistake' : 'What must a person confirm?'}
          onChangeText={(description) => changeReview(id, { description })}
          onRemove={() => setReviews((rows) => rows.filter((row) => row.key !== id))}
        />
        <LinkText onPress={() => changeReview(id, { mode: visible ? 'manual_confirmation' : 'violation_only' })}>
          {visible ? 'Change to manual confirmation' : 'Change to Watch out'}
        </LinkText>
        {!visible && (
          <View style={styles.reviewStatus}>
            <T size={13} style={{ flex: 1 }}>I reviewed this confirmation note</T>
            <Switch value={!!item.reviewed} onChange={(reviewed) => changeReview(id, { reviewed })} label="Reviewed confirmation note" />
          </View>
        )}
      </View>
    );
  };

  const setManualChecked = (on: boolean) => {
    if (!on) {
      setManual(false);
      return;
    }
    if (post.some((p) => p.text.trim())) {
      confirm(
        'Remove the Done-when checks?',
        'With “Caregiver confirms” on, the caregiver confirms this action in the headset instead of a photo check.',
        'Remove',
        () => {
          setPost([]);
          setManual(true);
        },
      );
    } else {
      setPost([]);
      setManual(true);
    }
  };

  const removePost = (k: string) => {
    const next = post.filter((p) => p.key !== k);
    setPost(next);
    if (next.length === 0) setManual(true); // an action without Done-when checks must be confirmed by the caregiver
  };

  const build = (): ActionProcedure => {
    const draft: ActionProcedure = JSON.parse(JSON.stringify(plan));
    const taken = new Set<string>();
    const id = (prefix: string) => {
      const v = newId(draft, prefix, taken);
      taken.add(v);
      return v;
    };
    const reqs = (items: Item<ActionRequirement>[], prefix: string) =>
      items
        .map((i) => ({ ...i, text: i.text.trim() }))
        .filter((i) => i.text)
        .map((i) => (i.orig ? reviewedRequirement(i.orig, i.text) : newRequirement(id(prefix), i.text)));
    const next: ProcedureAction = {
      ...action,
      instruction: instruction.trim(),
      applicability_condition: (onlyIf ?? '').trim(),
      manual_completion_required: manual,
      preconditions: reqs(pre, `${action.action_id}_PRE`),
      postconditions: manual ? [] : reqs(post, `${action.action_id}_P`),
      error_criteria: err
        .map((i) => ({ ...i, text: i.text.trim() }))
        .filter((i) => i.text)
        .map((i) => (i.orig ? reviewedCriterion(i.orig, i.text) : newCriterion(id(`${action.action_id}_E`), i.text))),
    };
    if (action.process_reviews || reviews.length) {
      next.process_reviews = reviews.map(({ item }) => {
        const description = item.description.trim();
        return { ...item, description, source_reference: item.source === 'author_edit' ? description : item.source_reference };
      });
    }
    if (attempts.length) {
      next.attempt_conditions = attempts.map((item) => ({ ...item, earlier: item.earlier.trim(), later: item.later.trim() }));
    } else {
      delete next.attempt_conditions;
    }
    if (next.instruction !== action.instruction || next.applicability_condition !== action.applicability_condition) {
      next.preconditions = next.preconditions.map(resetQuestionReview);
      next.postconditions = next.postconditions.map(resetQuestionReview);
      next.error_criteria = next.error_criteria.map(resetQuestionReview);
      if (next.attempt_conditions) next.attempt_conditions = next.attempt_conditions.map(resetQuestionReview);
      if (next.process_reviews) next.process_reviews = next.process_reviews.map(resetQuestionReview);
    }
    const s = draft.steps[stepIndex];
    s.actions = s.actions.map((a) => (a.action_id === action.action_id ? next : a));
    return draft;
  };

  const onSave = async () => {
    const draft = build();
    const problems = planProblems(draft);
    if (problems.length) {
      notify('Can’t save yet', problems.join('\n\n'));
      return;
    }
    setSaving(true);
    try {
      await save(draft);
      router.dismissTo({ pathname: '/nurse/[patientId]', params: { patientId, saved: '1' } });
    } catch (e) {
      notify('Not saved', e instanceof Error ? e.message : String(e));
    } finally {
      setSaving(false);
    }
  };

  return (
    <Screen>
      <Nav title="Edit Action" sub={`Step ${stepIndex + 1} · ${step.step_name}`} back />
      <KeyboardAvoidingView style={{ flex: 1 }} behavior={Platform.OS === 'ios' ? 'padding' : undefined}>
        <Body>
          {quote !== '' && (
            <View style={styles.source}>
              <Label>What you said in the recording</Label>
              <T size={14}>“{quote}”</T>
            </View>
          )}

          <View style={styles.field}>
            <Label>What to do</Label>
            <Input value={instruction} onChangeText={(text) => {
              setInstruction(text);
              setAttempts((items) => items.map((item) => ({ ...item, reviewed: false })));
              setReviews((rows) => rows.map((row) => ({ ...row, item: { ...row.item, reviewed: false } })));
            }} placeholder="What the caregiver does" />
          </View>

          <ItemList
            label="Before starting"
            c={CONDITION_COLOR.before}
            items={pre}
            setItems={setPre}
            addLabel="+ Add a check before"
            placeholder="Something that must be true first"
          />

          {!!action.attempt_conditions?.length && <AttemptTiming items={attempts} setItems={setAttempts} source={action.original_text} />}

          {manual ? (
            <View style={styles.field}>
              <Label c={CONDITION_COLOR.done}>Done when</Label>
              <Note tone="info">No photo check — the caregiver confirms it in the headset. Turn off “Caregiver confirms” below to add one.</Note>
            </View>
          ) : (
            <ItemList
              label="Done when"
              c={CONDITION_COLOR.done}
              items={post}
              setItems={setPost}
              onRemove={removePost}
              addLabel="+ Add a done-when check"
              placeholder="What a photo shows when it’s done"
            />
          )}

          {(!plan.linear_execution || err.length > 0) && (
            <ItemList
              label={plan.linear_execution ? 'Other Watch out checks' : 'Watch out'}
              c={CONDITION_COLOR.watch}
              items={err}
              setItems={setErr}
              addLabel="+ Add a watch-out"
              placeholder="What must not go wrong"
            />
          )}

          <View style={styles.field}>
            <Label c={CONDITION_COLOR.watch}>{plan.linear_execution ? 'Watch out' : 'Visible violations'}</Label>
            {reviews.filter(({ item }) => item.mode === 'violation_only').map(renderReview)}
            <LinkText onPress={() => setReviews((rows) => [...rows, { key: key(), item: {
              mode: 'violation_only', description: '', source: 'author_edit', source_reference: '', reviewed: false,
            } }])}>
              + Add custom Watch out
            </LinkText>
          </View>

          <View style={styles.field}>
            <Label c={CONDITION_COLOR.done}>Manual confirmations</Label>
            {reviews.filter(({ item }) => item.mode === 'manual_confirmation').map(renderReview)}
            <LinkText onPress={() => setReviews((rows) => [...rows, { key: key(), item: {
              mode: 'manual_confirmation', description: '', source: 'explicit_instruction', source_reference: action.original_text, reviewed: false,
            } }])}>
              + Add manual confirmation
            </LinkText>
          </View>

          <View style={styles.toggle}>
            <View style={{ flex: 1, gap: 2 }}>
              <T w="medium" size={14}>
                Caregiver confirms this action
              </T>
              <T size={12} c={color.muted}>
                {manual
                  ? 'On: the caregiver confirms this action in the headset instead of a photo check.'
                  : 'Turn on when a photo can’t show it (e.g. washing hands). This removes the Done-when checks.'}
              </T>
            </View>
            <Switch value={manual} onChange={setManualChecked} label="Caregiver confirms this action" />
          </View>

          {onlyIf === null ? (
            <LinkText onPress={() => setOnlyIf('')}>+ Only do this if…</LinkText>
          ) : (
            <View style={styles.field}>
              <Label c={color.lav}>Only do this if…</Label>
              <Input value={onlyIf} onChangeText={setOnlyIf} placeholder="e.g. it sticks" autoFocus={!action.applicability_condition} onRemove={() => setOnlyIf(null)} />
            </View>
          )}
        </Body>
        <ActionBar>
          <Button kind="outline" label="Cancel" onPress={() => goBack({ pathname: '/nurse/[patientId]', params: { patientId } })} />
          <Button label={saving ? 'Publishing…' : 'Publish changes'} onPress={onSave} disabled={saving} />
        </ActionBar>
      </KeyboardAvoidingView>
    </Screen>
  );
}

function AttemptTiming({ items, setItems, source }: {
  items: AttemptCondition[];
  setItems: (items: AttemptCondition[]) => void;
  source: string;
}) {
  return (
    <View style={styles.field}>
      <Label>Attempt timing (optional)</Label>
      {items.length > 0 && (
        <Note tone="info">Review a cue to enable it on the headset. A separate result check is still required after the attempt stops.</Note>
      )}
      {(['initiation', 'end'] as const).map((kind) => {
        const cue = items.find((item) => item.kind === kind);
        const title = kind === 'initiation' ? 'Initiation' : 'End';
        if (!cue) return (
          <LinkText key={kind} onPress={() => setItems([...items, {
            kind, earlier: '', later: '', source: 'explicit_instruction', source_reference: source, reviewed: false,
          }])}>
            {kind === 'initiation' ? '+ Add initiation condition' : '+ Add end condition'}
          </LinkText>
        );
        const update = (value: AttemptCondition) => setItems(items.map((item) => item.kind === kind ? value : item));
        return (
          <View key={kind} style={styles.review}>
            <View style={styles.reviewStatus}>
              <Label>{title}</Label>
              <LinkText onPress={() => setItems(items.filter((item) => item.kind !== kind))}>Remove</LinkText>
            </View>
            <T size={14}>{kind === 'initiation' ? 'What shows the person has begun this action?' : 'What shows the person has stopped this attempt?'}</T>
            <T size={13} c={color.muted}>
              {cue.source === 'expert_prior' ? 'Nurse note' : 'Instruction'} · “{cue.source_reference}”
            </T>
            <Label>Earlier view</Label>
            <Input value={cue.earlier} onChangeText={(text) => update(editAttemptView(cue, 'earlier', text))}
              accessibilityLabel={title + ' earlier view'} placeholder="What is visible first?" />
            <Label>Later view</Label>
            <Input value={cue.later} onChangeText={(text) => update(editAttemptView(cue, 'later', text))}
              accessibilityLabel={title + ' later view'} placeholder="What changes in the interaction?" />
            <View style={styles.reviewStatus}>
              <T size={13} style={{ flex: 1 }}>I reviewed this change between views</T>
              <Switch value={!!cue.reviewed} onChange={(reviewed) => update({ ...cue, reviewed })} label={'Reviewed ' + kind + ' condition'} />
            </View>
          </View>
        );
      })}
    </View>
  );
}

function ItemList<O extends { requires_expert_review: boolean }>({
  label,
  c,
  items,
  setItems,
  onRemove,
  addLabel,
  placeholder,
}: {
  label: string;
  c: string;
  items: Item<O>[];
  setItems: (next: Item<O>[]) => void;
  onRemove?: (key: string) => void;
  addLabel: string;
  placeholder: string;
}) {
  const [justAdded, setJustAdded] = useState<string | null>(null);
  return (
    <View style={styles.field}>
      <Label c={c}>{label}</Label>
      {items.map((item) => (
        <View key={item.key} style={{ gap: 6 }}>
          <Input
            value={item.text}
            placeholder={placeholder}
            autoFocus={item.key === justAdded}
            onChangeText={(text) => setItems(items.map((i) => (i.key === item.key ? { ...i, text } : i)))}
            onRemove={() => (onRemove ? onRemove(item.key) : setItems(items.filter((i) => i.key !== item.key)))}
          />
          {item.orig?.requires_expert_review && <Note>AI isn’t sure about this one — please check the wording.</Note>}
        </View>
      ))}
      <LinkText
        onPress={() => {
          const k = key();
          setJustAdded(k);
          setItems([...items, { key: k, text: '' }]);
        }}
      >
        {addLabel}
      </LinkText>
    </View>
  );
}

const styles = StyleSheet.create({
  source: { backgroundColor: color.seg, borderRadius: 16, paddingHorizontal: 12, paddingVertical: 10, gap: 4 },
  field: { gap: 6 },
  review: { backgroundColor: color.surface, borderRadius: 16, padding: 12, gap: 10 },
  reviewStatus: { flexDirection: 'row', alignItems: 'center', gap: 12 },
  toggle: { flexDirection: 'row', alignItems: 'center', gap: 12, backgroundColor: color.surface, borderRadius: 16, paddingHorizontal: 14, paddingVertical: 10 },
});
