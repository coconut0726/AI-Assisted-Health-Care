"""Invite nurses and add patients on a care-plan server. Needs the admin token in CARE_PLAN_ADMIN_TOKEN.

    python manage.py invite-nurse --server URL --email nurse@example.org --name "Nurse Lee" --unit "Burn Unit"
    python manage.py add-nurse   --server URL --email nurse@example.org --name "Nurse Lee" --unit "Burn Unit"
    python manage.py add-patient --server URL --name "Aisha Rahman" --note "Week 1 at home" --nurse nurse@example.org --plan plan.json

invite-nurse prints a one-time code; the nurse types it in the app (Nurse sign in, "I have an invite") and sets their
own password. For an existing email it sets a new password. add-nurse sets the password here instead: it is asked for,
never passed on the command line. Use made-up patients only: this server is not set up
for real patient data.
"""
import argparse
import getpass
import json
import os
import sys
import urllib.error
import urllib.request
from pathlib import Path


def post(server, path, payload):
    token = os.environ.get("CARE_PLAN_ADMIN_TOKEN", "").strip()
    if not token:
        sys.exit("Set CARE_PLAN_ADMIN_TOKEN first.")
    request = urllib.request.Request(server.rstrip("/") + path, data=json.dumps(payload).encode(), method="POST",
                                     headers={"Content-Type": "application/json", "Authorization": "Bearer " + token})
    try:
        with urllib.request.urlopen(request, timeout=90) as response:
            return json.loads(response.read())
    except urllib.error.HTTPError as exc:
        sys.exit(f"Server error {exc.code}: {exc.read().decode()}")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    invite = commands.add_parser("invite-nurse", help="make a one-time code with which a nurse sets their own password")
    nurse = commands.add_parser("add-nurse", help="add a nurse, or set a new password for an existing email")
    patient = commands.add_parser("add-patient", help="add a patient with a first care plan")
    for command in (invite, nurse, patient):
        command.add_argument("--server", default="http://localhost:8770")
        command.add_argument("--name", required=True)
    for command in (invite, nurse):
        command.add_argument("--email", required=True)
        command.add_argument("--unit", default="")
    patient.add_argument("--note", default="", help='for example "Discharged Oct 6"')
    patient.add_argument("--nurse", action="append", required=True, help="nurse email; repeat for several")
    patient.add_argument("--plan", required=True, help="action_requirements_v1 JSON file")
    args = parser.parse_args()
    if args.command == "invite-nurse":
        made = post(args.server, "/api/admin/nurse-invites", {"email": args.email, "name": args.name, "unit": args.unit})
        print(f"Invite code for {made['email']}: {made['code']}  (works once, for {made['expires_in'] // 86400} days)")
    elif args.command == "add-nurse":
        password = getpass.getpass("Password (10+ characters): ")
        if password != getpass.getpass("Again: "):
            sys.exit("The passwords differ.")
        print(post(args.server, "/api/admin/nurses", {"email": args.email, "name": args.name, "unit": args.unit, "password": password}))
    else:
        plan = json.loads(Path(args.plan).read_text(encoding="utf-8"))
        print(post(args.server, "/api/admin/patients", {"name": args.name, "note": args.note, "nurse_emails": args.nurse, "plan": plan}))


if __name__ == "__main__":
    main()
