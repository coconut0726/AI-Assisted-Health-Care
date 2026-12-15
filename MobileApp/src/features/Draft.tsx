import { router, useFocusEffect } from 'expo-router';
import { useCallback, useState } from 'react';
import { StyleSheet } from 'react-native';
import { drafts, SignedOutError } from '@/api/client';
import { StepList } from '@/features/CarePlan';
import type { Draft } from '@/model/types';
import { usePlan } from '@/store/PlanStore';
import { useSession } from '@/store/Session';
import { Card, Label, LinkText, T } from '@/ui/components';
import { color } from '@/ui/theme';

export function draftTime(draft: Draft): string {
  const d = new Date(draft.created_at);
  const time = d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
  return d.toDateString() === new Date().toDateString() ? `today at ${time}` : `on ${d.toLocaleDateString()} at ${time}`;
}

const count = (n: number, word: string) => `${n} ${word}${n === 1 ? '' : 's'}`;

/** Shows the newest generated plan on the Instruction tab even if it is already open. */
export function NewRecording() {
  const { patientId } = usePlan();
  const { session, ended } = useSession();
  const token = session?.token ?? '';
  const [draft, setDraft] = useState<Draft | null>(null);

  useFocusEffect(
    useCallback(() => {
      if (!token) return;
      let alive = true;
      let timer: ReturnType<typeof setTimeout> | undefined;
      const refresh = async () => {
        try {
          const { draft: next } = await drafts.get(token, patientId);
          if (!alive) return;
          setDraft((current) => current?.id === next?.id ? current : next);
        } catch (e) {
          if (e instanceof SignedOutError) {
            if (alive) ended();
            return;
          }
        }
        if (alive) timer = setTimeout(refresh, 5000);
      };
      void refresh();
      return () => {
        alive = false;
        clearTimeout(timer);
      };
    }, [token, patientId, ended]),
  );

  if (!draft) return null;
  return (
    <>
      <Card style={styles.card}>
        <T w="semibold">Care plan from recording</T>
        <T size={14}>{draft.procedure_title}</T>
        <T size={13} c={color.lav}>
          {`${count(draft.steps, 'step')} · ${count(draft.actions, 'action')} · Recorded ${draftTime(draft)}`}
        </T>
        <LinkText onPress={() => router.push({ pathname: '/nurse/[patientId]/draft', params: { patientId } })}>
          View transcript or publish plan
        </LinkText>
      </Card>
      <StepList key={draft.id} plan={draft.plan} initiallyOpen={draft.plan.steps.map((step) => step.step_id)} />
      <Label>Published care plan</Label>
    </>
  );
}

const styles = StyleSheet.create({
  card: { gap: 10, backgroundColor: color.lavBg, shadowOpacity: 0, elevation: 0 },
});
