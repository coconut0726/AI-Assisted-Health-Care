import AsyncStorage from '@react-native-async-storage/async-storage';
import * as SecureStore from 'expo-secure-store';
import { createContext, useCallback, useContext, useEffect, useMemo, useState, type ReactNode } from 'react';
import { Platform } from 'react-native';
import { auth } from '@/api/client';
import type { Nurse, PatientInfo } from '@/model/types';

/** Who uses this phone. The James Carter demo needs no session. */
export type Session =
  | { kind: 'nurse'; token: string; nurse: Nurse }
  | { kind: 'patient'; token: string; patient: PatientInfo };

// Keychain on the iPhone; the browser preview has no secure store.
const KEY = 'ahc.session';
const storage = {
  get: () => (Platform.OS === 'web' ? AsyncStorage.getItem(KEY) : SecureStore.getItemAsync(KEY)),
  set: (v: string) => (Platform.OS === 'web' ? AsyncStorage.setItem(KEY, v) : SecureStore.setItemAsync(KEY, v)),
  clear: () => (Platform.OS === 'web' ? AsyncStorage.removeItem(KEY) : SecureStore.deleteItemAsync(KEY)),
};

interface SessionState {
  session: Session | null;
  /** Why the last session ended, shown on the first screen. */
  notice: string | null;
  start: (s: Session) => Promise<void>;
  /** Signs out (nurse) or leaves the care plan (patient phone), on the server too. */
  end: () => Promise<void>;
  /** The server already ended it. */
  ended: () => void;
}

const SessionContext = createContext<SessionState | null>(null);

export function SessionProvider({ children }: { children: ReactNode }) {
  const [session, setSession] = useState<Session | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [loaded, setLoaded] = useState(false);

  useEffect(() => {
    storage
      .get()
      .then((raw) => {
        if (raw) setSession(JSON.parse(raw) as Session);
      })
      .catch(() => undefined)
      .finally(() => setLoaded(true));
  }, []);

  const start = useCallback(async (s: Session) => {
    await storage.set(JSON.stringify(s)).catch(() => undefined);
    setNotice(null);
    setSession(s);
  }, []);

  const clear = useCallback(() => {
    storage.clear().catch(() => undefined);
    setSession(null);
  }, []);

  const end = useCallback(async () => {
    if (session) await auth.signOut(session.token).catch(() => undefined);
    clear();
  }, [session, clear]);

  const ended = useCallback(() => {
    setNotice(
      session?.kind === 'patient'
        ? 'This phone is no longer joined to a care plan. Ask your nurse for a new invite.'
        : 'You were signed out. Please sign in again.',
    );
    clear();
  }, [session, clear]);

  const value = useMemo(() => ({ session, notice, start, end, ended }), [session, notice, start, end, ended]);
  return <SessionContext.Provider value={value}>{loaded ? children : null}</SessionContext.Provider>;
}

export function useSession(): SessionState {
  const ctx = useContext(SessionContext);
  if (!ctx) throw new Error('useSession must be used inside SessionProvider');
  return ctx;
}
