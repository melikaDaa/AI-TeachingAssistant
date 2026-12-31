# Architecture

> این سند شامل یادداشت‌های تاریخی است؛ جزئیات جاری باید با کد همان revision تطبیق داده شوند.

## Overview

پروژه ASP.NET Core 10 (.NET 10) با Clean Architecture در پنج پروژه. مسیر اصلی اجرا و Docker میزبان Web است که UI و کنترلرهای REST را در یک فرایند میزبانی می‌کند (`Web/Program.cs`). پروژه Api نیز entry point مستقل با Swagger/CORS در Development دارد؛ وجود آن به‌تنهایی به معنی پشتیبانی رسمی از استقرار جداگانه نیست.

## Technology Stack

- .NET 10 / ASP.NET Core (Razor Components, MVC Controllers)
- EF Core 10 + Microsoft.Data.Sqlite
- System.Text.Json (payload بخش‌ها + DTO ها با JsonStringEnumConverter)
- xUnit + Microsoft.Data.Sqlite in-memory برای تست
- بدون ORM دیگر، بدون کتابخانه UI، بدون DI container ثالث

## Frontend Architecture

- **Framework:** Blazor Server — `InteractiveServerRenderMode(prerender: true)` برای Routes و HeadOutlet در `src/AI.TeachingAssistant.Web/Components/App.razor`
- **Routing:** `Components/Routes.razor` (Router + `FocusOnNavigate Selector="h1"`)؛ مسیرها: `/`, `/lessons/new`, `/lessons`, `/lessons/{id:int}`, `/profile`
- **Pages:** `Index.razor` (Home), `NewLesson.razor` (ویزار ۲ مرحله‌ای), `Lessons.razor`, `LessonDetail.razor`, `Profile.razor`
- **Shared:** `TeachingPackageView.razor` (تب‌ها/progress/کپی/ویرایش/regenerate + polling)، `PromptCard.razor`، ویوهای ۴ بخش (`LessonPlanView`, `EducationalContentView`, `ActivityView`, `QuizView`)
- **State Management:** state محلی کامپوننت‌ها (فیلدهای private) — هیچ state manager سراسری وجود ندارد
- **API calls:** `Services/MadreseAIApiClient.cs` — typed client روی `HttpClient` (BaseAddress = BaseUri همان هاست)؛ خطاها را به `MadreseAIApiException` با پیام فارسی سرور تبدیل می‌کند
- **Polling:** `TeachingPackageView` با `System.Timers.Timer` (1500ms) وضعیت را از `GET /api/lessons/{id}` می‌خواند؛ شروع polling در `OnAfterRenderAsync` رندرِ حامل داده (نه لزوماً firstRender — رفع باگ 2026-09-27). فراخوانی‌های poll بدون هم‌پوشانی‌اند؛ بعد از ۳ خطای متوالی پیام فارسی نشان داده می‌شود و timer هنگام dispose متوقف می‌شود
- **Styling:** CSS سفارشی `wwwroot/app.css` (سیستم طراحی: `docs/design-system.md`)؛ فونت Vazirmatn به‌صورت self-hosted در `wwwroot/fonts/` (نسخه variable + مجوز OFL) — بدون CDN خارجی؛ لوگو `assets/madrese-assistant.webp`
- **RTL:** `<html lang="fa" dir="rtl">` در `App.razor` + استفاده از propertyهای منطقی (`margin-inline`, `padding-inline-start`) در CSS
- **JS interop:** `window.copyToClipboard` (boolean برمی‌گرداند)، `window.madreseAuthRequest` (fetch با timeout ۳۰ ثانیه برای ورود/ثبت‌نام)، `window.madreseLogout` (fetch با timeout ۱۵ ثانیه)، `window.madreseAppReady` (فراخوانی از `Routes.razor` در اولین رندر تعاملی برای مخفی‌کردن نوار `#madrese-connecting`؛ چون `Blazor.start()` در .NET 10 Promise برنمی‌گرداند) و `confirm` پیش‌فرض مرورگر. `App.razor` همچنین UI فارسی `#blazor-error-ui` و reconnect modal، global `Blazor.start()` با fallback خطای startup (بعد از ۲۰ ثانیه) دارد. `Routes.razor` شامل `ErrorBoundary`، `NotAuthorized`/`Authorizing` و صفحه ۴۰۴ فارسی است.

## Backend Architecture

- **Controllers:** کنترلرهای lessons، teacher، account، usage و images — نازک؛ منطق اصلی در سرویس‌هاست. Web همان اسمبلی Api را میزبانی می‌کند.
- **Services (Application):**
  - `LessonService` — CRUD درس + `ValidateLesson` (پیام‌های فارسی) + `NormalizeSections`
  - `TeacherService` — پروفایل معلم جاری از context احراز‌شده
  - `SectionGenerationService` — الگوی عمومی prompt → AI → parse → validate (۲ تلاش) → map به دامنه، برای هر ۶ بخش
  - `GenerationCoordinator` — تولید یک بخش یا کل بسته؛ وضعیت Lesson/Package و `CompletedSections` را مدیریت می‌کند
  - `PackageSectionService` — ذخیره ویرایش معلم با اعتبارسنجی مجدد
- **Middleware:** `ErrorHandlingMiddleware` — ValidationException→400 فارسی، هر چیز دیگر→500 «خطای غیرمنتظره‌ای پیش آمد»
- **Validation:** دو لایه — `LessonService.ValidateLesson` (درخواست‌ها) و `AiResponseValidator` (خروجی AI: تعداد سوالات، کلید درون گزینه‌ها، پیوستگی زمان‌بندی طرح درس با `LessonPlanModel.HasRealisticSchedule`، ...)
- **DTOs:** همه در `Application/Dtos/Dtos.cs` (`CreateLessonRequest`, `UpdateLessonRequest`, `LessonSummaryDto`, `TeachingPackageDto`, `QuestionDto`, ...) — entity هرگز از API خارج نمی‌شود (`DtoMapper`)
- **Rate limiting:** هر دو host از `Api/RateLimiting/RateLimitingSetup.cs` استفاده می‌کنند: policyهای action-level `general` (300/min)، `ai` (20/min) و `auth` (10/min) که با `[EnableRateLimiting]` روی actionها/controllerها اعمال می‌شوند؛ `GlobalLimiter` ثبت نمی‌شود چون ASP.NET Core آن را علاوه بر policy endpoint اجرا می‌کند. Partition key برای کاربر احراز‌شده `user:{teacherId}` و در غیر این صورت IP است؛ پاسخ 429 با `Retry-After: 60` و JSON فارسی است.

## Data Access

- **ORM:** EF Core 10 (Code-first)
- **DbContext:** `Infrastructure/Persistence/AppDbContext.cs` — maxLength ها و cascade ها در `OnModelCreating`
- **Repositories:** `TeacherRepository`, `LessonRepository`, `TeachingPackageRepository` در `Infrastructure/Repositories/Repositories.cs` (اینترفیس‌ها در `Application/Interfaces/IRepositories.cs`)
- **Payload pattern:** محتوای تولیدی هر بخش به‌صورت JSON text در ستون `PayloadJson` ذخیره و با `PayloadJson.Serialize/Deserialize` (camelCase + enum-as-string) به Model دامنه تبدیل می‌شود

## Database

- **Provider:** SQLite؛ runtime از `ConnectionStrings:Default` و در نبود آن از `Data Source=madreseai.db` استفاده می‌کند. Design-time factory connection string ثابت جداگانه دارد؛ این دو مسیر الزاماً یک DB را هدف نمی‌گیرند.
- **Entities (Domain/Entities):** `Teacher`, `Lesson` (شامل `PackageStatus`, `RequestedSections`, `LastError`), `TeachingPackage` (`CompletedSections`), `LessonPlan`, `EducationalContent`, `ClassroomActivity`, `Quiz`, `MediaPrompt` (Kind: Image/Video)
- **Value/Model:** `GenerationProgress`، مدل‌های payload در `Domain/Models/` (`LessonPlanModel`, `EducationalContentModel`, `ActivityModel`, `QuizModel`/`QuestionModel`, `ImagePromptModel`, `VideoPromptModel`)
- **Relationships:** Teacher 1→* Lesson (cascade)؛ Lesson 1↔1 TeachingPackage (cascade)؛ Package 1↔1 هر بخش (cascade)؛ Package 1→* MediaPrompts (cascade). ایندکس‌ها: `IX_Lessons_TeacherId_CreatedAt` و unique index روی FK هر بخش
- **Migrations:** EF Core migrations در `Infrastructure/Migrations/`؛ از تعداد ثابت در این سند اجتناب شود، چون migrationهای محلی ممکن است هنوز در نسخه قابل انتشار نباشند.
- **Startup:** هر دو entry point فعلی `DatabaseInitializer.InitializeAsync` را فراخوانی می‌کنند؛ initializer فقط `MigrateAsync` اجرا می‌کند و demo data درج نمی‌کند. اجرای میزبان روی DB انتخاب‌شده می‌تواند schema را تغییر دهد.
- فایل db در `.gitignore` است

## API Structure

| Method | Route | رفتار |
| ------ | ----- | ----- |
| POST | `/api/lessons` | ایجاد درس (validation فارسی) → 201 + `LessonSummaryDto` |
| GET | `/api/lessons` | فهرست درس‌های معلم احراز‌شده (جدید→قدیم) |
| GET | `/api/lessons/{id}` | `TeachingPackageDto` کامل (شامل `progress` و `requestedSections`) |
| PUT | `/api/lessons/{id}` | ویرایش مشخصات درس |
| DELETE | `/api/lessons/{id}` | حذف آبشاری درس+بسته → 204 |
| POST | `/api/lessons/{id}/generate` | صف تولید بخش‌های `RequestedSections` → 202 |
| POST | `/api/lessons/{id}/generate/{section}` | صف تولید مجدد فقط آن بخش (`lesson-plan`, `content`, `activity`, `quiz`, `image-prompt`, `video-prompt`) → 202 |
| PUT | `/api/lessons/{id}/sections/{section}` | ذخیره ویرایش JSON بخش‌های ۱–۴ → `TeachingPackageDto` |
| GET/PUT | `/api/teacher` | پروفایل معلم احراز‌شده |
| POST | `/api/account/register`, `/api/account/login` | ثبت‌نام/ورود؛ CSRF و rate limit |
| POST | `/api/account/phone/request-code`, `/api/account/phone/verify-code` | درخواست/تأیید کد OTP تلفن (ثبت‌نام/ورود با شماره)؛ CSRF و rate limit `auth` |
| GET/POST | `/api/account/csrf`, `/api/account/logout` | دریافت token ضد CSRF / خروج |
| GET | `/api/usage` | خلاصه مصرف معلم احراز‌شده |
| GET | `/api/images/{fileName}` | خواندن تصویر ذخیره‌شده؛ anonymous |
| GET | `/health/live` | liveness فرایند |

مسیرهای lesson/teacher/usage به هویت معلم احراز‌شده محدودند. `GET /api/images/{fileName}` عمومی است؛ هر دارنده URL معتبر تصویر می‌تواند آن را دریافت کند.
فایل‌های تصویر در `App_Data/generated-images` زیر application base directory ذخیره می‌شوند، مگر آنکه `AI_IMAGE_STORAGE_ROOT` تعیین شود. پروژه Web در csproj همان `appsettings.json` و `appsettings.Development.json` پروژه Api را با Link در خروجی قرار می‌دهد؛ بنابراین بخش‌های `AI`، `Usage` و `ImageGeneration` در host یکپارچه Web هم بارگذاری می‌شوند. provider اصلی `ImageGeneration` وقتی فعال است که provider برابر `xkiro` باشد و کلید غیرخالی موجود باشد (کلید از `AI_IMAGE_API_KEY` یا در نبود آن کلید متن `AI_API_KEY`/`XKIRO_API_KEY` خوانده می‌شود)؛ fallback کلید‌ندار Pollinations جداگانه با `ImageGeneration:Fallback:Provider=pollinations` یا `AI_IMAGE_FALLBACK_PROVIDER=pollinations` فعال می‌شود (پیش‌فرض غیرفعال). `ImageGeneration.IsEnabled` ترکیبی از هر دو است تا admission تصویر در حالت fallback-only هم کار کند؛ هیچ کلیدی نباید در appsettings باشد. همچنین رزرو اضافی تصویر (slot خالی یا بیشتر از تعداد رندرشده) بلافاصله آزاد می‌شود و HttpClientهای تصویر (xKiro و Pollinations) log factory حذف و redirect/proxy غیرفعال هستند.

Swagger در entry point مستقل Api فقط در Development فعال است (`Api/Program.cs`); در Web host یکپارچه ثبت نشده. API مستقل در کد وجود دارد، اما این سند آن را مسیر deploy رسمی اعلام نمی‌کند.

## Content Generation Architecture

```text
UI «✨ ساخت محتوای کلاس» (NewLesson.razor)
   → POST /api/lessons           (LessonService.CreateAsync — validation + RequestedSections)
   → POST /api/lessons/{id}/generate
      └─ ثبت/صف job طبق implementation همان revision
   → GenerationJobWorker (BackgroundService، gate تک‌همزمانی)
        ├─ GeneratePackageAsync: به‌ترتیب برای هر بخشِ درخواستی GenerateSectionAsync
        └─ GenerateSectionAsync(lessonId, sectionType)
             ├─ SectionGenerationService.Generate{X}Async
             │    ├─ {X}PromptBuilder.BuildUserPrompt(GenerationContext)
             │    ├─ IAIProvider.CompleteAsync
             │    ├─ AiJson.Parse (استخراج JSON از داخل code fence)
             │    └─ AiResponseValidator (۲ تلاش)
             ├─ ذخیره PayloadJson در entity بخش + افزودن کد بخش به CompletedSections
             └─ به‌روزرسانی PackageStatus (Draft/Generating → Ready؛ خطا → Failed + LastError فارسی)
```

- UI با polling همان progress را می‌خواند؛ هنگام `ready`، callback `OnCompleted` هدر صفحه را به حالت 🎉 می‌برد
- Partial failure: خطای یک بخش، بخش‌های قبلی را نگه می‌دارد؛ در پایان اگر هر بخشی fail شده باشد PackageStatus=Failed و پیام اولین خطا نمایش داده می‌شود؛ بخش گم‌شده از تب خودش قابل تولید مجدد است

## AI Provider Architecture

```text
SectionGenerationService (Application)
          ↓
      IAIProvider                     Application/Common/IAIProvider.cs
      (AiRequest{SystemPrompt,UserPrompt,MaxTokens=2000,Temperature=per-section}
       → AiResponse{Content})
          ↓
MockAIProvider                          Infrastructure/Ai/MockAIProvider.cs
  - پیش‌فرض؛ AddSingleton
  - MockContentFactory: context را از user prompt پارس می‌کند
    (موضوع/درس/پایه/مدت/سطح/سبک) و خروجی فارسی topic-aware می‌سازد
  - شمارنده call بین دو استخر سؤال آزمون می‌چرخد تا «تولید مجدد» خروجی متفاوت بدهد
  - هر خروجی باید از AiResponseValidator عبور کند (تست‌شده)

OpenAiCompatibleProvider                Infrastructure/Ai/OpenAiCompatibleProvider.cs
  - Endpoint: {BaseUrl}/chat/completions با Bearer ApiKey
  - **xKiro (وصل‌شده):** BaseUrl = https://api.xkiro.com/v1
  - فعال‌سازی: AI_PROVIDER=xkiro (یا openai) — پیش‌فرض امن mock است
  - ApiKey فقط از env/secret: AI_API_KEY یا XKIRO_API_KEY — هرگز در repo/log/exception نیست
  - خطاهای فارسی استاندارد: کلید تنظیم نشده / احراز هویت ناموفق / rate limit / timeout
  - Model پیش‌فرض/configured: qwen/qwen3.8-max:free (قابل override با AI_MODEL؛ شناسه باید در کاتالوگ xKiro موجود و برای حساب قابل استفاده باشد)
```

وضعیت اتصال (بروزرسانی Step 3):

```text
Real AI Provider: Implemented — xKiro (OpenAI-compatible)
Base URL:         https://api.xkiro.com/v1
Provider:         xKiro
Authentication:   API Key via environment variable (AI_API_KEY یا XKIRO_API_KEY)
Model:            qwen/qwen3.8-max:free (قابل override با AI_MODEL؛ مقدار environment بر appsettings اولویت دارد)
Fallback:         qwen/qwen3.5-plus:free (قابل override با AI_FALLBACK_MODEL؛ فقط برای خطاهای transient)
Mock Provider:    Available (پیش‌فرض؛ مقدار AI_PROVIDER باید xkiro/openai باشد تا provider واقعی فعال شود)
RAG:              Not implemented
```

- **Prompt Builders و generation:** جزئیات prompt، اعتبارسنجی فارسی، اندازه‌گیری token و retry در `SectionGenerationService` و builderهای Application پیاده‌سازی شده‌اند. مدل اصلی تنظیم‌شده `qwen/qwen3.8-max:free` و fallback `qwen/qwen3.5-plus:free` هستند (قابل override با `AI_MODEL` و `AI_FALLBACK_MODEL`). fallback حداکثر یک بار و تنها برای خطاهای گذرا اجرا می‌شود؛ خطای احراز هویت یا شناسه نامعتبر الزاماً failover نمی‌کند. موجودبودن مدل و مجوز حساب باید در کاتالوگ/runtime xKiro تأیید شود.
- **Regeneration (`تولید مجدد`):** رجنیریت یک بخش، هشی فشرده از خروجی قبلی را فقط به‌عنوان «مرجع تفاوت» به پرامپت اضافه می‌کند (`RegenerationInfo` در `GenerationContext`؛ بلاک مشترک در `PromptContextBuilder.AppendRegenerationBlock`؛ ساخت در `GenerationCoordinator.BuildRegeneration`) — مدل صریحاً از کپی/پارافریز نسخه‌ی قبلی منع می‌شود و باید رویکرد آموزشی متفاوتی بدهد. کنترل تکراری سبک (Jaccard ≥0.65 + بازاستفاده ≥60٪ خطوط، بدون embedding) در `RegenerationSupport.IsNearDuplicate` با حداکثر یک retry با «توجه ویژه» تنوع، در `SectionGenerationService`. Controller/worker وضعیت درس را قبل از ۲۰۲/اجرا به Generating می‌برند تا polling هرگز رجنیریت را بی‌اثر نبیند؛ در شکست، وضعیت قبلی (Ready برای بسته‌ی کامل، وگرنه Failed) برمی‌گردد و محتوای قبلی دست‌نخورده می‌ماند.
- **AI-related configuration:** بخش `"AI"` در `Api/appsettings.json` (مدل متن اصلی `qwen/qwen3.8-max:free` و fallback `qwen/qwen3.5-plus:free`)؛ متغیرهای محیطی `AI_PROVIDER`, `AI_API_KEY`, `AI_BASE_URL`, `AI_MODEL`, `AI_FALLBACK_MODEL` اولویت دارند (`Infrastructure/DependencyInjection.cs`). برای xKiro، provider در تنظیم فعلی `xkiro` است و کلید از محیط/Secret Manager خوانده می‌شود. تولید تصویر مسیر مستقل دارد: provider اصلی `xkiro`، مدل `sensenova/sensenova-u1.5-lite` و کلید جداگانه اختیاری است (در نبود آن کلید متن به‌کار می‌رود). fallback اختیاری `pollinations` (بدون کلید، پیش‌فرض `sana`) در صورت خطای گذرای provider اصلی یا گذشتن از مهلت تلاش اول (`AI_IMAGE_FALLBACK_PRIMARY_TIMEOUT_SECONDS`، پیش‌فرض ۹۰ ثانیه) یک بار اجرا می‌شود؛ خطای غیرگذرا و لغو کاربر هرگز fallback نمی‌کند. نشانی fallback از `AI_IMAGE_FALLBACK_BASE_URL`/appsettings می‌آید و `AI_BASE_URL` را به ارث نمی‌برد. هیچ پرامپت یا URL لاگ نمی‌شود و هزینهٔ آن `Unknown` ثبت می‌شود. شناسه و مجازبودن مدل‌ها باید در کاتالوگ و حساب runtime بررسی شود.

### Token accounting and output control (CR1–CR5)

```text
PromptBuilder (MaxOutputTokens per section)
   → SectionGenerationService (AiRequest.MaxTokens + temperature per section)
      → IAIProvider.CompleteAsync  (no dependency on a concrete gateway)
         → OpenAiCompatibleProvider → {usage, model, finish_reason}
            → AiResponse → AiCallMetrics (aggregated across attempts)
               → GenerationCoordinator → IUsageService.CompleteReservationAsync
                  → UsageEvents (tokens, provider, model, cost, attempts, duration)
```

- `AiCallMetrics` تنها مسیر اندازهگیری است؛ providers جدید فقط `AiResponse` را پر میکنند و نیازی به سرویس Accountinger جداگانه نیست.
- سقف خروجی هر بخش از ثابت `MaxOutputTokens` همان Prompt Builder خوانده میشود و در `OpenAiCompatibleProvider` با `AI:MaxTokens` محدود میشود (`Math.Min`). مدل/قیمتها وابسته به xKiro نیستند.
- آزمایش کنترلشده (۲۲ نوامبر ۲۰۲۶، xKiro / مدل اصلی آن زمان `stealth/big-pickle` که اکنون از کاتالوگ حذف شده، بدون لاگ کردن محتوای پرامپت): با `max_tokens=2000`، پاسخ `completion_tokens=2000` و `finish_reason=length` برگشت؛ با `max_tokens=50`، دقیقاً ۵۰ توکن. بنابراین **رفتار فعلی گیتوی سقف را رعایت میکند** و علت اعداد تاریخیِ بزرگتر از سقف در لاگهای مصرف قدیمی تأییدنشده باقی است. اکنون `Model` و `FinishReason` و `RequestedMaxTokens` ثبت میشوند تا علت قابل تشخیص باشد.
- هزینه از جدول `AI:Pricing:Models` محاسبه میشود و در نبود قیمت، صریحاً `Unknown` است.
## Dependency Injection

`Infrastructure/DependencyInjection.AddTeachingAssistantInfrastructure`:
- `AddDbContext<AppDbContext>` (SQLite)
- `IAIProvider` → Mock (singleton) یا OpenAI-compatible (`AddHttpClient`) بر اساس config
- Repository ها (scoped)، سرویس‌های Application (scoped)
- `GenerationJobQueue` (singleton) + `GenerationJobWorker` (HostedService)

در `Web/Program.cs`: ثبت کنترلرهای Api با `AddApplicationPart`، `ApiBehaviorOptions` برای خطاهای model-state فارسی، `MadreseAIApiClient` scoped با timeout ۳۰ ثانیه، Response Compression (Brotli/Gzip، فعال برای HTTPS)، cache header برای فایل‌های سرو‌شده با `UseStaticFiles` (`.css/.js/.svg` → `no-cache, must-revalidate`؛ فونت/تصویر → `public, max-age=604800`)؛ assetهای fingerprinted مانند `_framework/*` توسط `MapStaticAssets` کش می‌شوند؛ پاسخ‌های `/api/*` به‌صورت پیش‌فرض `Cache-Control: no-store` دارند؛ و RateLimiting مشترک. `ErrorHandlingMiddleware` بیرونی‌ترین middleware است. در `Api/Program.cs` (standalone): همان RateLimiter مشترک + CORS(5173) + Swagger(dev) + middleware خطا.

Forwarded headers در host وب تنظیم می‌شود: Web در Production وجود حداقل یک مقدار در `ForwardedHeaders:KnownProxies` (IP literal) یا `ForwardedHeaders:KnownNetworks` (CIDR با prefix 1–32/1–128؛ `/0` رد می‌شود) را الزام می‌کند و default loopbackهای framework را پاک می‌کند (Api standalone هنوز ForwardedHeaders ندارد). دریافت هدر forwarded از proxy ناشناخته یا نبود `X-Forwarded-Proto: https` از proxy معتمد، هشدار throttled (حداکثر هر دقیقه یک بار) لاگ می‌کند. `ForwardLimit=1` فقط یک hop را حل می‌کند؛ اگر CDN/proxy دیگری (مثلاً Cloudflare) جلوتر از ingress باشد، IP مرئی کلاینت برای rate limiting همان hop بعدی است و پیش از افزایش `ForwardLimit` باید آدرس آن proxyها هم در allowlist باشند (جزئیات در `docs/deployment-readiness.md`).

## Data Flow (نمونه: تولید کامل)

```text
فرم معلم → CreateLessonRequest → LessonService (validate) → Lessons جدول (Draft, RequestedSections)
        → POST generate → GenerationJobQueue → Worker
        → برای هر بخش: PromptBuilder → MockAIProvider → AiJson → AiResponseValidator
        → LessonPlans/EducationalContents/ClassroomActivities/Quizzes/MediaPrompts (PayloadJson)
        → CompletedSections += code → PackageStatus = Ready
UI: GET /api/lessons/{id} هر ۱.۵s → progress → رندر تب‌ها از همان DTO
ویرایش: PUT sections/{section} → PackageSectionService (validate) → PayloadJson جدید
```

## Current Architecture Diagram

```text
┌─────────────────────────── یک پروسه (Web/Program.cs) ───────────────────────────┐
│                                                                                  │
│  Blazor Server UI (Web/Components)          REST API (Api/Controllers)          │
│   Index / NewLesson / Lessons /              LessonsController / TeacherController│
│   LessonDetail / Profile                            │        ↑                   │
│        │  MadreseAIApiClient (HTTP loopback)        │        │ rate limit "ai"   │
│        └───────────────────────────────────────────►│        │                   │
│                                                     ▼        │                   │
│                              Generation job queue (revision-dependent)             │
│                                                     │                            │
│                              GenerationJobWorker (BackgroundService)             │
│                                                     ▼                            │
│                    GenerationCoordinator → SectionGenerationService              │
│                                            │              │                      │
│                                            │              ▼                      │
│                                            │         IAIProvider                 │
│                                            │      ┌────┴─────────┐               │
│                                            │   MockAIProvider   OpenAiCompatible │
│                                            │   (پیش‌فرض)        (بدون کلید)      │
│                                            ▼                                     │
│                  Repositories → EF Core AppDbContext → SQLite (madreseai.db)     │
└──────────────────────────────────────────────────────────────────────────────────┘
```

## Architecture Decisions (مشاهده‌پذیر در کد)

- **Single-process hosting:** Web کنترلرهای Api را با `AddApplicationPart` میزبانی می‌کند تا MVP با یک دستور اجرا شود.
- **SQLite** برای MVP persistence؛ سوییچ به Provider دیگر فقط با تغییر `UseSqlite`.
- **AI Abstraction:** تولید پشت `IAIProvider` است؛ Mock/OpenAI-compatible قابل تعویض با config.
- **JSON-payload sections:** هر بخش به‌صورت `PayloadJson` ذخیره می‌شود تا تغییر schema بخش‌ها migration لازم نداشته باشد.
- **Background queue:** تولید از HTTP جدا شده تا درخواست‌ها فوری 202 برگردند و UI با polling پیش برود.
- **Persian-first errors:** هم model-state و هم middleware، پیام فارسی برمی‌گردانند؛ استک هرگز لو نمی‌رود.
- **Authentication:** ایمیل/گذرواژه و cookie در کد فعلی پیاده شده؛ recovery خودکار فعال نیست. جزئیات را با revision هدف تطبیق دهید.

## Known Technical Debt

| # | Problem | Location | Impact | Suggested future direction |
| - | ------- | -------- | ------ | -------------------------- |
| 1 | Rate limiting مشترک شد، اما CORS و Swagger فقط در API standalone تعریف می‌شوند | `src/AI.TeachingAssistant.Api/Program.cs` و `src/AI.TeachingAssistant.Web/Program.cs` | تفاوت رفتار بین hostها | تصمیم‌گیری درباره host رسمی و هم‌ترازسازی CORS در صورت نیاز |
| 2 | وضعیت durability صف به revision و migrationهای موجود وابسته است | `Infrastructure/Generation/` و migrations | نسخه tracked و working tree ممکن است تفاوت داشته باشند | تثبیت دامنه انتشار پیش از ادعای durability |
| 3 | `DtoMapper.ToPackageDto` به `GenerationCoordinator.ParseSections` (لایه Services) وابسته است — coupling Mapping→Services | `Application/Mapping/DtoMapper.cs` | تست و استفاده مجدد سخت‌تر | انتقال ParseSections به Domain/util مشترک |
| 4 | header صفحه درس برای چیپ‌های خلاصه، جدا از package یک `GET /api/lessons` کامل می‌زند (فیلدهای Subject/Grade روی DTO بسته نیستند) | `Web/Components/Pages/LessonDetail.razor` | یک call اضافه per load | افزودن فیلدهای درس به `TeachingPackageDto` |
| 5 | پل داخلی Web→API به secret مشترک HMAC نیاز دارد | `Web/Program.cs`, `InternalAssertionHandler`, API middleware | بدون secret، درخواست‌های داده UI موفق نمی‌شوند | پیکربندی secret از User Secrets/env؛ مقدار آن ثبت نشود |
| 6 | ویرایش فقط برای بخش‌های ۱–۴؛ پرامپت تصویر/ویدئو فقط کپی | `PackageSectionService.cs` | محدودیت UX | تعمیم ValidateAndStore به MediaPrompt models |
| 7 | دو Program.cs (Api و Web) تنظیمات موازی دارند و هر دو startup migration اجرا می‌کنند — خطر واگرایی config | `Api/Program.cs`, `Web/Program.cs` | نگهداری دوگانه | استخراج host builder مشترک یا تثبیت یک host پشتیبانی‌شده |
| 8 | پوشش تست HTTP pipeline اکنون شامل health، asset/compression/cache، forwarded headers معتمد/نامعتمد، 429 روی auth/general و no-store و helperهای خطای فارسی است؛ مسیرهای کامل auth/lesson از طریق مرورگر هنوز تست E2E خودکار ندارند | `src/AI.TeachingAssistant.Tests/WebPipelineTests.cs` | ریسک رگرسیون در جریان‌های UI/دیتا | افزودن تست‌های E2E مرورگر در صورت دسترسی به ابزار |
| 9 | `ForwardLimit=1` فقط یک hop forwarded را حل می‌کند؛ اگر Cloudflare/CDN جلوتر از Render باشد، partition key ناشناس ممکن است IP لبه باشد و سهمیه‌ها بین کاربران مشترک شود | `src/AI.TeachingAssistant.Web/Program.cs` (ForwardedHeaders) و `RateLimitingSetup.cs` | 429 زودهنگام روی مسیرهای anonymous؛ نیاز به تأیید زنجیره واقعی ingress | تعیین زنجیره واقعی proxy و allowlist کردن hopها پیش از افزایش `ForwardLimit` |

## Future Architecture Direction

- Real AI Provider: **Implemented in code — xKiro** (از طریق OpenAiCompatibleProvider؛ فعال‌سازی تنظیم‌محور)
- RAG / Teacher Knowledge Base: **Not implemented** (embeddings، vector DB، آپلود PDF — مرحله بعد)
- صف پایدار/recovery و Usage: وضعیت نسخه قابل انتشار را جداگانه تثبیت کنید؛ PostgreSQL؛ password recovery؛ Responses API به‌جای chat/completions (اختیاری)؛ structured output سخت‌گیرانه‌تر (response_format json_schema)
