#!/usr/bin/env bash
# Builds the web app and deploys it to Cloud Run as "home-care-app".
#   bash hosting/deploy.sh          build and deploy
#   bash hosting/deploy.sh build    build into hosting/out only
# The public build has no EXPO_PUBLIC_SERVER_TOKEN: the James demo stays on each phone, so strangers cannot change the
# cloud demo or use Gemini.
set -euo pipefail
cd "$(dirname "$0")/.."
API="${API:-https://care-plan-751280443418.us-east1.run.app}"
OUT=hosting/out
rm -rf "$OUT" && mkdir -p "$OUT"
EXPO_PUBLIC_SERVER_URL="$API" EXPO_PUBLIC_SERVER_TOKEN="" EXPO_NO_DOTENV=1 npx expo export --platform web --output-dir "$OUT/dist" --clear
cp node_modules/zxing-wasm/dist/reader/zxing_reader.wasm "$OUT/dist/"
cp hosting/Dockerfile "$OUT/"
echo ".git" > "$OUT/.gcloudignore"   # upload everything else, also assets/node_modules fonts
sed "s#__API_ORIGIN__#$API#" hosting/nginx.conf > "$OUT/nginx.conf"
[ "${1:-}" = build ] && exit 0
"${GCLOUD:-gcloud}" run deploy home-care-app --source "$OUT" --region us-east1 --allow-unauthenticated --max-instances 2 --memory 256Mi --quiet
