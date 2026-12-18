"""Before an iPhone build is signed: makes sure the app's bundle ID exists on the Apple developer account with push
turned on, and says whether the app record exists in App Store Connect (TestFlight needs it).

Reads ASC_KEY_ID, ASC_ISSUER_ID, ASC_KEY_P8 and BUNDLE_ID from the environment; writes app_exists=true/false to
$GITHUB_OUTPUT. Uses the App Store Connect API (developer.apple.com/documentation/appstoreconnectapi)."""
import json
import os
import sys
import time
import urllib.error
import urllib.request

import jwt

API = "https://api.appstoreconnect.apple.com/v1"


def token() -> str:
    now = int(time.time())
    return jwt.encode({"iss": os.environ["ASC_ISSUER_ID"], "iat": now, "exp": now + 900, "aud": "appstoreconnect-v1"},
                      os.environ["ASC_KEY_P8"], algorithm="ES256", headers={"kid": os.environ["ASC_KEY_ID"], "typ": "JWT"})


def call(method: str, path: str, body: dict | None = None) -> dict:
    req = urllib.request.Request(API + path, method=method, data=json.dumps(body).encode() if body else None,
                                 headers={"Authorization": f"Bearer {token()}", "Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(req, timeout=30) as r:
            return json.loads(r.read() or b"{}")
    except urllib.error.HTTPError as e:
        detail = e.read().decode(errors="replace")
        print(f"::error::App Store Connect said {e.code} to {method} {path}: {detail[:500]}")
        if e.code in (401, 403):
            print("::error::Check the ASC_KEY_ID / ASC_ISSUER_ID / ASC_KEY_P8 secrets, and that the key's role is Admin.")
        sys.exit(1)


def main() -> None:
    bundle = os.environ["BUNDLE_ID"]
    found = call("GET", f"/bundleIds?filter[identifier]={bundle}&include=bundleIdCapabilities")
    rows = [r for r in found.get("data", []) if r["attributes"]["identifier"] == bundle]
    if rows:
        bid = rows[0]["id"]
        caps = {c["attributes"]["capabilityType"] for c in found.get("included", []) if c["type"] == "bundleIdCapabilities"}
    else:
        bid = call("POST", "/bundleIds", {"data": {"type": "bundleIds", "attributes":
                   {"identifier": bundle, "name": "Kids PC Parent", "platform": "IOS"}}})["data"]["id"]
        caps = set()
        print(f"Registered the bundle ID {bundle}.")
    if "PUSH_NOTIFICATIONS" not in caps:
        call("POST", "/bundleIdCapabilities", {"data": {"type": "bundleIdCapabilities",
             "attributes": {"capabilityType": "PUSH_NOTIFICATIONS"},
             "relationships": {"bundleId": {"data": {"type": "bundleIds", "id": bid}}}}})
        print("Turned on Push Notifications for it.")
    apps = call("GET", f"/apps?filter[bundleId]={bundle}").get("data", [])
    exists = bool(apps)
    if not exists:
        print(f"::warning::No app in App Store Connect for {bundle} yet, so this build is signed but not sent to TestFlight. "
              f"Create it once: appstoreconnect.apple.com, Apps, +, New App, iOS, name 'Kids PC Parent' (any free name), "
              f"bundle ID {bundle}, SKU kidspc-parent. Then run this workflow again.")
    with open(os.environ.get("GITHUB_OUTPUT", os.devnull), "a") as f:
        f.write(f"app_exists={'true' if exists else 'false'}\n")


if __name__ == "__main__":
    main()
