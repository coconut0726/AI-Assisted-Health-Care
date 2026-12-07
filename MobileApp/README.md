# Mobile app (Expo)

The iPhone app for the nurse and the caregiver/patient. It replaces the `Mobile/` web demo.
Screens follow the Figma page "Mobile". Data is `action_requirements_v1`, see `docs/SCHEMA_mobile.md`.

## Run on the iPhone

Needs Node 22.13 or later (`node -v`) and the Expo Go app on the iPhone. The Mac and the iPhone must be on the same Wi‑Fi.

```bash
cd MobileApp
npm install
npx expo start
```

Scan the QR code with the iPhone camera. It opens in Expo Go.

Browser preview on the Mac: `npx expo start --web`.

## Hosted web app

https://home-care-app-751280443418.us-east1.run.app (Cloud Run service `home-care-app`). It needs no Mac or PC. On the iPhone: open it in Safari, Share, Add to Home Screen.

```bash
bash hosting/deploy.sh         # build and deploy a new version; needs the gcloud CLI, signed in
bash hosting/deploy.sh build   # build into hosting/out only
```

The public build carries no demo token, so the James Carter demo is kept on each phone and does not sync with the headset. Nurse sign-in, invites and pairing use the cloud server. Sign-ins are kept in browser storage: use made-up patients only.

## Server

Without a server, the care plan is stored on the phone and starts from the burn demo (`src/data/`). "Reset demo" on the first screen restores it.

To use the care-plan server (Google Cloud Run, or a local copy on the PC; see `CarePlanServer/README.md`), start Expo with its address. `EXPO_PUBLIC_SERVER_TOKEN` opens the James Carter demo; nurses sign in and patients join with an invite:

```bash
EXPO_PUBLIC_SERVER_URL=https://care-plan-xxxxx-ue.a.run.app EXPO_PUBLIC_SERVER_TOKEN=<token> npx expo start
```

The endpoints the app calls are listed in `src/api/client.ts` and `docs/SCHEMA_mobile.md`.

## What's built

| Figma | Route |
|---|---|
| S0 Splash | first launch, over any screen |
| E1 Welcome | `/` |
| E2 Nurse Sign In | `/sign-in` |
| E5 Invite Code, E6 Set Password | `/nurse-invite` |
| E3 Scan Invite, E4 Confirm | `/join` |
| N1 Patients | `/nurse` (signed-in nurse), `/nurse?demo=1` (demo) |
| N11, N13 Devices | `/nurse/[patientId]`, Devices tab (not for the demo) |
| N12 Pair Headset | `/nurse/[patientId]/pair` |
| N2c New recording, N15 Review Recording | `/nurse/[patientId]`, `/nurse/[patientId]/draft` |
| N14 Invite Patient | `/nurse/[patientId]/invite` |
| N2 Care Steps, N3 Safety Rules, N5 Saved | `/nurse/[patientId]` (N5 = `?saved=1`) |
| N4 / N4b Edit Action | `/nurse/[patientId]/action/[actionId]` |
| N10 Edit Supplies | `/nurse/[patientId]/supplies` |
| P1 Care Steps, P2 Safety Rules | `/patient` (joined phone), `/patient?demo=1` (demo) |

The sign-in or invite is kept in the iPhone's keychain (`src/store/Session.tsx`). The demo needs neither and never uses them.

Not built yet: removing a joined phone, feedback and weekly report (N6–N9, P3–P4), editing a safety rule or the "Call the nurse if" card (no Figma screen yet).

## Checks

```bash
npx tsc --noEmit
npx expo lint
```
