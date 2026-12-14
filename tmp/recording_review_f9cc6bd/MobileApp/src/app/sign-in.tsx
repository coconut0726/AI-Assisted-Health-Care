import { router } from 'expo-router';
import { useState } from 'react';
import { KeyboardAvoidingView, Platform } from 'react-native';
import { auth } from '@/api/client';
import { useSession } from '@/store/Session';
import { Banner, Body, Button, Label, LinkText, Nav, Screen } from '@/ui/components';
import { Input } from '@/ui/fields';

// E2 Nurse Sign In. There is no open registration: an administrator makes an invite (CarePlanServer/manage.py).
export default function SignIn() {
  const { start } = useSession();
  const [email, setEmail] = useState('');
  const [password, setPassword] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const submit = async () => {
    if (busy || !email.trim() || !password) return;
    setBusy(true);
    setError(null);
    try {
      const { token, nurse } = await auth.signIn(email.trim(), password);
      await start({ kind: 'nurse', token, nurse });
      router.replace('/nurse');
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setBusy(false);
    }
  };

  return (
    <Screen>
      <Nav title="Nurse sign in" sub="You’ll only see the patients assigned to you" back />
      <KeyboardAvoidingView style={{ flex: 1 }} behavior={Platform.OS === 'ios' ? 'padding' : undefined}>
        <Body>
          <Label>Work email</Label>
          <Input multiline={false} value={email} onChangeText={setEmail} placeholder="nurse@hospital.example" autoCapitalize="none" autoCorrect={false} keyboardType="email-address" textContentType="username" accessibilityLabel="Work email" />
          <Label>Password</Label>
          <Input multiline={false} value={password} onChangeText={setPassword} secureTextEntry textContentType="password" accessibilityLabel="Password" onSubmitEditing={() => void submit()} />
          {error && <Banner tone="red">{error}</Banner>}
          <Button label={busy ? 'Signing in…' : 'Sign in'} onPress={() => void submit()} disabled={busy || !email.trim() || !password} />
          <LinkText style={{ paddingVertical: 8 }} onPress={() => router.push('/nurse-invite')}>
            I have an invite
          </LinkText>
        </Body>
      </KeyboardAvoidingView>
    </Screen>
  );
}
