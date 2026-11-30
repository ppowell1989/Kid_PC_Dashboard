# Sign-in codes from email

Steam, Battle.net, Epic and Microsoft email a code when a kid signs in on a new PC. The hub reads those emails
and puts the code on the parent dashboard's Home page the moment it arrives, so nobody has to hunt through an inbox.

There are two ways in, and a family can use both:

- **Each kid's own Gmail, with Google sign-in** (`hub/app/gmailapi.py`). For supervised (Family Link) kid
  accounts, which can't make app passwords, use IMAP or forward mail.
- **A parent mailbox over IMAP** (`hub/app/mailcodes.py`), for accounts that send to a parent address such as
  dad+adam@gmail.com.

## Each kid's own Gmail (Google sign-in)

Google only lets verified apps read Gmail for the public, so each family makes its own free Google "client".
One time, about 5 minutes, signed in to any of your Google accounts (the family manager account is a good one):

1. Open console.cloud.google.com, make a new project called "Kids PC hub".
2. APIs & Services > Library: search **Gmail API** and press Enable.
3. Google Auth Platform (or OAuth consent screen) > Get started: app name "Kids PC hub", your email as support
   and contact email, Audience **External**. Create.
4. Audience: press **Publish app** so it is "In production". Without this, Google ends the sign-in every 7 days.
   You don't need Google's verification: the app stays "unverified", which only means a warning screen on
   sign-in and a limit of 100 accounts.
5. Data access > Add or remove scopes: tick `.../auth/gmail.readonly` ("Read all your email"). Save.
6. Clients > Create client: type **Desktop app**, any name. Create, then **Download JSON**.
7. Dashboard > Connections > Sign-in codes from email: paste the JSON (or the Client ID and secret) and press
   Save client.
8. Press **Connect** next to a kid. A Google tab opens: sign in as the kid, press Advanced / Continue past
   "Google hasn't verified this app", tick "Read your email", Continue. The tab ends on a page that can't load
   (http://localhost/...). Copy that whole address, paste it on the dashboard, press Connect.

The hub keeps only Google's refresh token for the kid (kv `gmail`), never a password. Disconnect forgets it and
asks Google to cancel it. It reads the last two days of his inbox, every 30 seconds.

Not yet proven: whether Family Link lets an under-13 account allow an unverified app. If Google says access is
blocked, look in Family Link (the kid > Controls > Third-party apps / Apps with account access) for a setting
to allow it, or use a parent mailbox instead.

## A parent mailbox (IMAP)

1. Make an app password for the mailbox the kids' accounts send to.
   Gmail: myaccount.google.com/apppasswords (needs 2-Step Verification). iCloud and Yahoo have app passwords too.
   Outlook and Hotmail no longer allow this.
2. Dashboard > Connections > **Sign-in codes from email**: type the address and the app password, press Link mailbox.
3. Check each kid's address. For dad@gmail.com the hub suggests dad+adam@gmail.com and dad+barrett@gmail.com.
   Use whatever address each kid's game accounts actually use (several are fine, comma separated).

## What the hub reads and keeps

- Kid Gmail: his inbox, read-only (Gmail API `gmail.readonly`).
- Parent mailbox: only mail sent **to the kids' addresses** (Gmail's own search on Gmail, IMAP TO/CC search elsewhere).
  Nothing else in the mailbox is fetched, so linking a parent's own Gmail is fine.
- The mailbox is opened read-only: nothing is marked read, moved or deleted.
- Kept on the hub (`mail` table): sender, subject, the code it found and the plain text, for the
  "Account emails and sign-in codes" history window (14 days by default, Settings > History).
- The app password is kept in the hub database (kv `mailcodes`). Unlink forgets it.

## Who sees the codes

Parents only. A code can also reset a password, and the kids are under 13, so nothing appears on a kid's PC
unless a parent presses **Send to PC** on a code (it arrives as an ordinary parent message).

## How it works

`hub/app/mailcodes.py`: checks every 30 s in the background, and again when a parent has the dashboard open
(at most every 15 s). Codes are found by looking just after words like "code" or "verify" for a 4 to 8
character token (Battle.net `RJ6VBV`, Steam Guard `F7K2Q`, Epic 6 digits, Microsoft 7 digits).
Fresh codes (15 minutes, not dismissed with Done) show on Home. API: `/api/parent/mail*`.
