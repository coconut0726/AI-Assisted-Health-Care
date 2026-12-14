import { Redirect, router } from 'expo-router';
import { useState } from 'react';
import { KeyboardAvoidingView, Platform, StyleSheet, TextInput, View } from 'react-native';
import { devices } from '@/api/client';
import { PlanStatus } from '@/features/status';
import { usePlan } from '@/store/PlanStore';
import { useSession } from '@/store/Session';
import { Banner, Body, Button, Card, Detail, Nav, Screen, T } from '@/ui/components';
import { color } from '@/ui/theme';

// N12 Pair Headset: the headset shows a 6-digit code, the nurse types it here.
export default function PairHeadset() {
  const { patientId, patient, current, demo } = usePlan();
  const { session } = useSession();
  const [code, setCode] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  if (demo) return <Redirect href={{ pathname: '/nurse/[patientId]', params: { patientId } }} />;
  if (!patient || !current) return <Screen><PlanStatus /></Screen>;

  const pair = async () => {
    setBusy(true);
    setError(null);
    try {
      await devices.pairHeadset(session?.token ?? '', patientId, code);
      router.dismissTo({ pathname: '/nurse/[patientId]', params: { patientId, tab: 'devices', paired: '1' } });
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
      setCode('');
    } finally {
      setBusy(false);
    }
  };

  return (
    <Screen>
      <Nav title="Pair headset" sub={`For ${patient.name}`} back />
      <KeyboardAvoidingView style={{ flex: 1 }} behavior={Platform.OS === 'ios' ? 'padding' : undefined}>
        <Body style={{ gap: 14 }}>
          <T size={14}>Turn on the headset, choose “Pair this headset”, then enter the code it shows.</T>
          <View style={styles.row}>
            {Array.from({ length: 6 }, (_, i) => (
              <View key={i} style={[styles.box, i === code.length && styles.active]}>
                <T w="semibold" size={26}>
                  {code[i] ?? ''}
                </T>
              </View>
            ))}
            <TextInput
              value={code}
              onChangeText={(v) => setCode(v.replace(/\D/g, '').slice(0, 6))}
              keyboardType="number-pad"
              autoFocus
              caretHidden
              accessibilityLabel="Headset code"
              style={styles.hidden}
            />
          </View>
          <T size={12} c={color.muted}>
            The code works for 5 minutes.
          </T>
          <Card style={{ gap: 12, padding: 16 }}>
            <Detail label="Patient" value={patient.name} />
            <Detail label="Care plan" value={current.plan.procedure_title} />
          </Card>
          <Banner tone="amber">If this headset was paired with someone else, that patient’s saved plan is removed from it.</Banner>
          {error && <Banner tone="red">{error}</Banner>}
          <Button label={busy ? 'Pairing…' : 'Pair headset'} onPress={() => void pair()} disabled={busy || code.length !== 6} />
        </Body>
      </KeyboardAvoidingView>
    </Screen>
  );
}

const styles = StyleSheet.create({
  row: { flexDirection: 'row', gap: 8 },
  box: { flex: 1, height: 60, borderRadius: 16, backgroundColor: color.surface, borderWidth: 1, borderColor: color.border, alignItems: 'center', justifyContent: 'center' },
  active: { borderColor: color.primary, borderWidth: 2 },
  hidden: { position: 'absolute', top: 0, left: 0, right: 0, bottom: 0, opacity: 0.01, fontSize: 16 },
});
