import { router } from 'expo-router';
import { useEffect } from 'react';
import { StyleSheet, View } from 'react-native';
import { SERVER_URL } from '@/api/client';
import { DEMO_PATIENT_ID, demoPatient } from '@/data/demo';
import { PlanProvider, usePlan } from '@/store/PlanStore';
import { useSession } from '@/store/Session';
import { Banner, Body, Button, Card, Icon, LinkText, Pill, Screen, T } from '@/ui/components';
import { confirm } from '@/ui/dialogs';
import Mascot from '@/ui/Mascot';
import { resetSplash } from '@/ui/Splash';
import { color } from '@/ui/theme';

const launch = { done: false }; // a signed-in nurse or joined patient goes straight to their screen, once per launch

// E1 Welcome: real entry on top, the James Carter demo below. The demo never needs a sign-in or pairing.
export default function Welcome() {
  const { session, notice, end } = useSession();
  useEffect(() => {
    if (launch.done) return;
    launch.done = true;
    if (session) router.push(session.kind === 'nurse' ? '/nurse' : '/patient');
  }, [session]);

  return (
    <Screen>
      <Body>
        <View style={styles.hero}>
          <Mascot size={120} />
          <T w="semibold" size={24}>
            AI-Assisted Home Care
          </T>
          <T c={color.muted}>Who is using this phone?</T>
        </View>
        {notice && <Banner tone="amber">{notice}</Banner>}
        <Card style={styles.card}>
          {session?.kind === 'nurse' && (
            <>
              <Button label={`Continue as ${session.nurse.name}`} onPress={() => router.push('/nurse')} />
              <Button kind="outline" label="Sign out" onPress={() => void end()} />
            </>
          )}
          {session?.kind === 'patient' && (
            <>
              <Button label={`Open ${session.patient.name}’s care plan`} onPress={() => router.push('/patient')} />
              <Button
                kind="outline"
                label="Leave this care plan"
                onPress={() =>
                  confirm('Leave this care plan?', 'This phone will stop showing it. You need a new invite from the nurse to join again.', 'Leave', () => void end())
                }
              />
            </>
          )}
          {!session && (
            <>
              <Button label="I’m a nurse" onPress={() => router.push('/sign-in')} disabled={!SERVER_URL} />
              <Button kind="outline" label="I’m a patient or caregiver" onPress={() => router.push('/join')} disabled={!SERVER_URL} />
              {!SERVER_URL && (
                <T size={12} c={color.muted}>
                  This build has no care-plan server, so only the demo works.
                </T>
              )}
            </>
          )}
        </Card>
        <Card style={styles.card}>
          <View style={styles.row}>
            <T w="semibold" style={{ flex: 1 }}>
              Try the demo
            </T>
            <Pill tone="lav">Demo data</Pill>
          </View>
          <T size={13} c={color.muted}>
            {demoPatient.name} · {demoPatient.procedure_title}. No sign-in or pairing needed.
          </T>
          <DemoRow title="Open as nurse" text="Review and edit James’s care plan" onPress={() => router.push({ pathname: '/nurse', params: { demo: '1' } })} />
          <DemoRow title="Open as patient" text="See James’s care plan" onPress={() => router.push({ pathname: '/patient', params: { demo: '1' } })} />
          <PlanProvider patientId={DEMO_PATIENT_ID}>
            <ResetDemo />
          </PlanProvider>
        </Card>
      </Body>
    </Screen>
  );
}

function ResetDemo() {
  const { mode, reset } = usePlan();
  if (mode !== 'on-device') return null;
  return (
    <LinkText
      onPress={() =>
        confirm('Reset demo?', 'This puts the care plan back to the version the AI made.', 'Reset', () => {
          void reset();
          void resetSplash();
        })
      }
    >
      Reset demo
    </LinkText>
  );
}

function DemoRow({ title, text, onPress }: { title: string; text: string; onPress: () => void }) {
  return (
    <Card onPress={onPress} style={styles.demo}>
      <View style={{ flex: 1, gap: 2 }}>
        <T w="semibold" size={14}>
          {title}
        </T>
        <T size={12} c={color.muted}>
          {text}
        </T>
      </View>
      <Icon name="chevron" />
    </Card>
  );
}

const styles = StyleSheet.create({
  hero: { alignItems: 'center', gap: 6, paddingVertical: 10 },
  card: { gap: 10, padding: 16 },
  row: { flexDirection: 'row', alignItems: 'center', gap: 8 },
  demo: { flexDirection: 'row', alignItems: 'center', backgroundColor: color.bg, borderRadius: 16, shadowOpacity: 0, elevation: 0 },
});
