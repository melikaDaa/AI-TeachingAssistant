# Deployment and production-readiness notes

## Current deployment shape

The root `Dockerfile` publishes `src/AI.TeachingAssistant.Web/AI.TeachingAssistant.Web.csproj`. This is the production host: it serves the Blazor UI and API controllers in one process. It listens on container port 80 and is configured for `Production`.

The Docker build copies the complete source before `dotnet restore`/`dotnet publish`. The .NET 10 Web SDK only includes framework static web assets (such as `_framework/blazor.web.js`) in the published endpoints manifest when the Razor/static source is present during restore; restoring a csproj-only tree omits them, so SSR pages render while Blazor Server interactivity fails with 404s. The build asserts that the published manifest contains the `_framework/blazor.web.js` route.

## Access control

The app now has email/password authentication (cookie-based; see `docs/email-password-auth.md`). Every lesson/profile operation is scoped to the signed-in teacher through the server-side Web→API bridge. Remaining limitations: there is no account recovery flow yet, image reads (`/api/images/{file}`) are anonymous, and the login is MVP-level — do not treat it as a hardening boundary for sensitive data. Restrict ingress appropriately until multi-user hardening is designed. Email verification and passwordless Magic Link are not implemented; do not assume a supplied email address is verified.

## Demo-data initialization

EF migrations run at startup and can change the schema of the configured database. The current `DatabaseInitializer` does not insert demo records, and the reviewed startup code does not consume `DemoData:Seed`. Existing records are not deleted by this initializer.

## Platform-neutral deployment checklist (Coolify is the current candidate)

Deployment to a durable host has **not** been performed. The Render Free staging service exists only for disposable smoke testing (see the Render section); there is no VPS, persistent disk, or Coolify instance configured for this project. Verify the current Git revision at deployment time and do not treat the Render Free service as durable availability.

### Current handoff / next session

- User wants to publish Madreseyar for Iranian end-users and initially prefers a zero-cost start. No VPS or Coolify instance is available yet; only the disposable Render Free staging service has been created. Do not create additional resources on the user's behalf without the required access and explicit confirmation.
- Coolify self-hosted software is free but requires the user to provide and operate a server; there is no confirmed free VPS. Render Free is not suitable for durable use with the current local SQLite and generated-image storage: its service can spin down and its local filesystem is ephemeral; only consider it for a disposable demo with no important data. Render eligibility/terms for an operator in Iran were flagged as a concern in the prior review; re-check current official terms before signup. Do not present any provider as legally/operationally approved for Iran without verification.
- The deployment-readiness changes were reviewed and validated locally (build/test); this is not Docker-build or live-host evidence. Do not deploy `HEAD` without verifying its exact revision and configured runtime settings.
- Web production now requires at least one trusted ingress proxy configured through `ForwardedHeaders__KnownProxies` (comma-separated literal IP addresses) and/or `ForwardedHeaders__KnownNetworks` (comma-separated CIDR ranges such as `10.200.0.0/16`). Prefix lengths are validated for IPv4 (1–32) and IPv6 (1–128); `/0` and invalid entries fail startup. The framework's default loopback trusted proxies are cleared so only configured peers are trusted. `ForwardLimit=1`, only X-Forwarded-For/Proto are enabled, and the middleware is before HTTPS/auth/rate-limit checks. Determine the actual immediate proxy IP/CIDR seen by the app; do not guess or trust arbitrary forwarded headers. `ForwardLimit=1` resolves only one hop: if a CDN or another proxy (for example Cloudflare) sits in front of the immediate Render ingress, the anonymous rate-limit partition key sees that edge address rather than the client. Verify the real chain and resolved client IP before increasing `ForwardLimit`, and allowlist any added proxy ranges. Untrusted forwarded headers are ignored; requests from an untrusted peer or without a forwarded HTTPS scheme are logged as a throttled warning (at most once per minute). Automated coverage in `WebPipelineTests` verifies trusted literal IP, trusted CIDR, untrusted rejection + throttled warning log, trusted-proxy missing-proto warning, Production startup validation, auth/general rate-limit responses, and API `no-store`; these tests are not live-ingress evidence.
- Before staging: freeze/review/commit the exact deployment candidate; acquire a host; configure a private staging domain/TLS and one instance; mount persistent writable storage at `/app/data`; set `InternalAssertion__Secret`, `AI_PROVIDER=xkiro`, AI key, and trusted proxy IP via runtime secrets/config; backup or use a disposable database; test startup migrations against a fresh DB and a copy of prior schema; verify backup/restore of both SQLite and generated images.
- Staging smoke gate: public HTTPS liveness; signup/login/logout and Secure cookies through real ingress; profile/lesson requests through HMAC bridge; create lesson and optionally generate only with explicit approval for xKiro cost; refresh/reopen; restart/redeploy and confirm DB/images persist; inspect restricted logs for failures/secrets. `/health/live` is liveness only. Keep access restricted until this passes.
- Production limitations to explicitly accept or address: no email verification or password recovery (Magic Link was discussed for a future separate session; no implementation started), anonymous image URL access, SQLite single-host/single-instance, startup-applied migrations, no proven live backup policy, and one migration whose `Down` throws. Do not mix the future Magic Link work into deployment unless the user changes scope.

Coolify and Render are different hosting models: Coolify self-hosted is free deployment-management software but requires the operator to provide and maintain a server; it does not include a free VPS. Coolify Cloud has a separate platform fee and still requires the application server. Render provides managed application hosting, but its current Free web-service tier sleeps after inactivity and uses ephemeral local storage; SQLite databases and generated image files on the container filesystem can be lost on sleep/restart/redeploy, and persistent disks are not available to Free web services. Render Free is therefore unsuitable for this app's current persistent SQLite/image setup and should only be considered for a disposable demo with no important data. Verify each provider's current terms, eligibility and availability from the operator's location before signup; access by Iranian end-users and account eligibility for an operator in Iran are separate questions.

No always-free, production-suitable host with persistent local storage, always-on service, and confirmed eligibility/access for this scenario has been verified. Do not equate "free platform software" or trial credits with free, durable production hosting.

## Platform configuration checklist

The Dockerfile defaults expect all of the following to be checked in the hosting platform dashboard; the Dockerfile's `mkdir` does **not** make data persistent by itself:

1. Attach a persistent disk/volume and mount it at exactly `/app/data` (Coolify or another host; configure this in the platform dashboard).
2. Confirm the mounted directory is writable by the container's non-root `app` user (UID/permissions must allow SQLite files, SQLite WAL/SHM files, and generated image creation).
3. Verify the disk contents survive both an application restart and a new deployment/replacement container. Keep one application instance; SQLite is not configured for concurrent replicas or network filesystems.
4. Set `ConnectionStrings__Default=Data Source=/app/data/madreseai.db` in the dashboard (or rely on the image default `SQLITE_PATH=/app/data/madreseai.db`; a set `ConnectionStrings__Default` always wins) and keep `AI_IMAGE_STORAGE_ROOT=/app/data/generated-images`, or set equivalent paths on the same mounted disk. Existing image URLs (`/api/images/{file}`) remain unchanged. On hosts that mount the disk elsewhere (for example Bavrik mounts `/data`), point `ConnectionStrings__Default` at that mount — the startup log prints the effective file (`SQLite database file: …`) so a mis-pointed path is visible immediately.
5. Set `InternalAssertion__Secret` to a long random value (dashboard secret/environment). This is the shared HMAC secret of the in-process Web→API bridge; if it is missing, login still works but every UI data call (profile, lessons, generation) fails with 401/500. `InternalApi__BaseUrl` is not needed: it defaults to the container's own loopback port 80.
6. Configure the platform's target/container port as `80` and expose the app only on the intended public route (the app now has email/password authentication, but treat it as an MVP-level login, not a hardening boundary).
7. Set `ASPNETCORE_ENVIRONMENT=Production`. Do not rely on `DemoData__Seed` for this revision; no seed behavior is implemented in the reviewed initializer.
8. Configure the trusted ingress proxy through `ForwardedHeaders__KnownProxies` (comma-separated exact proxy IP address(es)) and/or `ForwardedHeaders__KnownNetworks` (comma-separated CIDR ranges). The Web host trusts `X-Forwarded-For` and `X-Forwarded-Proto` only from these addresses/networks, with a forwarding limit of one. Production startup fails if both are empty or contain an invalid entry. Do not guess the address/range or trust arbitrary forwarded headers; verify Coolify's actual proxy source address and ensure the app port is not directly exposed.

## Deploy with Coolify (self-hosted)

Coolify is a deployment control plane, not the application host. The self-hosted software is free, but a separate Linux server/VPS, persistent storage, backups, and maintenance are required. These steps assume Coolify is already installed on a server you control; none of them imply that a server or Coolify project has been created.

1. In Coolify, create a project/environment and add the Git repository containing this project. Select branch `audit/pre-release` only after confirming the exact reviewed commit and deliberately including the intended local changes. Use repository root as the Base Directory/build context and the repository's root `Dockerfile` as the Dockerfile location.
2. Set exposed/container port to `80` (the Dockerfile sets `ASPNETCORE_URLS=http://+:80` and `EXPOSE 80`). Attach a domain in Coolify and enable its HTTPS certificate/proxy. Do not expose/bypass the app port directly to the public internet.
3. Add one persistent Docker volume (or a host directory) with destination `/app/data`. Ensure the non-root runtime user `app` can write to it. This stores `/app/data/madreseai.db` and `/app/data/generated-images`; verify both survive a full container replacement. Keep a single app instance.
4. Add runtime environment/secrets (not Docker build args): `ASPNETCORE_ENVIRONMENT=Production`, `AI_PROVIDER=xkiro`, `AI_API_KEY` (or `XKIRO_API_KEY`), a long random `InternalAssertion__Secret`, and trusted-proxy configuration (`ForwardedHeaders__KnownProxies` and/or `ForwardedHeaders__KnownNetworks`) covering the exact immediate Coolify proxy as observed by the app. Optionally configure `AI_MODEL`, `AI_FALLBACK_MODEL`, image settings and `ConnectionStrings__Default` only if needed. The default DB path is set in the Dockerfile via `SQLITE_PATH` (any dashboard-set `ConnectionStrings__Default` overrides it) and images via `AI_IMAGE_STORAGE_ROOT`.
5. `KnownProxies` accepts comma-separated literal IPs; `KnownNetworks` accepts comma-separated CIDR ranges with prefix 1–32 (IPv4) or 1–128 (IPv6), for example `10.200.0.0/16`; `/0` is rejected. Hostnames are not accepted. The middleware trusts one hop and only `X-Forwarded-For`/`X-Forwarded-Proto`, and clears the framework's default loopback trust entries. Confirm Coolify sends `X-Forwarded-Proto: https` and that its actual source IP matches the allowlist. Do not guess this; if it is unknown, use a private staging route to determine it before production.
6. Migrations execute during app startup. Use a disposable staging volume/database first; test fresh initialization and upgrade of a copy of the prior DB. Back up SQLite and generated images together and test restore before any real user data.
7. Configure external/platform liveness monitoring for `/health/live`; it checks process liveness only. Coolify HTTP health checks may require `curl`/`wget` inside the image, which the current runtime image does not guarantee. Do not enable a command-based check until its tool exists in the image, and do not mistake liveness for readiness.
8. Run the staging smoke flow in this document through the public HTTPS domain before opening the service to users. Verify signup/login/logout, secure cookies, HMAC-backed profile/lesson calls, AI only with approval for possible provider charges, and data/image persistence after redeploy.

## Deploy with Render

Render is managed application hosting (different from Coolify, which manages a server you provide). Render can build a custom Dockerfile. Its web-service documentation gives `PORT=10000` as the default and says it can be configured; it may detect another listening port, but this must be confirmed in the actual service. The **current Dockerfile binds to port 80** using `ASPNETCORE_URLS=http://+:80` and does not consume `PORT`. Setting Render's `PORT` alone therefore does not change the app listener. The current disposable Render staging service overrides `ASPNETCORE_URLS=http://+:10000` so the listener, Render's default `PORT`, and `ResolveInternalApiBaseUrl` all agree on port 10000. Before using Render again, explicitly make the platform's target port and container listener agree. Render terminates public TLS and forwards HTTP to the container, so the trusted-proxy requirement below must also be solved. Live smoke testing on Render Free confirmed that SQLite data resets on redeploy and that the ingress/health-check source IPs vary, so an exact proxy allowlist is not proven stable; no real xKiro generation was exercised.

### Render Free — disposable demo only

Render documents that Free web services spin down after 15 minutes without inbound traffic and have an ephemeral filesystem. Local SQLite and generated images can be lost on spin-down, restart, or redeploy; Free web services cannot attach persistent disks. The plan is explicitly not intended for production applications. Use it only for a disposable demo with no important accounts, lessons, images, or expectation of uninterrupted availability. Do not import production data or promise users persistence.

### Render paid service — only after compatibility and eligibility checks

1. Verify Render's current terms, account eligibility from the operator's location, region availability and billing before creating a service. This document does not certify legal eligibility or reliable network access for an operator or end-users in Iran.
2. Create a Web Service from the Git repository; choose Docker as the runtime, repository root as context, root `Dockerfile`, and the reviewed branch/commit. Configure the service's public domain/TLS.
3. Choose paid compute and attach a paid persistent disk mounted at `/app/data`. The disk must support SQLite's local file/WAL behavior, be writable by `app`, and persist SQLite plus images. Keep one instance and set backup/restore for both DB and image directory.
4. Resolve the port mismatch before launch: either configure Render's expected service port to 80 if the current dashboard supports it, or change the Dockerfile/app to bind to the configured `$PORT` (default commonly 10000). Confirm `ResolveInternalApiBaseUrl` derives the same address/port; its current implementation reads `urls` configuration and otherwise falls back to localhost:5000, so explicitly test what ASP.NET Core exposes when `ASPNETCORE_URLS` is set. Do not rely on setting `PORT` alone. Build and test that exact candidate before deployment.
5. Production Web startup requires `ForwardedHeaders__KnownProxies` and/or `ForwardedHeaders__KnownNetworks`; determine whether Render's ingress source IP(s)/range(s) are stable and safe to allowlist. The current disposable staging service configures rendered known proxies observed in logs, but the ingress/health-check source IPs have varied; no Render-specific stable range has been proven. If a trustworthy fixed peer can't be established, do not disable proxy trust restrictions or deploy production auth behind that ingress; stop and design a safe supported trust configuration. Do not work around this by setting Development in a public deployment. Untrusted forwarded headers are ignored and produce a throttled warning log so misconfiguration is diagnosable. Also verify which address anonymous requests resolve to after one forwarded hop: if an upstream CDN/proxy fronts the Render ingress, the client-facing partition key may be shared until that chain is explicitly configured.
6. Set the same runtime secrets/provider values as in the Coolify steps: Production, xKiro provider/key, `InternalAssertion__Secret`, and correctly verified proxy configuration. Never put credentials in Dockerfile, source, build arguments, or frontend config.
7. Test startup migrations on a fresh staging DB and previous-version DB copy, then perform the same HTTPS auth, HMAC bridge, AI-approved generation, restart/redeploy persistence and log/secrets smoke checks. `/health/live` remains liveness only.

Render Free restrictions, prices, terms, and platform behavior can change; re-check the official current docs before choosing a plan. Current reviewed references: [Render Free services](https://render.com/docs/free), [Render Web Services](https://render.com/docs/web-services), [Render pricing](https://render.com/pricing), [Coolify Dockerfile deployment](https://coolify.io/docs/applications/builds/dockerfile), and [Coolify persistent storage](https://coolify.io/docs/core/persistent-storage/storage-mounts/overview).

The database and image paths are configurable through `ConnectionStrings__Default` (with `SQLITE_PATH` and path-form `DATABASE_URL` as lower-precedence fallbacks) and `AI_IMAGE_STORAGE_ROOT`. The Docker defaults point to `/app/data`; outside Docker the existing development defaults remain local to the app.

## AI environment configuration

The application reads these environment variables (exact names are significant):

- Production requires `AI_PROVIDER=xkiro`; other providers are rejected at startup.
- `AI_API_KEY` or `XKIRO_API_KEY` for the text-provider secret. Keep it only in the platform's secret/environment settings.
- Optional text settings: `AI_BASE_URL`, `AI_MODEL` (appsettings default: `qwen/qwen3.8-max:free`), `AI_FALLBACK_MODEL` (appsettings default: `qwen/qwen3.5-plus:free`). Environment variables override appsettings. Production startup requires `AI_PROVIDER=xkiro` and `AI_API_KEY` (or `XKIRO_API_KEY`); there is no production Mock fallback. Confirm model availability and account access in the current xKiro catalog.
- Image generation is a separate asynchronous image API, configured with `AI_IMAGE_PROVIDER=xkiro` (currently enabled in appsettings), `AI_IMAGE_API_KEY` (falls back to the resolved text key), `AI_IMAGE_BASE_URL`, `AI_IMAGE_MODEL` (current appsettings model: `sensenova/sensenova-u1.5-lite`), `AI_IMAGE_SIZE`, and `AI_IMAGE_STORAGE_ROOT`. Verify that the configured image model is available to the account and supported by the image endpoint.
- Optional keyless image fallback: `AI_IMAGE_FALLBACK_PROVIDER=pollinations` (or `ImageGeneration:Fallback:Provider`, disabled when empty), `AI_IMAGE_FALLBACK_BASE_URL` (default `https://image.pollinations.ai`; never inherits the text/image primary base URL), `AI_IMAGE_FALLBACK_MODEL` (default `sana`), `AI_IMAGE_FALLBACK_PRIMARY_TIMEOUT_SECONDS` (default 90), `AI_IMAGE_FALLBACK_TIMEOUT_SECONDS` (default 120). It is tried at most once only after a transient primary failure or primary-attempt timeout; non-transient failures and caller cancellation never fall back. A primary job already submitted to xKiro is not cancelled and may still complete/bill. Fallback usage is recorded with `Provider="pollinations"` and `CostStatus=Unknown`. Prompts, URLs and keys are never logged. Unused image reservation rows are released immediately; image HttpClients disable redirects/proxies and strip factory logging.
- Database: `ConnectionStrings__Default` (wins), then `SQLITE_PATH`, then path-form `DATABASE_URL`, then the development default.

Text generation uses xKiro in production and fails startup if xKiro or its key is missing. Mock is available only in Development when explicitly selected. Image generation defaults are controlled separately. No credential should be placed in source, Docker build arguments, committed appsettings, or frontend configuration.

## Health and diagnostics

`GET /health/live` is a lightweight process liveness check and returns HTTP 200 with `{ "status": "ok" }`. It intentionally does not test SQLite, storage, or the external AI provider and must not be treated as readiness or proof that generation works. Startup migration errors are process-startup failures and should be diagnosed from restricted hosting logs. AI error logs contain upstream status/timing but not upstream response bodies or credentials; user-facing errors remain generic Persian messages.

For TLS termination in front of the app, verify that the proxy sends `X-Forwarded-Proto: https` and configure its source IP/CIDR in `ForwardedHeaders__KnownProxies` and/or `ForwardedHeaders__KnownNetworks`. Forwarded-header middleware runs before HTTPS enforcement, authentication, and rate limiting. Untrusted forwarded headers are ignored, and both untrusted peers and trusted peers that omit a forwarded HTTPS scheme are logged with a one-minute throttle. Verify public HTTPS signup/login/logout and Secure cookies through the actual proxy before opening deployment to users.

On Render Free specifically, the service spins down after 15 minutes without inbound traffic; an external HTTP monitor pinging `https://<service-host>/health/live` every 5–10 minutes can keep it awake (24/7 ≈ 720 of Render Free's 750 monthly instance-hours, leaving little headroom). This is an external service/account the operator must set up; it does not make storage durable or guarantee availability.

No Docker `HEALTHCHECK` is declared because the runtime image does not guarantee a probe executable. Configure an external/platform HTTP liveness probe for `/health/live` if supported; otherwise monitor this endpoint externally. Do not expose detailed readiness/configuration or secret information.

## Accepted MVP operational limitations

- Generation jobs are persisted in SQLite and reclaimed after lease expiry; SQLite remains a single-host/single-file MVP store and is not guaranteed on network disks or multiple hosts. A request already sent to an external provider cannot be cancelled by fencing and may be repeated after a crash; its outcome/cost can be unknown.
- SQLite and local image files require a verified persistent writable platform disk/volume and backups. This repository cannot verify the remote mount, persistence, permissions, or backup policy.
- Cookie authentication and teacher-scoped lesson/profile calls exist in the reviewed code, but this does not establish security hardening or scale-out readiness. Image reads remain public to anyone with a valid URL; confirm this exposure is acceptable for deployed data.

## Runtime support

The projects and Docker stages target .NET 10. Microsoft's support policy lists .NET 10 as LTS released on **November 11, 2025**, with end of support on **November 14, 2028**. The previous target, .NET 9 (STS), reached end of support on **November 10, 2026** and must not be deployed. Do not move to .NET 11 without checking its support phase: it is STS, not LTS. Source: [Microsoft .NET support policy](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core).
# Usage Accounting و Durable Generation

## سهمیه و Rate Limit

- `Usage:DailyTextUnits` و `Usage:DailyImageUnits` سقف‌های policy قابل تنظیم‌اند؛ این‌ها قیمت یا هزینهٔ پولی Provider نیستند. مقادیر پیش‌فرض به‌ترتیب ۱۲۰ و ۱۸ واحد باقی می‌مانند.
- `Usage:TextSectionUnits`، `Usage:RegenerateUnits` و `Usage:ImageUnits` وزن سهمیه را تعیین می‌کنند. پاسخ rate-limit کوتاه‌مدت (درخواست در دقیقه) مستقل از سهمیه روزانه است.
- Usage واقعی توکن فقط وقتی provider مقدار `usage` بدهد قابل ثبت است. در نبود داده، مقدار توکن و هزینهٔ پولی را واقعی یا صفر فرض نمی­کنیم؛ وضعیت هزینه نامعلوم می­ماند.
- `AiCallMetrics` تنها مسیر اندازهگیری است و شامل `PromptTokens` / `CompletionTokens` / `TotalTokens`، شناسهٔ پایدار `Provider`، مدلی که گیتوی واقعاً پاسخ داده (حتی بعد از failover)، `Attempts`، `DurationMs`، `FinishReason` و `RequestedMaxTokens` است.
- جدول `UsageEvents` دارای ستونهای `TotalTokens`، `Attempts`، `DurationMs`، `FinishReason`، `RequestedMaxTokens`، `LessonId` و `GenerationJobId` است. مهاجرت `TokenManagementAccounting` فقط ستون اضافه میکند؛ رکوردهای قدیمی با مقدار پیشفرض ۰/NULL باقی میمانند (`MigrationUpgradeTests`).
- تلاشهای ناموفق **حذف نمیشوند**: با `Succeeded=false`، `Units=0`، توکن و هزینهٔ واقعی و `OutcomeDetail='attempt-failed'` نگه داشته میشوند؛ بنابراین مصرف retryها و خطاها قابل ردیابی است.
- هزینه فقط از جدول قابلتنظیم `AI:Pricing:Models` (قیمت input/output به میکروواحد برای هر مدل) محاسبه میشود. مدل بدون قیمت، `CostStatus='Unknown'` و `ProviderCostMicros=NULL` میگیرد؛ هرگز صفر جایگزین نمیشود. جدول پیشفرض خالی است تا قیمت ساختگی ثبت نشود.
- اگر گیتوی با `finish_reason=length` متوقف شود، پیام کوتاهشدن لاگ میشود و یک تلاش محدود با درخواست خروجی فشردهتر انجام میشود؛ سقف خروجی هر بخش از ثابت `MaxOutputTokens` همان Prompt Builder خوانده میشود.

## Job، lease و تنظیمات

- `Usage:ReservationLeaseMinutes` زمان lease برای job و reservation (پیش‌فرض ۱۲۰ دقیقه) و `Usage:LeaseHeartbeatSeconds` فاصلهٔ heartbeat (پیش‌فرض ۳۰ ثانیه) است.
- `Usage:ReconciliationIntervalMinutes` فاصلهٔ reconciliation (پیش‌فرض ۵ دقیقه) است. `UsageOptions` هنگام startup به singleton تبدیل می‌شود؛ تغییر این تنظیمات نیازمند restart است.
- Job پذیرفته‌شده در جدول `GenerationJobs` پایدار می‌شود. Worker با SQLite write transaction آن را claim می‌کند، lease را heartbeat می‌کند و fencing token را هنگام claim و finalization بررسی می‌کند.
- Shutdown کنترل‌شده تلاش می‌کند job را به Pending برگرداند و رزروهای باقی‌مانده را آزاد کند. در crash ناگهانی، job پس از lease expiry قابل claim مجدد است. فراخوانی Provider خارجی ممکن است پیش از crash انجام شده باشد؛ پس از آن نتیجه/هزینهٔ خارجی می‌تواند نامعلوم باشد و retry ممکن است provider را دوباره فراخوانی کند.

## Migration و استقرار

- پیش از استقرار، از SQLite و پوشهٔ تصاویر یک backup سازگار تهیه کنید و restore هر دو را در محیط جداگانه آزمایش کنید. cadence، retention و runbook بازیابی در repo تعریف یا عملاً تأیید نشده‌اند.
- Web در startup به‌طور خودکار `Database.MigrateAsync` اجرا می‌کند. زنجیرهٔ migration را روی کپی دیتابیس نسخهٔ قبلی و دیتابیس تازه اعتبارسنجی کنید؛ فایل production برای تست استفاده نشود.
- `DesignTimeDbContextFactory` از مسیر نسبی `Data Source=madreseai.db` استفاده می‌کند که ممکن است با مسیر runtime متفاوت باشد. پیش از هر فرمان EF، مسیر فایل هدف را صریحاً شناسایی و بررسی کنید؛ فرض نکنید فرمان روی دیتابیس runtime اجرا می‌شود.
- migration `20261114090000_FixStoredImageForeignKeys` عمداً در `Down` خطا می‌دهد؛ rollback معمولی EF به قبل از آن قابل اتکا نیست. recovery باید بر backup/restore تأییدشده یا forward repair برنامه‌ریزی‌شده تکیه کند.
- صف به SQLite و فایل مشترک وابسته است. SQLite برای یک میزبان/فایل محلی و نرخ نوشتن محدود طراحی شده؛ فایل‌سیستم شبکه‌ای و استقرار چندمیزبانه بدون قفل‌گذاری/ذخیره‌ساز سازگار تضمین‌شده نیست. fencing در DB از ثبت نهایی stale worker جلوگیری می‌کند، ولی اجرای خارجی را لغو نمی‌کند.

## بررسی عملیاتی

Jobهای `Failed` و reservationهای منقضی را در DB بررسی کنید. اگر Job بعد از provider-call و قبل از ذخیره نتیجه crash کند، وضعیت نتیجهٔ خارجی نامعلوم است؛ هزینه یا موفقیت را صفر/واقعی فرض نکنید. سهمیهٔ تصویر نیز واحد policy است و هزینهٔ واقعی Provider محسوب نمی‌شود.
# Production AI provider policy

Production startup requires `AI_PROVIDER=xkiro` and a non-empty `AI_API_KEY` (or `XKIRO_API_KEY`). Startup fails fast when either is missing or another provider—including Mock or OpenAI—is selected. Mock is available only in Development and must be explicitly selected with `AI_PROVIDER=mock`.

The OpenAI-compatible provider keeps a process-wide rolling ten-minute count per primary endpoint/model. Only primary network errors, provider timeouts, and HTTP 5xx count; caller cancellation and HTTP 429 do not. Beginning with the fifth qualifying failure, that same request attempts the primary first and makes at most one fallback attempt if the primary fails qualifying. Later requests continue primary-first while five qualifying failures remain in the rolling window. Success does not clear recorded failures; entries expire after ten minutes.
