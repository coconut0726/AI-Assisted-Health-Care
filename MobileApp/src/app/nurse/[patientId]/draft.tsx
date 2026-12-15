import { Redirect, router } from 'expo-router';
import { useCallback, useEffect, useState } from 'react';
import { ActivityIndicator, StyleSheet, View } from 'react-native';
import { ConflictError, drafts, SignedOutError } from '@/api/client';
import { SafetyRules, StepList, SuppliesCard } from '@/features/CarePlan';
import { draftTime } from '@/features/Draft';
import { PlanStatus } from '@/features/status';
import { allActions } from '@/model/plan';
import type { Draft } from '@/model/types';
import { usePlan } from '@/store/PlanStore';
import { useSession } from '@/store/Session';
import { Banner, Body, Button, Card, Label, Nav, Screen, T } from '@/ui/components';
import { confirm, notify } from '@/ui/dialogs';
import { color } from '@/ui/theme';

export default function RecordedCarePlan() {
  const { patientId, patient, current, demo, reload } = usePlan();
  const { session, ended } = useSession();
  const token = session?.token ?? '';
  const [draft, setDraft] = useState<Draft | null | undefined>(undefined);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const load = useCallback(
    () =>
      drafts.get(token, patientId).then(
        (r) => setDraft(r.draft),
        (e: unknown) => {
          if (e instanceof SignedOutError) ended();
          setError(e instanceof Error ? e.message : String(e));
        },
      ),
    [token, patientId, ended],
  );

  useEffect(() => {
    if (!demo) void load();
  }, [demo, load]);

  if (demo) return <Redirect href={{ pathname: '/nurse/[patientId]', params: { patientId } }} />;
  if (!patient || !current) return <Screen><PlanStatus /></Screen>;

  const warnings = draft && !draft.plan.linear_execution ? [...new Set(allActions(draft.plan).flatMap((a) => a.associated_constraints))] : [];

  const back = (saved?: boolean) => router.dismissTo({ pathname: '/nurse/[patientId]', params: saved ? { patientId, saved: '1' } : { patientId } });

  const act = async (work: () => Promise<unknown>, done: () => void) => {
    setBusy(true);
    try {
      await work();
      done();
    } catch (e) {
      if (e instanceof SignedOutError) ended();
      notify('Not done', e instanceof Error ? e.message : String(e));
      if (e instanceof ConflictError) {
        await reload();
        await load();
      }
    } finally {
      setBusy(false);
    }
  };

  const publish = (d: Draft) =>
    confirm('Publish care plan?', `It replaces ${patient.name}’s current plan. The headset loads it at the next session.`, 'Publish', () =>
      void act(
        async () => {
          await drafts.accept(token, patientId, d.id, current.version);
          await reload();
        },
        () => back(true),
      ),
    );

  const discard = (d: Draft) =>
    confirm('Discard this care plan?', 'This deletes the generated plan and its transcript.', 'Discard', () =>
      void act(
        () => drafts.discard(token, patientId, d.id),
        () => back(),
      ),
    );

  return (
    <Screen>
      <Nav title="Care plan from recording" sub={draft ? `${patient.name} · recorded ${draftTime(draft)}` : patient.name} back />
      <Body>
        {error && <Banner tone="red">{error}</Banner>}
        {draft === undefined && !error && <ActivityIndicator color={color.primary} />}
        {draft === null && <Banner>No generated care plan is available.</Banner>}
        {draft && (
          <>
            <View style={styles.quote}>
              <Label>Transcript</Label>
              <T size={14}>“{draft.transcript}”</T>
            </View>
            <T w="semibold" size={17}>
              {draft.procedure_title}
            </T>
            <SuppliesCard plan={draft.plan} />
            <StepList key={draft.id} plan={draft.plan} initiallyOpen={draft.plan.steps.map((s) => s.step_id)} />
            {warnings.length > 0 && (
              <Card style={{ gap: 6 }}>
                <T w="semibold">Warnings you said</T>
                {warnings.map((w) => (
                  <T key={w} size={14}>
                    • {w}
                  </T>
                ))}
                <T size={12} c={color.muted}>
                  Kept with the steps. The camera can’t check these, so add a “Watch out” where it should.
                </T>
              </Card>
            )}
            {!draft.plan.linear_execution && <SafetyRules plan={draft.plan} caption="Checked the whole time, in every home session" />}
            <Button label={busy ? 'Saving…' : 'Publish care plan'} onPress={() => publish(draft)} disabled={busy} />
            <Button kind="outline" label="Discard" onPress={() => discard(draft)} disabled={busy} />
          </>
        )}
      </Body>
    </Screen>
  );
}

const styles = StyleSheet.create({
  quote: { backgroundColor: color.seg, borderRadius: 16, paddingHorizontal: 12, paddingVertical: 10, gap: 4 },
});
