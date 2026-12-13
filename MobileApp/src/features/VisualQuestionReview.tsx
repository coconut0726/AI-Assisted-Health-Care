import { useMemo, useState } from 'react';
import { View } from 'react-native';
import type { ActionProcedure, VisualQuestion } from '@/model/types';
import { type GuidanceDraft, pendingReview, validGuidance, isSingleQuestion, questionRows, withQuestionEdits } from '@/model/visualQuestions';
import { usePlan } from '@/store/PlanStore';
import { ActionBar, Body, Button, Card, Label, LinkText, Nav, Screen, T } from '@/ui/components';
import { confirm, notify } from '@/ui/dialogs';
import { Input, Note, Switch } from '@/ui/fields';
import { color } from '@/ui/theme';

export function VisualQuestionReview({ plan, close }: { plan: ActionProcedure; close: () => void }) {
  const { save } = usePlan();
  const rows = useMemo(() => questionRows(plan), [plan]);
  const [index, setIndex] = useState(() => Math.max(0, rows.findIndex(({ target }) => pendingReview(target))));
  const [edits, setEdits] = useState<Record<number, VisualQuestion>>({});
  const [saving, setSaving] = useState(false);
  const row = rows[index];
  const item = edits[index] ?? row.target;
  const text = item.vqa_question ?? '';
  const valid = isSingleQuestion(text);
  const dirty = Object.keys(edits).length > 0;
  const pending = rows.flatMap(({ target }, i) => {
    const q = edits[i] ?? target;
    return pendingReview(q) ? [i] : [];
  });
  const update = (question: string, reviewed = false) =>
    setEdits((prev) => ({ ...prev, [index]: { ...item, vqa_question: question, vqa_reviewed: reviewed } }));
  const draft = item.error_assistance;
  const guidance = (next?: Partial<GuidanceDraft>, reviewed = false) => {
    const changed: GuidanceDraft | undefined = next && {
      error: '', correction: '', recovery_type: 'human_confirmation', source_reference: '',
      ...draft, ...next, reviewed,
    };
    setEdits((prev) => ({ ...prev, [index]: { ...item, error_assistance: changed } }));
  };
  const cancel = () => dirty ? confirm('Discard these edits?', 'Your saved plan will stay unchanged.', 'Discard', close) : close();
  const submit = async () => {
    const invalid = rows.findIndex((_, i) => {
      const q = edits[i]?.vqa_question?.trim();
      return !!q && !isSingleQuestion(q);
    });
    if (invalid >= 0) { setIndex(invalid); return; }
    setSaving(true);
    try {
      await save(withQuestionEdits(plan, edits));
      close();
    } catch (e) {
      notify('Changes not saved', e instanceof Error ? e.message : String(e));
    } finally {
      setSaving(false);
    }
  };
  return (
    <Screen>
      <Nav title="Questions & guidance" sub={`Check ${index + 1} of ${rows.length} · ${pending.length} pending review`} />
      <Body>
        <Note tone="info">Atomic VQA uses reviewed questions for enabled checks. Other checks keep their original wording. Review guidance separately. Drafts and approved corrections stay in the care plan and are not shown on the headset yet.</Note>
        <Card key={index} style={{ gap: 10 }}>
          <Label>{row.owner}</Label>
          <T w="semibold">{row.kind}</T>
          <T>{row.claim}</T>
          <T size={13} c={color.muted}>Source · {row.target.source_reference}</T>
          {'applicability_condition' in row.target && !!row.target.applicability_condition &&
            <T size={13}>Applies when · {String(row.target.applicability_condition)}</T>}
          <Label>One visual question</Label>
          <Input value={text} onChangeText={(next) => update(next)} editable={!saving}
            placeholder="Write a yes/no question" accessibilityLabel="Visual question"
            onRemove={text && !saving ? () => update('') : undefined} />
          <Note tone={row.kind === 'Visible violation' ? 'review' : 'info'}>{row.meaning}</Note>
          {!!text.trim() && !valid && <Note>Write a single question ending in ? or ？.</Note>}
          {valid && (
            <View style={{ flexDirection: 'row', gap: 12, alignItems: 'center' }}>
              <T size={14} style={{ flex: 1 }}>I checked the claim, qualifiers and meaning of Yes.</T>
              <Switch label="Reviewed this visual question" value={!!item.vqa_reviewed}
                onChange={(reviewed) => { if (!saving) update(text, reviewed); }} />
            </View>
          )}
          {row.kind !== 'Start' && row.kind !== 'End' && <>
            <Label>Error assistance</Label>
            {!draft ? <Button kind="outline" label="Add guidance" disabled={saving} onPress={() => guidance({})} /> : <>
              <Input value={draft.error} onChangeText={(error) => guidance({ error })} editable={!saving}
                placeholder="What went wrong" accessibilityLabel="Observed problem" />
              <Input value={draft.correction} onChangeText={(correction) => guidance({ correction })} editable={!saving}
                placeholder="Approved correction" accessibilityLabel="Correction" />
              <Input value={draft.source_reference} onChangeText={(source_reference) => guidance({ source_reference })} editable={!saving}
                placeholder="Quote the instruction or nurse note" accessibilityLabel="Correction source" />
              {(['correct_and_recheck', 'retry_action', 'human_confirmation'] as const).map((mode, i) =>
                <Button key={mode} kind="outline" label={(mode === draft.recovery_type ? '✓ ' : '') +
                  ['Correct and recheck', 'Retry action', 'Human confirmation'][i]} disabled={saving}
                  onPress={() => guidance({ recovery_type: mode })} />)}
              {validGuidance(draft) ? <View style={{ flexDirection: 'row', alignItems: 'center', gap: 12 }}>
                <T size={14} style={{ flex: 1 }}>I checked the correction and source.</T>
                <Switch label="Reviewed guidance" value={!!draft.reviewed}
                  onChange={(reviewed) => { if (!saving) guidance({}, reviewed); }} />
              </View> : <Note>Fill in all three fields before approving guidance. Leave unsupported corrections pending.</Note>}
              {!saving && <LinkText onPress={() => guidance()}>Remove guidance</LinkText>}
            </>}
          </>}
        </Card>
        <View style={{ flexDirection: 'row', gap: 12 }}>
          <Button kind="outline" label="Previous" disabled={index === 0} onPress={() => setIndex(index - 1)} />
          <Button kind="outline" label="Next" disabled={index === rows.length - 1} onPress={() => setIndex(index + 1)} />
        </View>
        {pending.some((i) => i !== index) &&
          <LinkText onPress={() => setIndex(pending.find((i) => i > index) ?? pending[0])}>Next pending review</LinkText>}
      </Body>
      <ActionBar>
        <Button kind="outline" label="Cancel" onPress={cancel} disabled={saving} />
        <Button label={saving ? 'Saving…' : 'Save & sync'} onPress={submit} disabled={!dirty || saving} />
      </ActionBar>
    </Screen>
  );
}
