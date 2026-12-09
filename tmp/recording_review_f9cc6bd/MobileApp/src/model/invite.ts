// The QR code on N14 holds "ahc-invite:ABCD-2345", so other QR codes are ignored.
const PREFIX = 'ahc-invite:';

export const inviteText = (code: string) => PREFIX + code;

export function parseInvite(data: string): string | null {
  const m = /^ahc-invite:([A-Z0-9]{4}-[A-Z0-9]{4})$/.exec(data.trim());
  return m ? m[1] : null;
}
