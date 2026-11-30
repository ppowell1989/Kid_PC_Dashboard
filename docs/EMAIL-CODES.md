# Sign-in codes from email

Steam, Battle.net, Epic and Microsoft email a code when a kid signs in on a new PC. The hub reads those emails
and puts the code on the parent dashboard's Home page the moment it arrives, so nobody has to hunt through an inbox.

## Set it up (once)

1. Make an app password for the mailbox the kids' accounts send to.
   Gmail: myaccount.google.com/apppasswords (needs 2-Step Verification). iCloud and Yahoo have app passwords too.
   Outlook and Hotmail no longer allow this.
2. Dashboard > Connections > **Sign-in codes from email**: type the address and the app password, press Link mailbox.
3. Check each kid's address. For dad@gmail.com the hub suggests dad+adam@gmail.com and dad+barrett@gmail.com.
   Use whatever address each kid's game accounts actually use (several are fine, comma separated).

## What the hub reads and keeps

- Only mail sent **to the kids' addresses** (Gmail's own search on Gmail, IMAP TO/CC search elsewhere).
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
