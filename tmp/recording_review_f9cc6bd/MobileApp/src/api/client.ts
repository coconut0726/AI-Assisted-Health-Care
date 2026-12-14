import AsyncStorage from '@react-native-async-storage/async-storage';
import { DEMO_PATIENT_ID, demoPatient, demoVersion } from '@/data/demo';
import { changedStepIds } from '@/model/plan';
import type { ActionProcedure, Devices, Draft, InvitePreview, Nurse, NursePatient, PatientInfo, PlanVersion } from '@/model/types';

// Talks to the care-plan server (CarePlanServer/, see docs/SCHEMA_mobile.md).
// Set EXPO_PUBLIC_SERVER_URL to use it. Without it only the James Carter demo works, kept on the phone.
export const SERVER_URL = (process.env.EXPO_PUBLIC_SERVER_URL ?? '').replace(/\/$/, '');

// Opens the demo patient only. It ships inside the app bundle, so the server gives it nothing else.
// Left out of the public web app: there the demo stays on the phone and cannot reach the cloud.
const DEMO_TOKEN = process.env.EXPO_PUBLIC_SERVER_TOKEN ?? '';

export class ConflictError extends Error {}
/** The server no longer accepts this sign-in or device: signed out, unpaired or expired. */
export class SignedOutError extends Error {}

async function request<T>(method: string, path: string, token = '', body?: unknown): Promise<T> {
  if (!SERVER_URL) throw new Error('This build has no care-plan server. Only the demo works.');
  const headers: Record<string, string> = { 'Content-Type': 'application/json' };
  if (token) headers.Authorization = `Bearer ${token}`;
  let res: Response;
  try {
    res = await fetch(SERVER_URL + path, { method, headers, body: body === undefined ? undefined : JSON.stringify(body) });
  } catch {
    throw new Error('Can’t reach the care-plan server. Check the internet connection.');
  }
  if (res.ok) return (await res.json()) as T;
  const raw = await res.text();
  let message = raw;
  try {
    message = (JSON.parse(raw) as { error?: string }).error ?? raw;
  } catch {
    // not JSON: show the text as is
  }
  if (res.status === 409) throw new ConflictError(message || 'The plan was changed somewhere else. Reload and try again.');
  if (res.status === 401 && token && token !== DEMO_TOKEN) throw new SignedOutError(message);
  throw new Error(message || `Server error ${res.status}`);
}

const patientPath = (id: string) => `/api/patients/${encodeURIComponent(id)}`;

export const auth = {
  signIn: (email: string, password: string) => request<{ token: string; nurse: Nurse }>('POST', '/api/auth/nurse', '', { email, password }),
  previewNurseInvite: (code: string) => request<{ email: string; name: string; unit: string }>('POST', '/api/nurse-invites/preview', '', { code }),
  acceptNurseInvite: (code: string, password: string) =>
    request<{ token: string; nurse: Nurse }>('POST', '/api/nurse-invites/accept', '', { code, password }),
  signOut: (token: string) => request<unknown>('POST', '/api/auth/sign-out', token, {}),
  patients: (token: string) => request<{ patients: NursePatient[] }>('GET', '/api/me/patients', token),
  previewInvite: (code: string) => request<InvitePreview>('POST', '/api/invites/preview', '', { code }),
  acceptInvite: (code: string, deviceName: string) =>
    request<{ token: string; patient: PatientInfo }>('POST', '/api/invites/accept', '', { code, device_name: deviceName }),
};

export const devices = {
  get: (token: string, id: string) => request<Devices>('GET', `${patientPath(id)}/devices`, token),
  pairHeadset: (token: string, id: string, code: string) => request<Devices>('POST', `${patientPath(id)}/headset`, token, { code }),
  unpairHeadset: (token: string, id: string) => request<Devices>('DELETE', `${patientPath(id)}/headset`, token),
  invite: (token: string, id: string) => request<{ code: string; expires_in: number }>('POST', `${patientPath(id)}/invites`, token, {}),
};

export const drafts = {
  get: (token: string, id: string) => request<{ draft: Draft | null }>('GET', `${patientPath(id)}/draft`, token),
  accept: (token: string, id: string, draftId: string, baseVersion: number) =>
    request<PlanVersion>('POST', `${patientPath(id)}/draft/accept`, token, { id: draftId, base_version: baseVersion }),
  discard: (token: string, id: string, draftId: string) => request<unknown>('DELETE', `${patientPath(id)}/draft/${draftId}`, token),
};

export interface PlanApi {
  readonly mode: 'server' | 'on-device';
  getPatient(): Promise<PatientInfo>;
  getPlan(): Promise<PlanVersion>;
  savePlan(baseVersion: number, plan: ActionProcedure): Promise<PlanVersion>;
  reset?(): Promise<PlanVersion>;
}

class ServerApi implements PlanApi {
  readonly mode = 'server' as const;
  constructor(private readonly patientId: string, private readonly token: string) {}

  async getPatient() {
    return this.patientId === DEMO_PATIENT_ID ? demoPatient : request<PatientInfo>('GET', patientPath(this.patientId), this.token);
  }

  getPlan() {
    return request<PlanVersion>('GET', `${patientPath(this.patientId)}/plan`, this.token);
  }

  savePlan(baseVersion: number, plan: ActionProcedure) {
    return request<PlanVersion>('PUT', `${patientPath(this.patientId)}/plan`, this.token, { base_version: baseVersion, plan });
  }
}

/** The demo patient without a server or demo token (the public web app): kept on this phone. */
class OnDeviceApi implements PlanApi {
  readonly mode = 'on-device' as const;
  private readonly key = `ahc.plan.${DEMO_PATIENT_ID}`;

  async getPatient() {
    return demoPatient;
  }

  async getPlan(): Promise<PlanVersion> {
    try {
      const raw = await AsyncStorage.getItem(this.key);
      if (raw) return JSON.parse(raw) as PlanVersion;
    } catch {
      // storage unavailable: fall back to the demo plan
    }
    return this.reset();
  }

  async savePlan(baseVersion: number, plan: ActionProcedure): Promise<PlanVersion> {
    const current = await this.getPlan();
    if (current.version !== baseVersion) throw new ConflictError('The plan was changed somewhere else. Reload and try again.');
    const next: PlanVersion = {
      patient_id: DEMO_PATIENT_ID,
      version: current.version + 1,
      updated_at: new Date().toISOString(),
      updated_by: 'nurse',
      plan,
      changed_step_ids: changedStepIds(current.plan, plan),
    };
    await AsyncStorage.setItem(this.key, JSON.stringify(next)).catch(() => undefined);
    return next;
  }

  async reset(): Promise<PlanVersion> {
    const v = demoVersion();
    await AsyncStorage.setItem(this.key, JSON.stringify(v)).catch(() => undefined);
    return v;
  }
}

/** The demo patient never uses a real sign-in, and a real patient never uses the demo token. */
export function planApi(patientId: string, token: string): PlanApi {
  if (patientId === DEMO_PATIENT_ID) return SERVER_URL && DEMO_TOKEN ? new ServerApi(patientId, DEMO_TOKEN) : new OnDeviceApi();
  return new ServerApi(patientId, token);
}
