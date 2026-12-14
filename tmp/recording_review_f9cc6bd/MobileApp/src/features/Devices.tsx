import { router, useFocusEffect } from 'expo-router';
import { useCallback, useState } from 'react';
import { ActivityIndicator, StyleSheet, View } from 'react-native';
import { devices as api, SignedOutError } from '@/api/client';
import type { Devices } from '@/model/types';
import { usePlan } from '@/store/PlanStore';
import { useSession } from '@/store/Session';
import { Banner, Body, Button, Card, Pill, T } from '@/ui/components';
import { confirm, notify } from '@/ui/dialogs';
import { color } from '@/ui/theme';

const when = (seconds: number) => {
  const d = new Date(seconds * 1000);
  const time = d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
  return d.toDateString() === new Date().toDateString() ? `today at ${time}` : `on ${d.toLocaleDateString()}`;
};

/** N11 / N13: the headset and phones of one patient. Not shown for the demo. */
export function DevicesTab({ justPaired }: { justPaired?: boolean }) {
  const { patientId, patient } = usePlan();
  const { session, ended } = useSession();
  const token = session?.token ?? '';
  const [devices, setDevices] = useState<Devices | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const load = useCallback(async () => {
    try {
      setDevices(await api.get(token, patientId));
      setError(null);
    } catch (e) {
      if (e instanceof SignedOutError) ended();
      setError(e instanceof Error ? e.message : String(e));
    }
  }, [token, patientId, ended]);

  useFocusEffect(
    useCallback(() => {
      void load();
    }, [load]),
  );

  const unpair = () =>
    confirm('Unpair this headset?', `It stops opening ${patient?.name ?? 'this patient'}’s care plan and removes the saved copy the next time it is online.`, 'Unpair', () => {
      setBusy(true);
      api
        .unpairHeadset(token, patientId)
        .then(setDevices, (e: unknown) => notify('Not unpaired', e instanceof Error ? e.message : String(e)))
        .finally(() => setBusy(false));
    });

  if (error)
    return (
      <Body>
        <Banner tone="red">Couldn’t load the devices. {error}</Banner>
        <Button kind="outline" label="Try again" onPress={() => void load()} />
      </Body>
    );
  if (!devices)
    return (
      <Body>
        <ActivityIndicator color={color.primary} />
      </Body>
    );

  const { headset, phones } = devices;
  const first = patient?.name.split(' ')[0] ?? 'the patient';
  return (
    <Body>
      {justPaired && headset && <Banner tone="green">{`✓ Headset paired. It will open ${first}’s care plan.`}</Banner>}
      <Card style={styles.card}>
        <Head title="Headset" ok={!!headset} label={headset ? 'Paired' : 'Not paired'} />
        <T size={13} c={color.muted}>
          {headset
            ? `${headset.name} · paired ${when(headset.paired_at)}${headset.paired_by ? ` by ${headset.paired_by}` : ''}`
            : 'Pair a headset so it always opens this patient’s care plan.'}
        </T>
        {headset ? (
          <Button kind="outline" label="Unpair" onPress={unpair} disabled={busy} />
        ) : (
          <Button label="Pair headset" onPress={() => router.push({ pathname: '/nurse/[patientId]/pair', params: { patientId } })} />
        )}
      </Card>
      <Card style={styles.card}>
        <Head title="Patient’s phone" ok={phones.length > 0} label={phones.length > 0 ? 'Joined' : 'Not joined'} />
        <T size={13} c={color.muted}>
          {phones.length > 0
            ? phones.map((p) => `${p.name} · joined ${when(p.paired_at)}`).join('\n')
            : 'Invite the patient or a caregiver to see the plan on their phone.'}
        </T>
        <Button kind="outline" label="Invite patient" onPress={() => router.push({ pathname: '/nurse/[patientId]/invite', params: { patientId } })} />
      </Card>
    </Body>
  );
}

function Head({ title, ok, label }: { title: string; ok: boolean; label: string }) {
  return (
    <View style={styles.row}>
      <T w="semibold" style={{ flex: 1 }}>
        {title}
      </T>
      <Pill tone={ok ? 'primary' : 'amber'}>{label}</Pill>
    </View>
  );
}

const styles = StyleSheet.create({
  card: { gap: 10, padding: 16 },
  row: { flexDirection: 'row', alignItems: 'center', gap: 8 },
});
