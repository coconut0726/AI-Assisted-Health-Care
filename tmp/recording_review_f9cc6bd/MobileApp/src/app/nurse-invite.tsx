import { router } from 'expo-router';
import { useState } from 'react';
import { KeyboardAvoidingView, Platform } from 'react-native';
import { auth } from '@/api/client';
import { useSession } from '@/store/Session';
import { Banner, Body, Button, Card, Detail, Label, Nav, Screen } from '@/ui/components';
import { Input } from '@/ui/fields';

const MIN_PASSWORD = 10; // same as the server

// E5 Invite code and E6 Set password. The code stays in memory, not in the route.
export default function NurseInvite() {
  const { start } = useSession();
  const [code, setCode] = useState('');
  const [invite, setInvite] = useState<{ email: string; name: string; unit: string } | null>(null);
  const [password, setPassword] = useState('');
  const [again, setAgain] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const run = async (work: () => Promise<void>) => {
    if (busy) return;
    setBusy(true);
    setError(null);
    try {
      await work();
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setBusy(false);
    }
  };

  const check = () => run(async () => setInvite(await auth.previewNurseInvite(code)));

  const create = () => {
    if (password.length < MIN_PASSWORD) return setError(`The password needs at least ${MIN_PASSWORD} characters.`);
    if (password !== again) return setError('The two passwords differ.');
    return run(async () => {
      const { token, nurse } = await auth.acceptNurseInvite(code, password);
      await start({ kind: 'nurse', token, nurse });
      router.dismissTo('/');
      router.push('/nurse');
    });
  };

  return (
    <Screen>
      <Nav title={invite ? 'Set your password' : 'Use your invite'} sub={invite ? 'Check that this is you' : 'Your administrator sends the code'} back />
      <KeyboardAvoidingView style={{ flex: 1 }} behavior={Platform.OS === 'ios' ? 'padding' : undefined}>
        <Body>
          {invite ? (
            <>
              <Card style={{ gap: 12, padding: 16 }}>
                <Detail label="Nurse" value={invite.name} />
                <Detail label="Email" value={invite.email} />
                {invite.unit ? <Detail label="Unit" value={invite.unit} /> : null}
              </Card>
              <Label>Password ({MIN_PASSWORD} or more characters)</Label>
              <Input multiline={false} value={password} onChangeText={setPassword} secureTextEntry textContentType="newPassword" accessibilityLabel="New password" />
              <Label>Password again</Label>
              <Input multiline={false} value={again} onChangeText={setAgain} secureTextEntry textContentType="newPassword" accessibilityLabel="Password again" onSubmitEditing={() => void create()} />
              {error && <Banner tone="red">{error}</Banner>}
              <Button label={busy ? 'Saving…' : 'Create account'} onPress={() => void create()} disabled={busy || !password || !again} />
              <Button kind="outline" label="Not me" onPress={() => router.dismissTo('/')} disabled={busy} />
            </>
          ) : (
            <>
              <Label>Invite code</Label>
              <Input multiline={false} value={code} onChangeText={setCode} placeholder="ABCDE-23456" autoCapitalize="characters" autoCorrect={false} autoFocus accessibilityLabel="Nurse invite code" onSubmitEditing={() => void check()} />
              {error && <Banner tone="red">{error}</Banner>}
              <Button label={busy ? 'Checking…' : 'Continue'} onPress={() => void check()} disabled={busy || !code.trim()} />
            </>
          )}
        </Body>
      </KeyboardAvoidingView>
    </Screen>
  );
}
