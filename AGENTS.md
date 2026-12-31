# AGENTS.md

قوانین و زمینه کاری برای هر Agent‌ای که روی این پروژه کار می‌کند. این فایل فقط چیزهایی را ثبت می‌کند که از کد فعلی قابل اثبات هستند.

## دستورالعمل شروع کار برای Agentها

- پیش از هر کار مخزن‌محور، اگر مرتبط بود `docs/project-progress-report-fa.md` را برای آشنایی با هدف پروژه، وضعیت گزارش‌شده، تغییرات در جریان، محدودیت‌ها و ریسک‌های شناخته‌شده بخوان.
- از گزارش به‌عنوان زمینه و راهنما استفاده کن، نه حقیقت قطعی یا جایگزین بررسی کد: گزارش تاریخ‌دار و snapshot است و ممکن است از زمان تهیه‌اش تغییر کرده باشد. وضعیت جاری را با کد، `git status`، commit هدف و مستندات به‌روز تطبیق بده.
- اگر موضوع کار با گزارش ارتباطی ندارد، خواندن کامل آن لازم نیست؛ در صورت نیاز فقط بخش‌های مربوط را مرور کن.
- هنگام تضاد، شواهد revision جاری و درخواست صریح کاربر بر گزارش مقدم‌اند. در گزارش نهایی هر اختلاف مهم با snapshot را ذکر کن.

## Project

**مدرس‌یار (MadreseAI)** — دستیار هوشمند معلم

## Project Status

MVP — فعال و قابل دمو. جریان کامل «ساخت درس → تولید محتوا → مشاهده/ویرایش/کپی/تولید مجدد → ذخیره → تاریخچه» کار می‌کند.

## Product Goal

معلم ایرانی موضوع کلاس خود را می‌دهد و مدرس‌یار بسته آموزشی کامل (طرح درس، محتوای آموزشی، فعالیت کلاسی، آزمون، پرامپت تصویر و ویدئو) را به زبان فارسی و متناسب با پایه/سطح دانش‌آموزان آماده می‌کند. جزئیات در `docs/product.md`.

## Current Technology Stack

- **.NET 10** — ASP.NET Core Clean Architecture با ۵ پروژه:
  - `src/AI.TeachingAssistant.Domain` — Entityها و Modelهای دامنه
  - `src/AI.TeachingAssistant.Application` — DTOs، سرویس‌ها، Prompt Builderها، اعتبارسنجی خروجی AI
  - `src/AI.TeachingAssistant.Infrastructure` — EF Core/SQLite، Repositoryها، AI Providerها، صف تولید
  - `src/AI.TeachingAssistant.Api` — کنترلرهای REST، middleware خطا، rate limiting
  - `src/AI.TeachingAssistant.Web` — Blazor Server ( SSR + Interactive Server )
- **Blazor Server** برای UI (فایل `App.razor` رندر ترکیبی `InteractiveServerRenderMode(prerender: true)` را ثبت می‌کند — صفحات اول SSR می‌شوند و بعد وارد Circuit تعاملی می‌شوند)
- **EF Core 10 + SQLite** (`madreseai.db`)
- **Runtime قرارداد پروژه: .NET 10 (LTS)** — ارتقا از .NET 9 در **۱۶ دسامبر ۲۰۲۶** انجام و تأیید شد (build + ۲۳۶ تست + smoke احراز‌هویت‌شده). SDK با `global.json` پین شده (`10.0.100`, `rollForward: latestFeature`) و `dotnet-ef` در `.config/dotnet-tools.json` نسخه ۱۰ است. **بازگشت به .NET 9 مجاز نیست** (پشتیبانی در ۱۰ نوامبر ۲۰۲۶ پایان یافت) و مهاجرت به .NET 11 هم بدون بررسی وضعیت STS انجام نشود.
- **xUnit** برای تست (`src/AI.TeachingAssistant.Tests` — ۲۷۷ کیس تست؛ شامل `WebPipelineTests` روی `WebApplicationFactory` برای health/asset/compression/cache/forwarded headers/rate limit/no-store)
- فونت **Vazirmatn** به‌صورت self-hosted در `src/AI.TeachingAssistant.Web/wwwroot/fonts/Vazirmatn-Variable.woff2` (+ `OFL-Vazirmatn.txt`) — بدون CDN خارجی؛ لوگو `wwwroot/assets/madrese-assistant.webp`؛ **بدون** کتابخانه UI ثالث (CSS سفارشی در `src/AI.TeachingAssistant.Web/wwwroot/app.css`)

## Current Architecture

```text
Blazor Server UI (Web)
   ↓  MadreseAIApiClient (HTTP داخلی به همان هاست، امضای HMAC)
API Controllers (Api)  ← در همان پروسه Web هم سرو می‌شوند (Web/Program.cs)
   ↓
Application Services (LessonService, GenerationCoordinator, ...)
   ↓
Repositories (Infrastructure) → EF Core → SQLite
```

تولید محتوا از HTTP جدا است: کنترلر فقط job را در `GenerationJobQueue` صف می‌کند و `GenerationJobWorker` (BackgroundService) یکی‌یکی تولید می‌کند. جزئیات کامل در `docs/architecture.md`.

**پل داخلی Web→API:** کامپوننت‌های Blazor مستقیماً entity نمی‌بینند؛ `MadreseAIApiClient` به API همین هاست HTTP می‌زند و `InternalAssertionHandler` با HMAC کوتاه‌عمر امضا می‌کند (`InternalAssertionMiddleware` اعتبارسنجی و `ICurrentTeacherContext` را می‌سازد). این middleware باید **بین** `UseAuthentication` و `UseAuthorization` اجرا شود (والا fallback policy درخواست بدون کوکی را 401 می‌کند) و بعد از اعتبارسنجی `context.User` را می‌سازد. رمز مشترک `InternalAssertion:Secret` الزامی است: محلی با User Secrets (`dotnet user-secrets set "InternalAssertion:Secret" ...`)، تولید با env `InternalAssertion__Secret`. بدون آن لاگین کار می‌کند ولی همه داده‌ها 401/500 می‌شوند. `InternalApi:BaseUrl` اختیاری است و پیش‌فرض از URL گوش‌دادنِ خود هاست استخراج می‌شود.

## Current AI Architecture

```text
SectionGenerationService (Application)
          ↓
      IAIProvider  (Application/Common/IAIProvider.cs)
          ↓
MockAIProvider  (پیش‌فرض توسعه، آفلاین، topic-aware)
OpenAiCompatibleProvider  →  xKiro (https://api.xkiro.com/v1)
```

- **AI Provider: xKiro** از طریق OpenAI-compatible API (`/chat/completions`)
- **Mock Provider: Development only** — در Production provider باید صریحاً `AI_PROVIDER=xkiro` باشد؛ انتخاب نامعتبر یا نبود کلید باید startup را متوقف کند.
- فعال‌سازی xKiro: `AI_PROVIDER=xkiro` + `AI_API_KEY` (یا `XKIRO_API_KEY`)
- **API Key: فقط Environment Variable / Secret Manager** — هرگز در repo، log یا exception
- مدل اصلی متن: `qwen/qwen3.8-max:free`؛ مدل جایگزین: `qwen/qwen3.5-plus:free`. Fallback فقط پس از ۵ خطای شبکه/timeout/5xx در پنجرهٔ لغزان ۱۰ دقیقه فعال است؛ 429 شمرده نمی‌شود. دسترسی مدل‌ها باید در کاتالوگ/حساب جاری xKiro تأیید شود.
- تولید تصویر جدا از مدل متن است: provider اصلی با `ImageGeneration:Provider` یا `AI_IMAGE_PROVIDER=xkiro` فعال می‌شود؛ مدل تنظیم‌شده `sensenova/sensenova-u1.5-lite` است و در صورت نبود کلید جداگانه، کلید متنی به‌عنوان کلید تصویر استفاده می‌شود. **fallback تصویر (اختیاری، بدون کلید): Pollinations** با `AI_IMAGE_FALLBACK_PROVIDER=pollinations` یا `ImageGeneration:Fallback:Provider` فعال می‌شود (`AI_IMAGE_FALLBACK_BASE_URL`، `AI_IMAGE_FALLBACK_MODEL` پیش‌فرض `sana`، `AI_IMAGE_FALLBACK_PRIMARY_TIMEOUT_SECONDS` پیش‌فرض ۹۰، `AI_IMAGE_FALLBACK_TIMEOUT_SECONDS` پیش‌فرض ۱۲۰). `FallbackImageProvider` فقط وقتی provider اصلی خطای گذرا (`AiProviderException.IsTransient`) بدهد یا از مهلت تلاش اول بگذرد، یک بار به Pollinations می‌رود؛ خطای غیرگذرا (مسدودشدن پرامپت، ۴۰۱/۴۰۳، قرارداد نامعتبر) و لغو واقعی کاربر fallback نمی‌شود. در نبود `BaseUrl`، fallback هرگز `AI_BASE_URL`/`AI_IMAGE_BASE_URL` را به ارث نمی‌برد. هزینهٔ Pollinations نامعلوم (`Unknown`) می‌ماند و `Provider="pollinations"` ثبت می‌شود. اگر کلید/پرامپت/URL لاگ نشود. رزرو تصویر در `LessonsController` بر اساس `ImageGenerationOptions.IsEnabled` ترکیبی (اصلی یا fallback) و `MaxImagesPerSection` است.
- مقادیر environment در runtime بر appsettings اولویت دارند؛ در Production مقدار مؤثر `AI_PROVIDER` باید `xkiro` باشد؛ مقدار دیگر به‌جای Mock باعث fail-fast می‌شود. در صورت رسیدن شمارنده به آستانه، هر درخواست primary را ابتدا امتحان می‌کند و تنها در خطای واجد شرایط یک بار به مدل دوم می‌رود.
- **قوانین کلیدی fallback تصویر:** خطای غیرگذرا (۴۰۱/۴۰۳/۴۴۴ و قرارداد نامعتبر) fallback نمی‌شود؛ body خواندگی Pollinations خطای IO را transient `Network` می‌گیرد و لغو واقعی کاربر همان‌گونه propagate می‌شود؛ Pollinations فقط PNG/JPEG/WebP قابل پذیرد (GIF رد) و نوع response از magic bytes نرمال می‌شود؛ رزرو اضافی تصویر (slot خالی یا بیشتر از تعداد رندرشده) بلافاصله آزاد می‌شود (`ReleaseReservationAsync`/`HasPendingReservationAsync` در `IUsageService` و `GenerationCoordinator.RenderImagesAsync`); HttpClientهای تصویر (xKiro و Pollinations) log factory حذف می‌شوند و redirect/proxy غیرفعال (`AllowAutoRedirect=false`, `UseProxy=false`).
- Prompt Builder جدا برای هر بخش در `src/AI.TeachingAssistant.Application/Prompts/`
- خروجی AI با `AiResponseValidator` اعتبارسنجی می‌شود (۱ retry؛ invalid JSON → تلاش دوم → در صورت شکست Failed)
- مصرف توکن واقعی هر فراخوانی از `usage` گیتوی خوانده میشود (`AiResponse.Usage`) و در `UsageEvents` ثبت میشود: `PromptTokens`، `CompletionTokens`، `TotalTokens`، `Attempts`، `DurationMs`، `FinishReason`، `RequestedMaxTokens`، `Provider` و `Model` (مدلی که گیتوی واقعاً سرویس داده، حتی بعد از failover). تلاشهای ناموفق حذف نمیشوند (`Succeeded=false`, `OutcomeDetail=attempt-failed`). هزینه فقط از جدول قابلتنظیم `AI:Pricing:Models` محاسبه و در نبود قیمت `Unknown` ثبت میشود. سقف خروجی هر بخش از `MaxOutputTokens` همان Prompt Builder است. آزمایش کنترلشده xKiro نشان داد `max_tokens` رعایت میشود (۲۰۰۰ → ۲۰۰۰، `finish_reason=length`)؛ علت اعداد تاریخیِ بزرگتر هنوز تأیید نشده است.
- Regenerate یک بخش، خلاصه‌ی خروجی قبلی را فقط به‌عنوان «مرجع تفاوت» به پرامپت می‌دهد (`RegenerationInfo` + `RegenerationSupport`)، چک تکراریِ سبک دارد (Jaccard ≥0.65 + ≥60٪ خطوط تکراری → یک retry با تأکید تنوع) و وضعیت درس را هنگام رجنیریت به Generating و پس از پایان/شکست به وضعیت درست برمی‌گرداند
- **RAG: Not implemented**

## Database

- **SQLite** از طریق EF Core (`AppDbContext` در `Infrastructure/Persistence/`)
- Migrationها در `Infrastructure/Migrations/` نگهداری می‌شوند؛ فهرست و وضعیت انتشار را از نسخه هدف بررسی کن و تعداد ثابت را مبنا قرار نده.
- جداول: `Teachers` (با Email/PasswordHash و OTP fields)، `Lessons`، `TeachingPackages`، `LessonPlans`، `EducationalContents`، `ClassroomActivities`، `Quizzes`، `MediaPrompts` — همه حذف آبشاری از Teacher
- Startup در `DatabaseInitializer` migrationها را اعمال می‌کند و Seed نمی‌کند؛ ثبت‌نام ایمیل/گذرواژه حساب ایجاد می‌کند. متغیر `DemoData__Seed` در startup بررسی‌شده مصرف نمی‌شود.
- فایل `.gitignore` شده (`*.db`) — دیتای local کامیت نمی‌شود

## Frontend Rules

- صفحات Razor در `src/AI.TeachingAssistant.Web/Components/Pages/`، کامپوننت‌های اشتراکی در `Components/Shared/`
- **RTL فارسی سراسری** (`<html lang="fa" dir="rtl">` در `App.razor`)
- کامپوننت‌ها با `MadreseAIApiClient` تایپ‌شده با API حرف می‌زنند؛ entity مستقیماً به UI نمی‌رسد
- اتصال text inputها با `@bind-value:event="oninput"` است — این الگو را بازگردان نکن (باگ blur-race قبلاً با آن رفع شده)
- خطاهای مورد انتظار API/شبکه در صفحات UI با `Services/ApiFailureMessages.cs` (`MadreseAIApiException`، `HttpRequestException`، `OperationCanceledException`) گرفته و به‌صورت پیام فارسی + دکمه «تلاش دوباره» نمایش داده می‌شوند؛ آن‌ها را به حالت خالی/موفقیت تبدیل نکن و `MadreseAIApiClient` را برای wrapping تغییر نده (تست‌های propagation به آن وابسته‌اند)
- ورود/ثبت‌نام از `window.madreseAuthRequest` (fetch با timeout ۳۰ ثانیه) و خروج از `window.madreseLogout` (fetch POST `/api/account/logout` با timeout ۱۵ ثانیه، بدون CSRF) استفاده می‌کنند؛ خروج باید browser-side بماند تا کوکی پاک شود. زمان‌های انتظار/خطای شبکه در `AuthPageErrors.Describe` به پیام فارسی تبدیل می‌شوند
- `Routes.razor` شامل `ErrorBoundary`، `NotAuthorized`/`Authorizing` و صفحه ۴۰۴ فارسی است؛ UI خطای `#blazor-error-ui`، نوار `#madrese-connecting` (نمایش هنگام شروع تا اولین رندر تعاملی که `Routes.razor` با `madreseAppReady()` اعلام می‌کند؛ چون `Blazor.start()` در .NET 10 Promise برنمی‌گرداند)، modal فارسی reconnect و fallback خطای startup (۲۰ ثانیه) در `App.razor` است. فونت/لوگو را از CDN خارجی یا PNG سنگین برنگردان
- طراحی سیستم فعلی: `docs/design-system.md` — نام کلاس‌های CSS قرارداد صفحات است؛ تغییر نام کلاس یعنی شکستن صفحات

## Backend Rules

- Controller ها نازک هستند؛ منطق در سرویس‌های Application است
- خطاها به‌صورت `ValidationException` (400 با پیام فارسی) یا از `ErrorHandlingMiddleware` (500 عمومی فارسی) — استک‌تریس هرگز به کاربر نمی‌رسد
- تولید محتوا هرگز داخل Controller انجام نمی‌شود؛ همیشه از صف job می‌گذرد
- Endpoint های تولید rate-limited هستند (`"ai"`: 20 درخواست/دقیقه)
- Rate limiting هر دو host از `Api/RateLimiting/RateLimitingSetup.cs` (`AddMadreseyarRateLimiting`) می‌آید: policyهای action-level `general` (300/min)، `ai` (20/min) و `auth` (10/min). `GlobalLimiter` ثبت نکن — ASP.NET Core آن را **علاوه بر** policy endpoint اجرا می‌کند و مصرف دوگانه/زودهنگام 429 می‌سازد؛ به‌جای آن controllerهای بدون policy خاص با `[EnableRateLimiting("general")]` علامت‌گذاری شده‌اند و با `MapControllers().RequireRateLimiting(...)` attributeهای action را override نکن. Partition key برای کاربر احراز‌شده `user:{teacherId}` و در غیر این صورت IP است؛ رد درخواست 429 با `Retry-After: 60` و JSON فارسی برمی‌گرداند
- Forwarded headers در `Web/Program.cs` فقط از proxyهای معتمد (`ForwardedHeaders:KnownProxies` IP literal و/یا `ForwardedHeaders:KnownNetworks` CIDR با prefix ≥ 1، `ForwardLimit=1`، فقط X-Forwarded-For/Proto) پذیرفته می‌شود؛ allowlist دقیق است و default loopbackهای framework پاک می‌شوند. Production بدون حداقل یکی از این دو startup را متوقف می‌کند؛ هدر forwarded از peer نامعتمد یا نبود `X-Forwarded-Proto: https` از proxy معتمد با لاگ هشدار throttled (حداکثر ۱/دقیقه) گزارش می‌شود. `ForwardLimit=1` فقط یک hop را حل می‌کند؛ در زنجیره CDN→Render، partition key ناشناس می‌تواند IP CDN باشد — پیش از افزایش limit باید hopها را allowlist کنید و ابتدا زنجیره واقعی را تأیید کنید
- Response compression (Brotli/Gzip، فعال برای HTTPS) و cache header ایستا در Web فعال است: `.css/.js/.svg` → `no-cache, must-revalidate`؛ `.woff2/.webp/...` → `public, max-age=604800` (برای فایل‌های `UseStaticFiles`؛ assetهای fingerprinted `_framework/*` کش خود را از `MapStaticAssets` دارند). پاسخ‌های `/api/*` به‌صورت پیش‌فرض `Cache-Control: no-store` دارند. `ErrorHandlingMiddleware` بیرونی‌ترین middleware است تا خطاهای middlewareهای دیگر هم پاسخ JSON فارسی بگیرند و روی abort کلاینت پاسخ ثانویه نمی‌نویسد

## UI/UX Rules

- سبک «AI-First Educational Assistant»: پالت آبی (`#2B4BD8` / `#1E3A9E` / `#EEF2FF`) + بنفش AI (`#7C3AED` / `#F5F0FF`)، فضای سفید زیاد، بدون گرادیان سنگین و انیمیشن اضافه
- CTA اصلی فقط `#2B4BD8`؛ قرمز فقط برای حذف (با تأیید `confirm`)
- هر صفحه «اقدام بعدی واضح» دارد؛ حالت‌های لودینگ/خالی/خطا پیام فارسی دستیارمانند دارند
- جزئیات: `docs/design-system.md`

## Important Constraints

- **Authentication: ایمیل/گذرواژه با کوکی (جزئیات `docs/email-password-auth.md`)** — لاگین/ثبت‌نام با CSRF و rate limit؛ داده‌های هر معلم از طریق پل HMAC داخلی با `teacher_id` جداسازی می‌شود
- **Provider واقعی: xKiro** — فعال‌سازی فقط با env (`AI_PROVIDER=xkiro`)؛ در Production نبود کلید یا provider نامعتبر startup را متوقف می‌کند و Mock فقط در Development است
- **Secret فقط از Environment/Secret Manager** — هرگز در appsettings، git، log، exception یا frontend؛ `InternalAssertion:Secret` برای پل داخلی الزامی است (بدون آن همه داده‌ها 401/500 می‌شود)
- **PostgreSQL / Redis / RAG / Vector DB / PDF / Google Flow API وجود ندارند**
- Contract های عددی بخش‌ها (`ContentTypes`: 1=طرح درس ... 6=پرامپت ویدئو) قرارداد پایدار API هستند
- Migration های موجود را خراب نکن؛ تغییر schema فقط با migration جدید
- `RequestedSections` ذخیره‌شده روی Lesson مبنای تولید انتخابی و فیلتر تب‌های UI است

## Things Not Implemented Yet

- بازیابی رمز عبور / بازیابی حساب، چند-کاربره بودن پیشرفته و لینک ایمیل-به-حساب (ورود/ثبت‌نام با شماره تلفن و کد پیامکی فعال است — `Auth:OtpProvider` = `melipayamak` (ملی پیامک، متد پترن/خط خدماتی اشتراکی با `Melipayamak:BodyId`)، پیش‌فرض؛ `smsir` و `kavenegar` حفظ شده‌اند؛ لینک تلفن به حساب ایمیل هنوز پیاده نشده)
- PostgreSQL، Redis، RAG، آپلود PDF (RAG مرحله بعد)
- ویرایش ساختاریافته پرامپت‌های تصویر/ویدئو (فقط کپی ممکن است)
- وضعیت durable بودن صف را برای نسخه قابل انتشار از روی کد و migrationهای همان نسخه تثبیت کن؛ بخش‌های جدید صف در workspace ممکن است هنوز untracked باشند.
- Responses API (فعلاً `/chat/completions` کافی است) و structured output با json_schema

## Development Principles

- قبل از تغییر، کد موجود را بخوان؛ ساختار موجود را دوباره نساز
- Current را با Future قاطی نکن؛ چیزهای پیاده‌نشده را پیاده‌شده گزارش نکن
- بعد از هر تغییر: `dotnet build` + `dotnet test` (۲۷۷ کیس؛ اجرای اخیر: ۲۷۷ سبز، ۰ شکست)
- برای push فقط در صورت درخواست صریح کاربر از ساب‌ایجنت `branch-pusher` استفاده کن؛ مقصد مجاز فعلی `audit/pre-release` است و هرگز به `main` پوش نکن. جزئیات safety در `.opencode/agents/branch-pusher.md` است. اگر شاخه جاری مقصد نیست، خودکار شاخه را عوض نکن و از کاربر بخواه شاخه درست را checkout کند.
- فلو دمو کامل باید همیشه سالم بماند: Home → ساخت محتوای جدید → فرم → انتخاب محتوا → Generate → مشاهده بسته → ویرایش/کپی/تولید مجدد → درس‌های من → بازگشایی
- **هدف فریم‌ورک ثابت است:** `TargetFramework` همه پروژه‌ها `net10.0` و همه پکیج‌های Microsoft روی ماژور ۱۰ پین‌شده‌اند (نسخه فعلی `10.0.16`). نسخه شناور (`10.0.*`) یا بازگشت به ماژور ۹ اضافه نکن؛ برای ارتقای پکیج ابتدا شماره دقیق را پین کن.

## Audit Snapshot

> **Historical snapshot:** بخش زیر ثبت وضعیت زمان ممیزی درج‌شده در آن است؛ مرجع وضعیت جاری نیست. برای واقعیت فعلی از بخش‌های بالاتر و کد همان revision استفاده کنید. متن تاریخی حفظ شده است.
>
> **منسوخ‌شده:** مقادیر `.NET 9`، `EF Core 9` و `۷۳ تست` در این snapshot با ارتقای **۱۶ دسامبر ۲۰۲۶** جایگزین شده‌اند؛ وضعیت جاری `.NET 10` / `EF Core 10` / `۲۷۷ کیس تست` است (بخش Current Technology Stack).

```text
Audit date: 2026-10-08
Current branch: main
Frontend: Blazor Server (.NET 9)، RTL فارسی، CSS سفارشی، بدون کتابخانه UI
Backend: ASP.NET Core Controllers + Application Services + Background worker
Database: SQLite via EF Core 9 (2 migrations: InitialCreate + SmartClassBriefFields + seed)
AI: IAIProvider → MockAIProvider (پیش‌فرض) / OpenAiCompatibleProvider → xKiro (فعال با AI_PROVIDER=xkiro + کلید از env)
Authentication: Not implemented
RAG: Not implemented
Testing: xUnit — ۷۳ تست (همه سبز؛ شامل workflow E2E روی SQLite in-memory)
Overall MVP status: کامل و قابل دمو با Mock AI
```
