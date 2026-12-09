import { createContext, useCallback, useContext, useEffect, useMemo, useState, type ReactNode } from 'react';
import { planApi, SignedOutError } from '@/api/client';
import { DEMO_PATIENT_ID } from '@/data/demo';
import type { ActionProcedure, PatientInfo, PlanVersion } from '@/model/types';
import { useSession } from './Session';

interface PlanState {
  patientId: string;
  /** The James Carter demo: no sign-in, no pairing. */
  demo: boolean;
  patient: PatientInfo | null;
  current: PlanVersion | null;
  error: string | null;
  loading: boolean;
  mode: 'server' | 'on-device';
  reload: () => Promise<void>;
  /** Saves a new version. Throws with a message the screen can show. */
  save: (plan: ActionProcedure) => Promise<PlanVersion>;
  reset: () => Promise<void>;
}

const PlanContext = createContext<PlanState | null>(null);

/** One patient's plan. Mounted per patient (and per sign-in), so no state carries over to another patient. */
export function PlanProvider({ patientId, children }: { patientId: string; children: ReactNode }) {
  const { session } = useSession();
  const token = patientId === DEMO_PATIENT_ID ? '' : (session?.token ?? '');
  return (
    <Provider key={`${patientId}:${token}`} patientId={patientId} token={token}>
      {children}
    </Provider>
  );
}

function Provider({ patientId, token, children }: { patientId: string; token: string; children: ReactNode }) {
  const { ended } = useSession();
  const api = useMemo(() => planApi(patientId, token), [patientId, token]);
  const [current, setCurrent] = useState<PlanVersion | null>(null);
  const [patient, setPatient] = useState<PatientInfo | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);

  const failed = useCallback(
    (e: unknown) => {
      if (e instanceof SignedOutError) ended();
      return e instanceof Error ? e.message : String(e);
    },
    [ended],
  );

  const load = useCallback(() => Promise.all([api.getPatient(), api.getPlan()]), [api]);

  const reload = useCallback(async () => {
    setLoading(true);
    try {
      const [p, v] = await load();
      setPatient(p);
      setCurrent(v);
      setError(null);
    } catch (e) {
      setError(failed(e));
    } finally {
      setLoading(false);
    }
  }, [load, failed]);

  useEffect(() => {
    let alive = true;
    load().then(
      ([p, v]) => {
        if (!alive) return;
        setPatient(p);
        setCurrent(v);
        setLoading(false);
      },
      (e: unknown) => {
        if (!alive) return;
        setError(failed(e));
        setLoading(false);
      },
    );
    return () => {
      alive = false;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps -- `failed` changes with the session; loading once per patient is enough
  }, [load]);

  const save = useCallback(
    async (plan: ActionProcedure) => {
      if (!current) throw new Error('The plan has not loaded yet.');
      try {
        const next = await api.savePlan(current.version, plan);
        setCurrent(next);
        return next;
      } catch (e) {
        failed(e);
        throw e;
      }
    },
    [api, current, failed],
  );

  const reset = useCallback(async () => {
    if (api.reset) setCurrent(await api.reset());
  }, [api]);

  const value = useMemo(
    () => ({ patientId, demo: patientId === DEMO_PATIENT_ID, patient, current, error, loading, mode: api.mode, reload, save, reset }),
    [patientId, patient, current, error, loading, api, reload, save, reset],
  );
  return <PlanContext.Provider value={value}>{children}</PlanContext.Provider>;
}

export function usePlan(): PlanState {
  const ctx = useContext(PlanContext);
  if (!ctx) throw new Error('usePlan must be used inside PlanProvider');
  return ctx;
}
