import { Redirect, router, useFocusEffect, useLocalSearchParams } from 'expo-router';
import { useCallback, useState } from 'react';
import { ActivityIndicator, StyleSheet, View } from 'react-native';
import { auth, SignedOutError } from '@/api/client';
import { DEMO_PATIENT_ID, demoPatient, NURSE, OTHER_PATIENTS } from '@/data/demo';
import { actionNeedsReview, allActions, initials } from '@/model/plan';
import type { NursePatient } from '@/model/types';
import { pendingReview, questionRows } from '@/model/visualQuestions';
import { PlanProvider, usePlan } from '@/store/PlanStore';
import { useSession } from '@/store/Session';
import { Banner, Body, Button, Card, Icon, LinkText, Nav, Pill, Screen, T } from '@/ui/components';
import { color, type Tone } from '@/ui/theme';

// N1 Patients. /nurse?demo=1 shows the demo list (James); /nurse shows the signed-in nurse's patients.
export default function Patients() {
  const { demo } = useLocalSearchParams<{ demo?: string }>();
  const { session } = useSession();
  if (demo)
    return (
      <PlanProvider patientId={DEMO_PATIENT_ID}>
        <DemoList />
      </PlanProvider>
    );
  if (session?.kind !== 'nurse') return <Redirect href="/" />;
  return <RealList key={session.token} token={session.token} name={session.nurse.name} unit={session.nurse.unit} />;
}

function DemoList() {
  const { current, reload } = usePlan();
  useFocusEffect(
    useCallback(() => {
      void reload();
    }, [reload]),
  );
  const flags: Flag[] = [{ label: 'Demo data', tone: 'lav' }];
  const needsReview = current
    ? allActions(current.plan).some(actionNeedsReview) || questionRows(current.plan).some(({ target }) => pendingReview(target))
    : false;
  if (needsReview) flags.unshift({ label: 'Instruction needs review', tone: 'amber' });
  return (
    <Screen>
      <Nav title="My Patients" sub={`${NURSE.unit} · ${NURSE.name}`} large back />
      <Body>
        <PatientCard
          name={demoPatient.name}
          procedure={current?.plan.procedure_title ?? '…'}
          meta={demoPatient.note}
          flags={flags}
          onPress={() => router.push({ pathname: '/nurse/[patientId]', params: { patientId: DEMO_PATIENT_ID } })}
        />
        {OTHER_PATIENTS.map((p) => (
          <PatientCard key={p.name} name={p.name} procedure={p.procedure} meta={p.meta} flags={p.flag ? [{ label: p.flag, tone: 'amber' }] : []} disabled />
        ))}
        <RecordedHint />
      </Body>
    </Screen>
  );
}

function RealList({ token, name, unit }: { token: string; name: string; unit: string }) {
  const { ended, end } = useSession();
  const [rows, setRows] = useState<NursePatient[] | null>(null);
  const [error, setError] = useState<string | null>(null);

  const load = useCallback(async () => {
    try {
      setRows((await auth.patients(token)).patients);
      setError(null);
    } catch (e) {
      if (e instanceof SignedOutError) ended();
      setError(e instanceof Error ? e.message : String(e));
    }
  }, [token, ended]);

  useFocusEffect(
    useCallback(() => {
      void load();
    }, [load]),
  );

  return (
    <Screen>
      <Nav title="My Patients" sub={[unit, name].filter(Boolean).join(' · ')} large back />
      <Body>
        {error && (
          <>
            <Banner tone="red">Couldn’t load your patients. {error}</Banner>
            <Button kind="outline" label="Try again" onPress={() => void load()} />
          </>
        )}
        {!rows && !error && <ActivityIndicator color={color.primary} />}
        {rows?.length === 0 && <Banner>No patients are assigned to you yet.</Banner>}
        {rows?.map((p) => {
          const flags: Flag[] = [];
          if (p.has_draft) flags.push({ label: 'New care plan available', tone: 'lav' });
          if (p.needs_review) flags.push({ label: 'Instruction needs review', tone: 'amber' });
          if (!p.headset_paired) flags.push({ label: 'Headset not paired', tone: 'amber' });
          return (
            <PatientCard
              key={p.id}
              name={p.name}
              procedure={p.procedure_title}
              meta={p.note}
              flags={flags}
              onPress={() => router.push({ pathname: '/nurse/[patientId]', params: { patientId: p.id } })}
            />
          );
        })}
        <RecordedHint />
        <LinkText onPress={() => void end().then(() => router.replace('/'))}>Sign out</LinkText>
      </Body>
    </Screen>
  );
}

const RecordedHint = () => <Banner>New instructions are recorded with the headset. They appear here after the AI decomposes them into steps.</Banner>;

type Flag = { label: string; tone: Tone };

function PatientCard(props: { name: string; procedure: string; meta: string; flags: Flag[]; onPress?: () => void; disabled?: boolean }) {
  return (
    <Card onPress={props.onPress} style={[styles.card, props.disabled && { opacity: 0.6 }]}>
      <View style={styles.avatar}>
        <T w="semibold" c="#fff">
          {initials(props.name)}
        </T>
      </View>
      <View style={{ flex: 1, gap: 2 }}>
        <T w="semibold" size={16}>
          {props.name}
        </T>
        <T size={14}>{props.procedure}</T>
        {props.meta ? (
          <T size={13} c={color.muted}>
            {props.meta}
          </T>
        ) : null}
        {props.flags.length > 0 && (
          <View style={styles.flags}>
            {props.flags.map((f) => (
              <Pill key={f.label} tone={f.tone}>
                {f.label}
              </Pill>
            ))}
          </View>
        )}
      </View>
      <Icon name="chevron" />
    </Card>
  );
}

const styles = StyleSheet.create({
  card: { flexDirection: 'row', alignItems: 'center', gap: 14, paddingVertical: 18 },
  avatar: { width: 46, height: 46, borderRadius: 23, backgroundColor: color.avatar, alignItems: 'center', justifyContent: 'center' },
  flags: { flexDirection: 'row', flexWrap: 'wrap', gap: 6, paddingTop: 4 },
});
