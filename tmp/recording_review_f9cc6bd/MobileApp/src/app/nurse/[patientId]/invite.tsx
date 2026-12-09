import { Redirect, useLocalSearchParams } from 'expo-router';
import { useCallback, useEffect, useState } from 'react';
import { ActivityIndicator, StyleSheet } from 'react-native';
import { devices } from '@/api/client';
import { inviteText } from '@/model/invite';
import { usePlan } from '@/store/PlanStore';
import { useSession } from '@/store/Session';
import { Banner, Body, Button, Card, goBack, Nav, Screen, T } from '@/ui/components';
import QrCode from '@/ui/QrCode';
import { color } from '@/ui/theme';

// N14 Invite Patient. Making a code ends any earlier unused one.
export default function Invite() {
  const { patientId } = useLocalSearchParams<{ patientId: string }>();
  const { patient, demo } = usePlan();
  const { session } = useSession();
  const token = session?.token ?? '';
  const [code, setCode] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);

  const create = useCallback(() => {
    devices.invite(token, patientId).then(
      (r) => {
        setCode(r.code);
        setError(null);
      },
      (e: unknown) => setError(e instanceof Error ? e.message : String(e)),
    );
  }, [token, patientId]);

  useEffect(() => {
    if (!demo) create();
  }, [demo, create]);

  if (demo) return <Redirect href={{ pathname: '/nurse/[patientId]', params: { patientId } }} />;
  return (
    <Screen>
      <Nav title="Invite patient" sub={patient ? `For ${patient.name}` : undefined} back />
      <Body style={{ gap: 14 }}>
        <Card style={styles.card}>
          <T size={14} style={styles.center}>
            Ask the patient or caregiver to scan this in the app.
          </T>
          {code ? <QrCode text={inviteText(code)} /> : !error && <ActivityIndicator color={color.primary} />}
          {code && (
            <T w="semibold" size={17} selectable style={styles.center}>
              Or type {code}
            </T>
          )}
          <T size={12} c={color.muted} style={styles.center}>
            Expires in 24 hours · can be used once
          </T>
        </Card>
        {error && <Banner tone="red">{error}</Banner>}
        <Button
          kind="outline"
          label="Create a new code"
          onPress={() => {
            setCode(null);
            create();
          }}
        />
        <Button label="Done" onPress={() => goBack({ pathname: '/nurse/[patientId]', params: { patientId, tab: 'devices' } })} />
      </Body>
    </Screen>
  );
}

const styles = StyleSheet.create({
  card: { alignItems: 'center', gap: 14, padding: 20 },
  center: { textAlign: 'center' },
});
