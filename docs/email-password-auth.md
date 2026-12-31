# Email/password authentication (MVP)

The MVP uses the existing `Teachers` row as the account and teacher profile. The stable `Teacher.Id` remains the identity used by lessons and the Web/API HMAC assertion. New accounts require a valid email and password; the email is normalized to lowercase and checked case-insensitively. Existing legacy teacher rows and lessons are preserved, but no email or password is fabricated for them. The already-present OTP migration deactivated rows without a phone number; this email/password change does not reactivate them or migrate ownership. Legacy account recovery/activation needs an explicit verified-email or support process before those rows can sign in.

Password hashes use ASP.NET Core Identity's `PasswordHasher<Teacher>`. Registration requires a password of 10–128 characters containing at least one letter and one digit; login deliberately does not re-apply the registration rules, so existing passwords remain valid at login. Cookies are HTTP-only, secure, same-site strict, and limited to 14 days. Login and registration are rate limited and require an antiforgery request token. The server-side API bridge continues deriving `teacher_id` only from the authenticated cookie and signs its short-lived HMAC assertion; callers cannot choose another teacher ID.

No migration is needed for the email/password change: the existing `PasswordAuthentication` migration already added nullable `Email` and `PasswordHash` columns and a unique email index without deleting Teachers or lessons. At startup normal EF migrations are applied. Phone OTP login (below) needs no migration either — its schema shipped with the earlier `PhoneOtpAuthentication` migration — but it does need an SMS provider key (`SmsIr:ApiKey` + `SmsIr:TemplateId` or Kavenegar) and `Auth:OtpHashSecret` before it can send codes.

Automatic demo teacher/lesson seeding is disabled in both hosts so new development installations do not share a default account. Existing demo data is not deleted.

## Run locally

Set the Web/API bridge secret through User Secrets (never commit it):

```powershell
dotnet user-secrets set "InternalAssertion:Secret" "<long-random-secret>" --project src/AI.TeachingAssistant.Web/AI.TeachingAssistant.Web.csproj
$env:ASPNETCORE_ENVIRONMENT = "Development"
dotnet run --project src/AI.TeachingAssistant.Web/AI.TeachingAssistant.Web.csproj --urls http://localhost:5000
```

Visit `/account/register` to create an email account. It signs in on success. `/account/login` accepts that email/password; the header includes sign out. `/account` redirects to email login. Automatic password reset remains disabled until a secure delivery flow is designed.

## Phone OTP login (implemented)

Registration/login by phone number is active: `POST /api/account/phone/request-code` sends an OTP and `POST /api/account/phone/verify-code` verifies it, creates/loads the phone account and issues the same auth cookie as password login (`SignInAsync`). The UI is `/account/phone-login` (two steps: phone → code), linked prominently from `/account/login` and `/account/register`. An unknown phone auto-registers a Teacher with placeholder profile data; a phone already bound to an active account signs into that account.

Provider selection (`Auth:OtpProvider`): `melipayamak` (default) uses `MelipayamakOtpSender` → `POST https://api.payamak-panel.com/post/send.asmx/SendByBaseNumber` (shared service line, pattern mode — the method the Melipayamak console exposes as "ارسال از خط خدماتی با الگو") with JSON body `{username, password, text:[code], to, bodyId}`, success = `ReturnValue` is a recId of more than 15 digits (documented success criterion; every documented error code is smaller and rejected) (official contract: https://www.melipayamak.com/api/sendbybasenumber/), mobile in `0912…` form (leading zero). `bodyId` is the approved pattern code created in the panel under «ابزار ویژه → وب‌سرویس خدماتی»; `password` must be the panel **API Key** (error `-110` otherwise) and the caller IP may need to be allowlisted (error `-109`). Config: `Melipayamak:Username` + `Melipayamak:Password` + `Melipayamak:BodyId` (env overrides `MELIPAYAMAK_USERNAME`, `MELIPAYAMAK_PASSWORD`, `MELIPAYAMAK_BODY_ID`); `smsir` keeps the retained `SmsIrOtpSender` and `kavenegar` keeps `KavenegarOtpSender`; any other value fails startup. Secrets come only from env/user-secrets. In Development on localhost, `DevelopmentAuth:UseFakeOtpSender=true` registers `DevelopmentFakeOtpSender`; the **request-code** response then includes the fake code as `devCode` (never outside Development and never on a non-localhost host). Missing configuration fails the request with a Persian 503, not startup.

The service enforces: 6-digit HMAC-hashed codes (5 min), 60 s resend cooldown, 5 codes/hour/phone, 20/hour/IP-hash, 5 wrong attempts per challenge. A new request supersedes any previous unconsumed challenge (the one-unconsumed-challenge unique index makes resend/expiry safe). Still deferred: verified phone↔email account linking — a phone account and an email account for the same person remain separate rows; and a dedicated security review (SIM swap, OTP economics) before production enablement.

Historical note: the earlier "do not reintroduce SMS.ir" guidance was superseded by a project decision to try SMS.ir; when SMS.ir and Kavenegar proved unusable for this account, the default moved to Melipayamak (`Auth:OtpProvider=melipayamak`). The `smsir` and `kavenegar` adapters remain available behind `Auth:OtpProvider=smsir` / `Auth:OtpProvider=kavenegar`.
