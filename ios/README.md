# GameBoundaries for parents (iPhone and iPad)

The parent dashboard from the hub, in an app, plus what only an app can do:

- **Alerts on the lock screen** the moment a kid asks for more time, a game or a website, a picture is held for you,
  a game or Windows tool is blocked, or a PC crashes or runs hot. Each phone picks what it hears about on the
  dashboard's Settings, Phone alerts page.
- **Yes / No right on the alert** for time and website requests (press and hold the alert).
- **The icon's number** is what's waiting for you (requests, held pictures, group chat asks).
- It finds the hub at home, and at an outside address too if you add one.

Alerts go from the hub straight to Apple's push service, signed with your own push key. No other server is involved,
and an alert carries only its one line; everything else stays on the hub.

## One-time setup (Apple developer account)

1. **App Store Connect API key** (lets GitHub sign and upload builds): appstoreconnect.apple.com, Users and Access,
   Integrations, App Store Connect API, Team Keys, +. Name "GitHub builds", Access **Admin**. Download the .p8 (only
   once), note the Key ID and the Issuer ID shown above the list.
2. In this GitHub repo, Settings, Secrets and variables, Actions, New repository secret: `ASC_KEY_P8`, the whole
   .p8 file's text. The Key ID, Issuer ID and Team ID are not secret and sit in the workflow file (override them with
   `ASC_KEY_ID` / `ASC_ISSUER_ID` secrets or an `APPLE_TEAM_ID` variable for another account).
3. Run the **iphone-app** workflow (Actions, iphone-app, Run workflow). It registers the bundle ID with push turned on.
   The first time it stops before TestFlight and says so: create the app once in App Store Connect (Apps, +, New App,
   iOS, any free name, that bundle ID, SKU `kidspc-parent`) and run it again. From then on every merge to main that
   touches `ios/` sends a new build to TestFlight.
4. **Push key** (lets the hub send alerts): developer.apple.com, Certificates, IDs & Profiles, Keys, +. Tick
   Apple Push Notifications service, register, download the AuthKey_….p8. On the hub dashboard, Settings,
   Phone alerts: pick that file, enter the Team ID, Save key.
5. Install **TestFlight** on each parent's phone. In App Store Connect, the app, TestFlight, add each parent as an
   internal tester (they must be users on the team: Users and Access, +). Install GameBoundaries from TestFlight, enter the
   hub's address, sign in. Allow notifications. The phone appears under Phone alerts by itself; press
   **Send a test alert**.

## Building on a Mac yourself

`brew install xcodegen && cd ios && xcodegen generate && open KidsPCParent.xcodeproj`, pick your team under Signing,
run on your phone. Builds run from Xcode use Apple's sandbox push service; the hub keeps track of which is which.

## Away from home

Alerts arrive anywhere. Opening one, or Yes / No, needs the app to reach the hub: on the home Wi-Fi that just works;
away from home the app uses the hub's outside address, which it learns from the hub after the first sign-in at home
(`/api/parent/remote`). Sign in once more at the outside address: its sign-in cookie is separate.
