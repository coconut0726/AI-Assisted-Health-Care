# Care-plan server

The cloud between the headset and the mobile app. It stores every version of each patient's care plan (`action_requirements_v1`) and serves the API in `docs/SCHEMA_mobile.md`.

- **Cloud:** Google Cloud Run + Firestore (`CARE_PLAN_STORE=firestore`, set in the `Dockerfile`).
- **Local:** SQLite in `data/` (git-ignored), standard library only. Use it for development and tests.

## Run locally

```bash
python CarePlanServer/care_plan_server.py               # http://0.0.0.0:8770, SQLite, seeds the demo patient "james"
python CarePlanServer/care_plan_server.py --reset-demo  # wipe james's versions and seed the burn demo again
python -m unittest discover -s CarePlanServer -p "test_*.py"
```

## Environment

| Variable | Meaning |
|---|---|
| `CARE_PLAN_STORE` | `sqlite` (default) or `firestore` |
| `CARE_PLAN_TOKEN` | Opens the demo patient `james` and nothing else. The app sends it as `EXPO_PUBLIC_SERVER_TOKEN`. Unset (local): the demo is open. |
| `CARE_PLAN_ADMIN_TOKEN` | For `manage.py`. Unset: nurses and patients cannot be added. Never put it in an app build or in Unity's token window. |
| `GEMINI_API_KEY` | Fills `error_type` / `violation_condition` for new Watch-out items. Without it a plain fallback is used. |
| `CARE_PLAN_MODEL` | Gemini model, default `gemini-3.8-flash` |
| `PORT` | Set by Cloud Run; locally 8770 |

## Nurses and patients

Permissions, pairing and invites are described in `docs/SCHEMA_mobile.md`. Nobody can register on their own. `manage.py invite-nurse` prints a one-time code (7 days); the nurse types it in the app under Nurse sign in, "I have an invite", and sets their own password:

```bash
export CARE_PLAN_ADMIN_TOKEN=...   # the same value the server has
python CarePlanServer/manage.py invite-nurse --server URL --email nurse@example.org --name "Nurse Lee" --unit "Burn Unit"
python CarePlanServer/manage.py add-patient --server URL --name "Aisha Rahman" --note "Week 1 at home" --nurse nurse@example.org --plan CarePlanServer/seed/burn_action_requirements.json
```

An invite for an existing email sets a new password when it is used and signs out that nurse everywhere. `add-nurse` does the same from the PC and asks for the password. Unity's publisher uses the demo token, so it can publish to `james` only.

## Recordings

`recordings.py` and `planner.py` turn a nurse's recording into a draft plan; see `docs/SCHEMA_mobile.md`. They need `GEMINI_API_KEY`. One recording makes about 12 to 20 Gemini calls.

## Deploy to Google Cloud (one time)

Do these yourself in the Google Cloud console: create a project, link a billing account, then install the gcloud CLI and run `gcloud auth login`. Then from the repo root (replace `PROJECT_ID`):

```bash
gcloud config set project PROJECT_ID
gcloud services enable run.googleapis.com firestore.googleapis.com cloudbuild.googleapis.com artifactregistry.googleapis.com secretmanager.googleapis.com
gcloud firestore databases create --location=us-east1
```

Secrets (the values never go into git or into the deploy command):

```bash
printf '%s' "$GEMINI_API_KEY" | gcloud secrets create gemini-api-key --data-file=-
python -c "import secrets; print(secrets.token_urlsafe(24), end='')" | gcloud secrets create care-plan-token --data-file=-
python -c "import secrets; print(secrets.token_urlsafe(32), end='')" | gcloud secrets create care-plan-admin-token --data-file=-
```

Let Cloud Run's service account read the secrets and use Firestore (`PROJECT_NUMBER` is shown by `gcloud projects describe PROJECT_ID`):

```bash
SA=PROJECT_NUMBER-compute@developer.gserviceaccount.com
gcloud projects add-iam-policy-binding PROJECT_ID --member=serviceAccount:$SA --role=roles/datastore.user
gcloud projects add-iam-policy-binding PROJECT_ID --member=serviceAccount:$SA --role=roles/secretmanager.secretAccessor
```

Deploy (also how to update it later):

```bash
gcloud run deploy care-plan --source CarePlanServer --region us-east1 --allow-unauthenticated --timeout 600 \
  --max-instances 1 --set-secrets GEMINI_API_KEY=gemini-api-key:latest,CARE_PLAN_TOKEN=care-plan-token:latest,CARE_PLAN_ADMIN_TOKEN=care-plan-admin-token:latest
```

The command prints the service URL, for example `https://care-plan-xxxxx-ue.a.run.app`. `--allow-unauthenticated` only opens the door to Cloud Run; `accounts.py` decides what each `/api` call may do.

## Point the app at it

```bash
cd MobileApp
EXPO_PUBLIC_SERVER_URL=https://care-plan-xxxxx-ue.a.run.app EXPO_PUBLIC_SERVER_TOKEN=<token> npx expo start
```

Read the token with `gcloud secrets versions access latest --secret=care-plan-token`.

## Publish a Unity plan

In Unity, use **AHC → Requirement Generation → Save & publish to server…**, or **AHC → Cloud Plan → Publish JSON…** for an existing asset. Select a saved `action_requirements_v1` file, this server's URL and an existing patient ID (default `james`). Set the token with **Set Access Token…**, check the live server version, then publish. The Editor sends `PUT /api/patients/:id/plan` with `{base_version, plan, updated_by: "ai"}`. A stale version returns `409` and is never retried automatically. Successful publication creates the next version; it does not edit the source asset or replace an active V3 run.

The nurse app reads the same structured plan after a reload: preconditions appear under **Before**, postconditions under **Done when**, local error criteria under **Watch out**, and procedure rules under **Safety Rules**. Expert-review flags stay set until reviewed in the nurse workflow. Mobile-only fields such as supplies are retained when publishing an existing JSON directly. If the file has no `supplies` (or no `notify_nurse`), the server keeps the previous version's for the same case (same `instruction`); another case starts without them. An explicit empty `supplies` list clears them.

`updated_by` is optional and defaults to `"nurse"` for existing phone clients; `"ai"` identifies a PC publication and does not imply nurse approval. Update an older deployed server with the deploy command above to support this source label. Older servers still accept publication but label the resulting version as a nurse edit; Unity reports that mismatch after upload. New patients must be provisioned on the server; publication updates an existing patient's plan.

## Data and privacy

Firestore layout: `patients/<id>` holds `latest_version`; `patients/<id>/versions/<n>` holds each version, with the plan as a JSON string. `profiles`, `nurses`, `sessions`, `pairings` and `invites` hold the accounts. This setup is for made-up patients only: real patient data needs a compliant setup and approval first.
