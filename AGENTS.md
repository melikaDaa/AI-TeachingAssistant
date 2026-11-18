# AGENTS.md

قوانین و زمینه کاری برای هر Agent‌ای که روی این پروژه کار می‌کند. این فایل فقط چیزهایی را ثبت می‌کند که از کد فعلی قابل اثبات هستند.

## Project

**مدرس‌یار (MadreseAI)** — دستیار هوشمند معلم

## Project Status

MVP — فعال و قابل دمو. جریان کامل «ساخت درس → تولید محتوا → مشاهده/ویرایش/کپی/تولید مجدد → ذخیره → تاریخچه» کار می‌کند.

## Product Goal

معلم ایرانی موضوع کلاس خود را می‌دهد و مدرس‌یار بسته آموزشی کامل (طرح درس، محتوای آموزشی، فعالیت کلاسی، آزمون، پرامپت تصویر و ویدئو) را به زبان فارسی و متناسب با پایه/سطح دانش‌آموزان آماده می‌کند. جزئیات در `docs/product.md`.

## Current Technology Stack

- **.NET 9** — ASP.NET Core Clean Architecture با ۵ پروژه:
  - `src/AI.TeachingAssistant.Domain` — Entityها و Modelهای دامنه
  - `src/AI.TeachingAssistant.Application` — DTOs، سرویس‌ها، Prompt Builderها، اعتبارسنجی خروجی AI
  - `src/AI.TeachingAssistant.Infrastructure` — EF Core/SQLite، Repositoryها، AI Providerها، صف تولید
  - `src/AI.TeachingAssistant.Api` — کنترلرهای REST، middleware خطا، rate limiting
  - `src/AI.TeachingAssistant.Web` — Blazor Server ( SSR + Interactive Server )
- **Blazor Server** برای UI (فایل `App.razor` رندر ترکیبی `InteractiveServerRenderMode(prerender: true)` را ثبت می‌کند — صفحات اول SSR می‌شوند و بعد وارد Circuit تعاملی می‌شوند)
- **EF Core 9 + SQLite** (`madreseai.db`)
- **xUnit** برای تست (`src/AI.TeachingAssistant.Tests` — ۹۴ تست)
- فونت **Vazirmatn** از CDN؛ **بدون** کتابخانه UI ثالث (CSS سفارشی در `src/AI.TeachingAssistant.Web/wwwroot/app.css`)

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
- **Mock Provider: Available** — پیش‌فرض (`AI_PROVIDER=mock` یا نامشخص)
- فعال‌سازی xKiro: `AI_PROVIDER=xkiro` + `AI_API_KEY` (یا `XKIRO_API_KEY`)
- **API Key: فقط Environment Variable / Secret Manager** — هرگز در repo، log یا exception
- مدل اصلی پیش‌فرض: `stealth/big-pickle`؛ تنظیم‌شده در `Api/appsettings.json` و قابل override با `AI_MODEL`. مدل جایگزین تنظیم‌شده: `mistralai/mistral-large-2512` و قابل override با `AI_FALLBACK_MODEL`.
- مقادیر environment در runtime بر appsettings اولویت دارند؛ `AI_PROVIDER` نیز باید `xkiro` باشد تا درخواست به provider واقعی برود (در غیر این صورت Mock استفاده می‌شود). Fallback تنها برای خطاهای گذرای دسترس‌پذیری و حداکثر یک بار اجرا می‌شود؛ احراز هویت/مدل نامعتبر ممکن است failover نکند.
- Prompt Builder جدا برای هر بخش در `src/AI.TeachingAssistant.Application/Prompts/`
- خروجی AI با `AiResponseValidator` اعتبارسنجی می‌شود (۱ retry؛ invalid JSON → تلاش دوم → در صورت شکست Failed)
- هر builder پرامپت یک `Temperature` اختصاصی دارد (آزمون 0.3؛ طرح/محتوا 0.7؛ فعالیت/پرامپت‌ها 0.8)؛ بعد از هر بخش، زمینه فشرده‌ای از طرح درس/محتوای همان بسته (`SharedLessonContext`) به پرامپت بخش‌های بعدی تزریق می‌شود؛ کنترل خلوص زبان فارسی (نویسه‌های زبان‌های دیگر / لاتین بیرون از «فارسی (English)»؛ اندازه‌های کاغذ مثل A4 مجازند) و retry خطاهای گذرای Provider نیز در `SectionGenerationService` است؛ مصرف توکن واقعی هر فراخوانی از `usage` گیت‌وی خوانده و لاگ می‌شود (`AiResponse.Usage` + خط `Token usage for …`)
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
- طراحی سیستم فعلی: `docs/design-system.md` — نام کلاس‌های CSS قرارداد صفحات است؛ تغییر نام کلاس یعنی شکستن صفحات

## Backend Rules

- Controller ها نازک هستند؛ منطق در سرویس‌های Application است
- خطاها به‌صورت `ValidationException` (400 با پیام فارسی) یا از `ErrorHandlingMiddleware` (500 عمومی فارسی) — استک‌تریس هرگز به کاربر نمی‌رسد
- تولید محتوا هرگز داخل Controller انجام نمی‌شود؛ همیشه از صف job می‌گذرد
- Endpoint های تولید rate-limited هستند (`"ai"`: 20 درخواست/دقیقه)

## UI/UX Rules

- سبک «AI-First Educational Assistant»: پالت آبی (`#2B4BD8` / `#1E3A9E` / `#EEF2FF`) + بنفش AI (`#7C3AED` / `#F5F0FF`)، فضای سفید زیاد، بدون گرادیان سنگین و انیمیشن اضافه
- CTA اصلی فقط `#2B4BD8`؛ قرمز فقط برای حذف (با تأیید `confirm`)
- هر صفحه «اقدام بعدی واضح» دارد؛ حالت‌های لودینگ/خالی/خطا پیام فارسی دستیارمانند دارند
- جزئیات: `docs/design-system.md`

## Important Constraints

- **Authentication: ایمیل/گذرواژه با کوکی (جزئیات `docs/email-password-auth.md`)** — لاگین/ثبت‌نام با CSRF و rate limit؛ داده‌های هر معلم از طریق پل HMAC داخلی با `teacher_id` جداسازی می‌شود
- **Provider واقعی: xKiro** — فعال‌سازی فقط با env (`AI_PROVIDER=xkiro`)؛ بدون کلید، سیستم روی Mock می‌ماند
- **Secret فقط از Environment/Secret Manager** — هرگز در appsettings، git، log، exception یا frontend؛ `InternalAssertion:Secret` برای پل داخلی الزامی است (بدون آن همه داده‌ها 401/500 می‌شود)
- **PostgreSQL / Redis / RAG / Vector DB / PDF / Google Flow API وجود ندارند**
- Contract های عددی بخش‌ها (`ContentTypes`: 1=طرح درس ... 6=پرامپت ویدئو) قرارداد پایدار API هستند
- Migration های موجود را خراب نکن؛ تغییر schema فقط با migration جدید
- `RequestedSections` ذخیره‌شده روی Lesson مبنای تولید انتخابی و فیلتر تب‌های UI است

## Things Not Implemented Yet

- بازیابی رمز عبور / بازیابی حساب، چند-کاربره بودن پیشرفته و لینک ایمیل-به-حساب (ورود OTP تلفنی موجود ولی غیرفعال است)
- PostgreSQL، Redis، RAG، آپلود PDF (RAG مرحله بعد)
- ویرایش ساختاریافته پرامپت‌های تصویر/ویدئو (فقط کپی ممکن است)
- وضعیت durable بودن صف را برای نسخه قابل انتشار از روی کد و migrationهای همان نسخه تثبیت کن؛ بخش‌های جدید صف در workspace ممکن است هنوز untracked باشند.
- Responses API (فعلاً `/chat/completions` کافی است) و structured output با json_schema

## Development Principles

- قبل از تغییر، کد موجود را بخوان؛ ساختار موجود را دوباره نساز
- Current را با Future قاطی نکن؛ چیزهای پیاده‌نشده را پیاده‌شده گزارش نکن
- بعد از هر تغییر: `dotnet build` + `dotnet test` (۷۳ تست باید سبز شود)
- فلو دمو کامل باید همیشه سالم بماند: Home → ساخت محتوای جدید → فرم → انتخاب محتوا → Generate → مشاهده بسته → ویرایش/کپی/تولید مجدد → درس‌های من → بازگشایی

## Audit Snapshot

> **Historical snapshot:** بخش زیر ثبت وضعیت زمان ممیزی درج‌شده در آن است؛ مرجع وضعیت جاری نیست. برای واقعیت فعلی از بخش‌های بالاتر و کد همان revision استفاده کنید. متن تاریخی حفظ شده است.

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
