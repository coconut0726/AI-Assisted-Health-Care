import { router, useFocusEffect } from 'expo-router';
import { useCallback, useState } from 'react';
import { StyleSheet } from 'react-native';
import { drafts, SignedOutError } from '@/api/client';
import type { Draft } from '@/model/types';
import { usePlan } from '@/store/PlanStore';
import { useSession } from '@/store/Session';
import { Button, Card, T } from '@/ui/components';
import { color } from '@/ui/theme';

export function draftTime(draft: Draft): string {
  const d = new Date(draft.created_at);
  const time = d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
  return d.toDateString() === new Date().toDateString() ? `today at ${time}` : `on ${d.toLocaleDateString()} at ${time}`;
}

const count = (n: number, word: string) => `${n} ${word}${n === 1 ? '' : 's'}`;

/** N2c: a recorded instruction waits for a decision. Shows nothing when there is none. */
export function NewRecording() {
  const { patientId } = usePlan();
  const { session, ended } = useSession();
  const token = session?.token ?? '';
  const [draft, setDraft] = useState<Draft | null>(null);

  useFocusEffect(
    useCallback(() => {
      let alive = true;
      drafts.get(token, patientId).then(
        (r) => alive && setDraft(r.draft),
        (e: unknown) => {
          if (e instanceof SignedOutError) ended();
        },
      );
      return () => {
        alive = false;
      };
    }, [token, patientId, ended]),
  );

  if (!draft) return null;
  return (
    <Card style={styles.card}>
      <T w="semibold">New recorded instruction</T>
      <T size={13} c={color.lav}>
        {`${count(draft.steps, 'step')} · ${count(draft.actions, 'action')} · ${draftTime(draft)}. The plan below stays in use until you approve it.`}
      </T>
      <Button label="Review" onPress={() => router.push({ pathname: '/nurse/[patientId]/draft', params: { patientId } })} />
    </Card>
  );
}

const styles = StyleSheet.create({
  card: { gap: 10, backgroundColor: color.lavBg, shadowOpacity: 0, elevation: 0 },
});
