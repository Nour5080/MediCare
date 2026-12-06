# Google sign-in setup

Patients can create an account, or sign in, with **Continue with Google**. The button appears on the sign-in and
registration pages only when both Google keys are configured. Without them the site works exactly as before.

## How it behaves

- **New patient:** chooses a Google account, then sees "Finish your account". The name comes from Google and can be
  edited, the email is shown read-only, and the patient enters an Egyptian mobile number. The account is created
  with the email already confirmed, so there is no 6-digit code step and no password.
- **Returning patient:** signed in straight away, unless the account is deactivated.
- **Gmail address already used by a patient account with a confirmed email:** Google is linked to that account and
  the patient is signed in.
- **Email used by an unconfirmed account, by a doctor, receptionist or admin, or by a patient account whose address
  is not Gmail:** refused with "An account already uses this email. Sign in with your mobile number." Only Gmail
  addresses are linked automatically, because for other domains Google cannot vouch that the Google account's
  owner still holds the address.
- **Mobile number already has an account** (for example one made by Reception): refused with "This number already
  has an account. Sign in with it." Accounts are never linked by phone number, because anyone can type someone
  else's number.
- A patient who signed up with Google has no password. To sign in with the mobile number too, they open **Change
  password** (or **Forgot your password?** on the sign-in page) and get an emailed link to set one.
- **Cancel on Google's screen**, or an expired sign-in attempt: back to the sign-in page with "Google sign-in didn't
  finish. Try again."

## 1. Create the Google OAuth client

1. Open [Google Cloud Console](https://console.cloud.google.com/) and create or pick a project.
2. **APIs & Services → OAuth consent screen**: user type **External**, app name **MediCare**, a support email, and
   the scopes `openid`, `email` and `profile`. Publish the app (or add test users while it is in testing).
3. **APIs & Services → Credentials → Create credentials → OAuth client ID**, application type **Web application**.
4. Under **Authorized redirect URIs** add:
   - `https://localhost:7090/signin-google` (local, from `MediCare.Web/Properties/launchSettings.json`)
   - `https://medicare58.runasp.net/signin-google` (production)
5. Copy the **Client ID** and **Client secret**.

## 2. Local development

Keep the keys in user-secrets, never in `appsettings*.json`:

```powershell
dotnet user-secrets set "Authentication:Google:ClientId" "<client id>" --project MediCare.Web
```

```powershell
dotnet user-secrets set "Authentication:Google:ClientSecret" "<client secret>" --project MediCare.Web
```

Run the app with the `https` profile and open `https://localhost:7090/Account/Login`.

The integration tests always turn Google off, so setting these secrets does not change test results.

## 3. Production (MonsterASP)

Server settings live in `appsettings.Production.json` in the site's `wwwroot`. Add a block next to the existing
`"Email"` block:

```json
"Authentication": {
  "Google": {
    "ClientId": "<client id>",
    "ClientSecret": "<client secret>"
  }
}
```

Check the commas and braces: a broken JSON file stops the site at startup (HTTP 500.30, visible under
**Logs → Event logs** in the panel).

No database change is needed: Google logins are stored in the existing `AspNetUserLogins` table.

## 4. Check it on the live site

Click **Continue with Google** and look at the address Google opens. It must contain
`redirect_uri=https%3A%2F%2Fmedicare58.runasp.net%2Fsignin-google`. If it shows `http` instead of `https`, Google
answers `redirect_uri_mismatch`. In that case the app needs forwarded-headers handling before Google sign-in works
in production.
