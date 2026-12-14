import { CameraView, useCameraPermissions } from 'expo-camera';
import { router, useIsFocused } from 'expo-router';
import { useEffect, useRef, useState } from 'react';
import { Platform, StyleSheet, View } from 'react-native';
import { auth } from '@/api/client';
import { parseInvite } from '@/model/invite';
import type { InvitePreview } from '@/model/types';
import { useSession } from '@/store/Session';
import { Banner, Body, Button, Card, Detail, Label, LinkText, Nav, Screen, T } from '@/ui/components';
import { Input } from '@/ui/fields';
import { prepareScanner } from '@/ui/scanner';
import { color } from '@/ui/theme';

const DEVICE_NAME = Platform.OS === 'ios' ? 'iPhone' : Platform.OS === 'android' ? 'Android phone' : 'Web browser';

// E3 Scan invite and E4 Confirm. The code stays in memory, not in the route.
export default function Join() {
  const { start } = useSession();
  const focused = useIsFocused();
  const [permission, ask] = useCameraPermissions();
  const [typing, setTyping] = useState(false);
  const [code, setCode] = useState('');
  const [found, setFound] = useState<InvitePreview | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const lastScan = useRef('');
  const [scannerReady, setScannerReady] = useState(false);

  useEffect(() => {
    prepareScanner().catch(() => undefined).finally(() => setScannerReady(true));
  }, []);

  const check = async (value: string) => {
    setBusy(true);
    setError(null);
    try {
      setFound(await auth.previewInvite(value));
      setCode(value);
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setBusy(false);
    }
  };

  const scanned = (data: string) => {
    const value = parseInvite(data);
    if (!value || busy || value === lastScan.current) return; // the camera reports the same code many times
    lastScan.current = value;
    void check(value);
  };

  const join = async () => {
    setBusy(true);
    setError(null);
    try {
      const { token, patient } = await auth.acceptInvite(code, DEVICE_NAME);
      await start({ kind: 'patient', token, patient });
      router.replace('/patient');
    } catch (e) {
      setFound(null);
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setBusy(false);
    }
  };

  if (found)
    return (
      <Screen>
        <Nav title="Is this you?" sub="Check before joining" back />
        <Body>
          <Card style={{ gap: 12, padding: 16 }}>
            <Detail label="Patient" value={found.name} />
            <Detail label="Care plan" value={found.procedure_title} />
            <Detail label="Nurse" value={found.nurse_name} />
          </Card>
          <Banner>This phone will show only this patient’s care plan and feedback.</Banner>
          {error && <Banner tone="red">{error}</Banner>}
          <Button label={busy ? 'Joining…' : 'Yes, join'} onPress={() => void join()} disabled={busy} />
          <Button kind="outline" label="Not me" onPress={() => router.replace('/')} disabled={busy} />
        </Body>
      </Screen>
    );

  return (
    <Screen>
      <Nav title="Join your care plan" sub="Ask your nurse to show the invite code" back />
      <Body>
        {typing ? (
          <>
            <Label>Invite code</Label>
            <Input multiline={false} value={code} onChangeText={setCode} placeholder="ABCD-2345" autoCapitalize="characters" autoCorrect={false} autoFocus accessibilityLabel="Invite code" />
            <Button label={busy ? 'Checking…' : 'Continue'} onPress={() => void check(code)} disabled={busy || !code.trim()} />
            <LinkText onPress={() => setTyping(false)}>Scan the code instead</LinkText>
          </>
        ) : (
          <>
            <View style={styles.camera}>
              {permission?.granted && focused && scannerReady ? (
                <CameraView style={StyleSheet.absoluteFill} facing="back" barcodeScannerSettings={{ barcodeTypes: ['qr'] }} onBarcodeScanned={(e) => scanned(e.data)} />
              ) : (
                <View style={styles.ask}>
                  <T c="#fff" style={{ textAlign: 'center' }}>
                    {permission && !permission.canAskAgain ? 'Allow the camera in Settings, or type the code.' : 'The camera is used only to scan the invite code.'}
                  </T>
                  {permission?.canAskAgain !== false && <Button kind="outline" label="Allow camera" onPress={() => void ask()} />}
                </View>
              )}
              <View style={styles.frame} pointerEvents="none" />
            </View>
            <T size={14} style={{ textAlign: 'center' }}>
              Point the camera at the code on your nurse’s phone.
            </T>
            <LinkText onPress={() => setTyping(true)}>Type the code instead</LinkText>
          </>
        )}
        {error && <Banner tone="red">{error}</Banner>}
      </Body>
    </Screen>
  );
}

const styles = StyleSheet.create({
  camera: { aspectRatio: 1, borderRadius: 24, overflow: 'hidden', backgroundColor: '#2f4a35', alignItems: 'center', justifyContent: 'center' },
  ask: { gap: 12, padding: 24, zIndex: 1, maxWidth: 220 },
  frame: { position: 'absolute', width: '62%', height: '62%', borderRadius: 24, borderWidth: 3, borderColor: color.surface },
});
