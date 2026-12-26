using AI.TeachingAssistant.Application.Ai;
using AI.TeachingAssistant.Application.Common;
using AI.TeachingAssistant.Application.Services;
using AI.TeachingAssistant.Application.Interfaces;
using AI.TeachingAssistant.Domain.Entities;
using AI.TeachingAssistant.Domain.Models;
using Microsoft.Extensions.Logging;

namespace AI.TeachingAssistant.Application.Services;

/// <summary>
/// Orchestrates AI generation. Every section is generated and persisted independently, so a
/// failure or a regenerate request for one section never touches the others.
/// </summary>
public class GenerationCoordinator
{
    private readonly SectionGenerationService _sections;
    private readonly ILessonRepository _lessons;
    private readonly ITeachingPackageRepository _packages;
    private readonly ITeacherRepository _teachers;
    private readonly IImageProvider _images;
    private readonly IImageStore _imageStore;
    private readonly ILogger<GenerationCoordinator> _logger;
    private readonly ICurrentTeacher _currentTeacher;
    private readonly IUsageService? _usage;
    public string UsageRequestKey { get; set; } = Guid.NewGuid().ToString("N");
    public long JobId { get; set; }
    public string JobOwnerId { get; set; } = string.Empty;
    public long JobFencingToken { get; set; }
    public Func<CancellationToken, Task<bool>>? Heartbeat { get; set; }
    public Func<CancellationToken, Task<bool>>? CanCommit { get; set; }
    public Func<CancellationToken, Task>? RequireOwnership { get; set; }
    public Func<CancellationToken, Task<bool>>? IsCurrentOwner { get; set; }
    private AiCallMetrics _metrics = new();
    private bool _deferRegenerationAccounting;
    private readonly List<(AiCallMetrics Metrics, bool Succeeded)> _deferredRegenerationMetrics = [];

    public GenerationCoordinator(
        SectionGenerationService sections,
        ILessonRepository lessons,
        ITeachingPackageRepository packages,
        ITeacherRepository teachers,
        IImageProvider images,
        IImageStore imageStore,
        ILogger<GenerationCoordinator> logger,
        ICurrentTeacher currentTeacher,
        IUsageService? usage = null)
    {
        _sections = sections;
        _lessons = lessons;
        _packages = packages;
        _teachers = teachers;
        _images = images;
        _imageStore = imageStore;
        _logger = logger;
        _currentTeacher = currentTeacher;
        _usage = usage;
    }

    /// <summary>
    /// Generates one section. Used by the per-section regenerate endpoint/job (default) and
    /// by <see cref="GeneratePackageAsync"/> (which passes <c>isSingleSectionJob: false</c>
    /// so the package run itself governs the lesson status).
    /// </summary>
    public async Task<Result<TeachingPackage>> GenerateSectionAsync(int lessonId, int sectionType, CancellationToken ct = default, bool isSingleSectionJob = true)
    {
        var lesson = await _lessons.GetForTeacherAsync(lessonId, _currentTeacher.TeacherId, includePackage: true, ct);
        if (lesson is null) return Result<TeachingPackage>.Failure("درس یافت نشد.");

        var teacher = await _teachers.GetByIdAsync(_currentTeacher.TeacherId, ct);
        if (teacher is null)
            return Result<TeachingPackage>.Failure("ابتدا پروفایل معلم را تکمیل کنید.");

        var package = lesson.Package ?? await CreatePackageAsync(lesson, ct);
        var usageOperation = UsageOperation(sectionType);
        var isRegeneration = IsExistingSection(package, sectionType);
        if (isRegeneration) usageOperation = "regenerate";

        // Observable regeneration (PART 18): the lesson must read as Generating before the
        // AI call starts, so pollers never mistake a regenerate for an instant no-op. The
        // controller usually flipped it before enqueueing; this also covers direct callers.
        if (lesson.PackageStatus is not PackageStatus.Generating)
        {
            lesson.PackageStatus = PackageStatus.Generating;
            await _lessons.UpdateAsync(lesson, ct);
        }

        var ctx = new GenerationContext(
            teacher,
            lesson,
            sectionType,
            BuildSharedContext(package, sectionType),
            BuildRegeneration(package, sectionType));

        _metrics = new AiCallMetrics();
        _sections.MetricsReported += OnMetrics;
        void OnMetrics(AiCallMetrics metrics) => _metrics = metrics;
        // Usage records are attributable to the lesson and (for background runs) the durable job.
        AiCallMetrics ScopedMetrics() => _metrics with
        {
            LessonId = lessonId,
            GenerationJobId = JobId > 0 ? JobId : null,
            Operation = UsageOperation(sectionType),
        };
        var sectionUsageKey = UsageRequestKey + ":" + usageOperation;
        if (_deferRegenerationAccounting && usageOperation == "regenerate")
            sectionUsageKey = UsageRequestKey + ":regenerate";
        if (Heartbeat is not null && !await Heartbeat(ct))
            return Result<TeachingPackage>.Failure("مالکیت این عملیات تغییر کرده است؛ نتیجه ذخیره نشد.");

        var sectionResult = Result<bool>.Failure("تولید درس لغو شد.");
        var imageOutcomes = ImageOutcomeCounts.Empty;
        try
        {
            sectionResult = sectionType switch
            {
                ContentTypes.LessonPlan => await GenerateAndStoreAsync(package, async p =>
                {
                    var r = await _sections.GenerateLessonPlanAsync(ctx, ct);
                    if (!r.Ok) return Result<string?>.Failure(r.Error!);
                    p.LessonPlan = new LessonPlan { TeachingPackageId = p.Id, PayloadJson = PayloadJson.Serialize(r.Value!), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
                    return Result<string?>.Success(null);
                }),
                ContentTypes.EducationalContent => await GenerateAndStoreAsync(package, async p =>
                {
                    var r = await _sections.GenerateEducationalContentAsync(ctx, ct);
                    if (!r.Ok) return Result<string?>.Failure(r.Error!);
                    p.EducationalContent = new EducationalContent { TeachingPackageId = p.Id, PayloadJson = PayloadJson.Serialize(r.Value!), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
                    return Result<string?>.Success(null);
                }),
                ContentTypes.Activity => await GenerateAndStoreAsync(package, async p =>
                {
                    var r = await _sections.GenerateActivityAsync(ctx, ct);
                    if (!r.Ok) return Result<string?>.Failure(r.Error!);
                    p.Activity = new ClassroomActivity { TeachingPackageId = p.Id, PayloadJson = PayloadJson.Serialize(r.Value!), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
                    return Result<string?>.Success(null);
                }),
                ContentTypes.Quiz => await GenerateAndStoreAsync(package, async p =>
                {
                    var r = await _sections.GenerateQuizAsync(ctx, ct);
                    if (!r.Ok) return Result<string?>.Failure(r.Error!);
                    p.Quiz = new Quiz { TeachingPackageId = p.Id, PayloadJson = PayloadJson.Serialize(r.Value!), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
                    return Result<string?>.Success(null);
                }),
                ContentTypes.ImagePrompt => await GenerateAndStoreAsync(package, async p =>
                {
                    var r = await _sections.GenerateImagePromptsAsync(ctx, ct);
                    if (!r.Ok) return Result<string?>.Failure(r.Error!);
                    imageOutcomes = await RenderImagesAsync(r.Value!, lesson.Id, ct);
                    p.MediaPrompts.RemoveAll(m => m.Kind == MediaPromptKind.Image);
                    var i = 1;
                    foreach (var img in r.Value!)
                    {
                        p.MediaPrompts.Add(new MediaPrompt
                        {
                            TeachingPackageId = p.Id,
                            Kind = MediaPromptKind.Image,
                            Title = $"تصویر {ToPersianDigits(i)}",
                            PayloadJson = PayloadJson.Serialize(img),
                            CreatedAt = DateTime.UtcNow,
                            UpdatedAt = DateTime.UtcNow,
                        });
                        i++;
                    }
                    return Result<string?>.Success(null);
                }),
                ContentTypes.VideoPrompt => await GenerateAndStoreAsync(package, async p =>
                {
                    var r = await _sections.GenerateVideoPromptAsync(ctx, ct);
                    if (!r.Ok) return Result<string?>.Failure(r.Error!);
                    p.MediaPrompts.RemoveAll(m => m.Kind == MediaPromptKind.Video);
                    p.MediaPrompts.Add(new MediaPrompt
                    {
                        TeachingPackageId = p.Id,
                        Kind = MediaPromptKind.Video,
                        Title = "ویدئوی آموزشی",
                        PayloadJson = PayloadJson.Serialize(r.Value!),
                        CreatedAt = DateTime.UtcNow,
                        UpdatedAt = DateTime.UtcNow,
                    });
                    return Result<string?>.Success(null);
                }),
                _ => Result<bool>.Failure("نوع محتوای نامعتبر است."),
            };
        }
        catch (OperationCanceledException)
        {
            // Keep the default failure result so the finally block still records whatever the
            // provider already consumed before the cancellation arrived.
            throw;
        }
        catch (Exception ex)
        {
            // A bug in one section must never kill the whole worker run; record it as a
            // section failure so the teacher sees a Persian message and can retry.
            _logger.LogError(ex, "Unexpected error while generating section {Section} for lesson {LessonId}", sectionType, lessonId);
            sectionResult = Result<bool>.Failure("خطای غیرمنتظره در تولید این بخش رخ داد. لطفاً دوباره تلاش کنید.");
        }
        finally
        {
            _sections.MetricsReported -= OnMetrics;
            // High-1: capture provider metrics on EVERY exit path — including cancellation and
            // unexpected exceptions — so the aggregate reservation never loses real consumption.
            if (_deferRegenerationAccounting && usageOperation == "regenerate")
                _deferredRegenerationMetrics.Add((ScopedMetrics(), sectionResult.Ok));
        }

        if (Heartbeat is not null && !await Heartbeat(ct))
            return Result<TeachingPackage>.Failure("مهلت مالکیت عملیات پایان یافت؛ نتیجه ذخیره نشد.");

        if (RequireOwnership is not null) await RequireOwnership(ct);

            if (!sectionResult.Ok)
            {
                if (sectionType == ContentTypes.ImagePrompt && imageOutcomes.Generated > 0 && _usage is not null
                    && !(_deferRegenerationAccounting && usageOperation == "regenerate"))
                    await _usage.CompleteReservationAsync(_currentTeacher.TeacherId, usageOperation, sectionUsageKey, false,
                        metrics: ScopedMetrics(), ct: ct, imageCount: imageOutcomes.Generated,
                        imageRequestedCount: imageOutcomes.Requested, imageGeneratedCount: imageOutcomes.Generated,
                        imageStoredCount: imageOutcomes.Stored, imageStorageFailedCount: imageOutcomes.StorageFailed);
            // A failed section still consumed provider tokens on its attempts; record that
            // consumption instead of deleting the reservation, so cost is never invisible.
            if (!(_deferRegenerationAccounting && usageOperation == "regenerate") && _usage is not null)
                await _usage.CompleteReservationAsync(_currentTeacher.TeacherId, usageOperation,
                    sectionUsageKey, false, metrics: ScopedMetrics(), ct: ct);
            lesson.LastError = sectionResult.Error;
            if (isSingleSectionJob)
            {
                // A failed standalone regenerate must never leave a forever-"generating"
                // spinner (PART 18): content is unchanged, so a package that is complete
                // without this section stays Ready (error is shown), otherwise Failed.
                var completeWithoutThis = ParseSections(lesson.RequestedSections)
                    .Where(s => s != sectionType)
                    .All(s => package.CompletedSections.Contains(s.ToString()));
                lesson.PackageStatus = completeWithoutThis ? PackageStatus.Ready : PackageStatus.Failed;
            }
            await _lessons.UpdateAsync(lesson, ct);
            _logger.LogWarning("Section {Section} generation failed for lesson {LessonId}: {Error}", sectionType, lessonId, sectionResult.Error);
            return Result<TeachingPackage>.Failure(sectionResult.Error!);
        }

        if (RequireOwnership is not null) await RequireOwnership(ct);
        lesson.LastError = null;
        if (!(_deferRegenerationAccounting && usageOperation == "regenerate") && _usage is not null)
                await _usage.CompleteReservationAsync(_currentTeacher.TeacherId, usageOperation,
                    sectionUsageKey, true, metrics: ScopedMetrics(), ct: ct,
                imageCount: sectionType == ContentTypes.ImagePrompt ? imageOutcomes.Generated : 0,
                imageRequestedCount: sectionType == ContentTypes.ImagePrompt ? imageOutcomes.Requested : null,
                imageGeneratedCount: sectionType == ContentTypes.ImagePrompt ? imageOutcomes.Generated : null,
                imageStoredCount: sectionType == ContentTypes.ImagePrompt ? imageOutcomes.Stored : null,
                imageStorageFailedCount: sectionType == ContentTypes.ImagePrompt ? imageOutcomes.StorageFailed : null);
        MarkSectionCompleted(lesson, package, sectionType);
        if (isSingleSectionJob && lesson.PackageStatus == PackageStatus.Generating)
        {
            // Standalone job with requested sections still missing: no job will follow, so
            // the package is idle again. Ready mirrors the partial-generation semantics.
            lesson.PackageStatus = PackageStatus.Ready;
        }
        if (CanCommit is not null && !await CanCommit(ct))
            return Result<TeachingPackage>.Failure("مالکیت این عملیات تغییر کرده است؛ نتیجه ذخیره نشد.");
        if (RequireOwnership is not null) await RequireOwnership(ct);
        await _lessons.UpdateAsync(lesson, ct);
        await _packages.UpdateAsync(package, ct);

        _logger.LogInformation("Section {Section} generated for lesson {LessonId}", sectionType, lessonId);
        return Result<TeachingPackage>.Success(package);
    }

    /// <summary>Generates all requested sections sequentially, persisting each one as it completes.</summary>
    public async Task<Result<TeachingPackage>> GeneratePackageAsync(int lessonId, CancellationToken ct = default)
    {
        var lesson = await _lessons.GetForTeacherAsync(lessonId, _currentTeacher.TeacherId, includePackage: true, ct);
        if (lesson is null) return Result<TeachingPackage>.Failure("درس یافت نشد.");

        var requested = ParseSections(lesson.RequestedSections);
        var regenerationSections = requested.Where(s => IsExistingSection(lesson.Package ?? new TeachingPackage(), s)).ToArray();
        // A package's admission contract uses this exact discovered set. Only defer
        // accounting when that aggregate reservation exists; legacy/direct invocations
        // without a reservation are still recorded section-by-section.
        var aggregateRegeneration = regenerationSections.Length > 0 && _usage is not null &&
            await _usage.HasReservationAsync(_currentTeacher.TeacherId, "regenerate", UsageRequestKey + ":regenerate", ct);
        _deferredRegenerationMetrics.Clear();
        _deferRegenerationAccounting = aggregateRegeneration;
        lesson.PackageStatus = PackageStatus.Generating;
        lesson.LastError = null;
        await _lessons.UpdateAsync(lesson, ct);

        var firstError = (string?)null;
        try
        {
            foreach (var section in requested)
            {
                ct.ThrowIfCancellationRequested();
                var result = await GenerateSectionAsync(lessonId, section, ct, isSingleSectionJob: false);
                if (!result.Ok) firstError ??= result.Error;
            }
        }
        catch (OperationCanceledException)
        {
            firstError = "تولید درس لغو شد.";
            throw;
        }
        finally
        {
            _deferRegenerationAccounting = false;
            if (_usage is not null && aggregateRegeneration)
            {
                var regenerations = _deferredRegenerationMetrics;
                var combined = new AiCallMetrics(
                    PromptTokens: regenerations.Sum(x => x.Metrics.PromptTokens),
                    CompletionTokens: regenerations.Sum(x => x.Metrics.CompletionTokens),
                    TotalTokens: regenerations.Sum(x => x.Metrics.TotalTokens),
                    Attempts: regenerations.Sum(x => x.Metrics.Attempts),
                    DurationMs: regenerations.Sum(x => x.Metrics.DurationMs),
                    Provider: CombineMetricValues(regenerations.Select(x => x.Metrics.Provider)),
                    Model: CombineMetricValues(regenerations.Select(x => x.Metrics.Model)),
                    LessonId: lessonId, GenerationJobId: JobId > 0 ? JobId : null,
                    Operation: "regenerate")
                {
                    // A section cancelled before its first provider attempt has no measurement:
                    // never emit a synthetic zero-token entry that would poison mixed-model cost.
                    ModelUsage = regenerations.Where(x => x.Metrics.Attempts > 0).SelectMany(x => x.Metrics.ModelUsage.Count > 0
                        ? x.Metrics.ModelUsage
                        : [new AiModelUsage(x.Metrics.Provider, x.Metrics.Model, x.Metrics.PromptTokens,
                            x.Metrics.CompletionTokens, x.Metrics.TotalTokens)]).ToArray()
                };
                // Partial success still consumes actual work: charge policy units for each
                // successful regenerated section while preserving all observed metrics.
                var successfulCount = regenerations.Count(x => x.Succeeded);
                await _usage.CompleteReservationAsync(_currentTeacher.TeacherId, "regenerate",
                    UsageRequestKey + ":regenerate", successfulCount > 0, combined with { Operation = "regenerate" },
                    CancellationToken.None,
                    completedUnits: successfulCount * Math.Max(0, _usage.RegenerateUnits));
            }
        }

        if (firstError is not null)
        {
            var current = await _lessons.GetForTeacherAsync(lessonId, _currentTeacher.TeacherId, includePackage: true, ct);
            if (current is not null)
            {
                current.PackageStatus = PackageStatus.Failed;
                current.LastError = firstError;
                await _lessons.UpdateAsync(current, ct);
            }
            return Result<TeachingPackage>.Failure(firstError);
        }

            var done = await _lessons.GetForTeacherAsync(lessonId, _currentTeacher.TeacherId, includePackage: true, ct);
        if (done is not null)
        {
            done.PackageStatus = PackageStatus.Ready;
            done.LastError = null;
            await _lessons.UpdateAsync(done, ct);
        }

        var package = done?.Package;
        return package is null
            ? Result<TeachingPackage>.Failure("محتوای تولیدشده ذخیره نشد.")
            : Result<TeachingPackage>.Success(package);
    }

    private static bool IsExistingSection(TeachingPackage package, int sectionType) => sectionType switch
    {
        ContentTypes.LessonPlan => package.LessonPlan is not null,
        ContentTypes.EducationalContent => package.EducationalContent is not null,
        ContentTypes.Activity => package.Activity is not null,
        ContentTypes.Quiz => package.Quiz is not null,
        ContentTypes.ImagePrompt => package.MediaPrompts.Any(x => x.Kind == MediaPromptKind.Image),
        ContentTypes.VideoPrompt => package.MediaPrompts.Any(x => x.Kind == MediaPromptKind.Video),
        _ => false
    };

    private static string? CombineMetricValues(IEnumerable<string?> values)
    {
        var distinct = values.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return distinct.Length == 0 ? null : string.Join(",", distinct);
    }

    /// <summary>
    /// Distills the sections already stored on the package into the compact shared context
    /// (§7/§8): plan → objectives + class flow; content → key concepts. The full earlier
    /// output is never copied into later prompts. Returns null for the lesson plan itself
    /// and when no plan exists yet, so per-section regenerate stays independent.
    /// </summary>
    private static SharedLessonContext? BuildSharedContext(TeachingPackage package, int sectionType)
    {
        if (sectionType == ContentTypes.LessonPlan) return null;

        var planPayload = package.LessonPlan?.PayloadJson;
        var plan = planPayload is null ? null : PayloadJson.Deserialize<LessonPlanModel>(planPayload);
        if (plan is null) return null;

        var shared = SharedLessonContext.FromPlan(plan);
        if (sectionType == ContentTypes.EducationalContent) return shared;

        var contentPayload = package.EducationalContent?.PayloadJson;
        var content = contentPayload is null ? null : PayloadJson.Deserialize<EducationalContentModel>(contentPayload);
        return content is null ? shared : shared.WithContent(content);
    }

    /// <summary>
    /// Wraps the currently stored section payload as a regeneration difference-reference
    /// (PART 2/3). Null on first generation, so normal generation prompts are unchanged.
    /// </summary>
    private static RegenerationInfo? BuildRegeneration(TeachingPackage package, int sectionType) => sectionType switch
    {
        ContentTypes.LessonPlan => RegenerationSupport.Build(package.LessonPlan?.Model, sectionType),
        ContentTypes.EducationalContent => RegenerationSupport.Build(package.EducationalContent?.Model, sectionType),
        ContentTypes.Activity => RegenerationSupport.Build(package.Activity?.Model, sectionType),
        ContentTypes.Quiz => RegenerationSupport.Build(package.Quiz?.Model, sectionType),
        ContentTypes.ImagePrompt => RegenerationSupport.Build(
            package.MediaPrompts.Where(m => m.Kind == MediaPromptKind.Image).Select(m => m.ImageModel).Where(m => m is not null).ToList(), sectionType),
        ContentTypes.VideoPrompt => RegenerationSupport.Build(
            package.MediaPrompts.FirstOrDefault(m => m.Kind == MediaPromptKind.Video)?.VideoModel, sectionType),
        _ => null,
    };

    /// <summary>
    /// Runs the store delegate for one section. A failed generation (Result.Failure) is returned as
    /// a failure here — never dereference <c>r.Value</c> before checking <c>r.Ok</c>.
    /// </summary>
    private async Task<Result<bool>> GenerateAndStoreAsync(TeachingPackage package, Func<TeachingPackage, Task<Result<string?>>> store)
    {
        var result = await store(package);
        return result.Ok
            ? Result<bool>.Success(true)
            : Result<bool>.Failure(result.Error!);
    }

    /// <summary>
    /// Best-effort image rendering for the generated prompts. Runs only when an image provider
    /// is configured. A per-image failure is logged and skipped so the section (whose prompts
    /// are still valuable and copyable) never fails because a picture could not be drawn.
    /// </summary>
    private sealed record ImageOutcomeCounts(int Requested, int Generated, int Stored, int StorageFailed)
    {
        public static ImageOutcomeCounts Empty { get; } = new(0, 0, 0, 0);
    }

    private async Task<ImageOutcomeCounts> RenderImagesAsync(List<ImagePromptModel> prompts, int lessonId, CancellationToken ct)
    {
        if (!_images.IsEnabled) return ImageOutcomeCounts.Empty;

        var limit = Math.Min(prompts.Count, _images.MaxImagesPerSection);
        var generated = 0;
        var stored = 0;
        var storageFailed = 0;
        for (var i = 0; i < limit; i++)
        {
            var prompt = prompts[i];
            var reservationKey = UsageReservationKeys.Image(UsageRequestKey, i);
            if (string.IsNullOrWhiteSpace(prompt.FinalPrompt))
            {
                await ReleaseUnusedImageReservationAsync(lessonId, reservationKey, ct);
                continue;
            }

            var reservationAdmitted = false;
            var reservationFinalized = false;
            try
            {
                if (IsCurrentOwner is not null && !await IsCurrentOwner(ct)) throw new InvalidOperationException("Job lease was lost before image provider call.");
                if (_usage is not null)
                {
                    if (!await _usage.IsEnabledAsync(_currentTeacher.TeacherId, "image", reservationKey, ct)) continue;
                    reservationAdmitted = true;
                }
                var image = await _images.GenerateAsync(new ImageGenerationRequest(prompt.FinalPrompt), ct);
                generated += Math.Max(1, image.Usage?.ImageCount ?? 1);
                var imageUsage = image.Usage;
                var metrics = new AiCallMetrics(
                    PromptTokens: imageUsage?.PromptTokens ?? 0,
                    CompletionTokens: imageUsage?.CompletionTokens ?? 0,
                    TotalTokens: imageUsage?.TotalTokens ?? 0,
                    Attempts: 1,
                    Provider: image.Provider ?? _images.Name,
                    Model: image.Model,
                    LessonId: lessonId,
                    GenerationJobId: JobId);
                try
                {
                    prompt.ImageUrl = await _imageStore.SaveAsync(image.Data, image.ContentType, ct);
                    stored++;
                }
                catch
                {
                    storageFailed++;
                    if (_usage is not null)
                    {
                        await _usage.CompleteReservationAsync(_currentTeacher.TeacherId, "image", reservationKey, true,
                            metrics, ct, imageCount: Math.Max(1, imageUsage?.ImageCount ?? 1),
                            providerCostMicros: imageUsage?.ProviderCostMicros,
                            costStatus: imageUsage?.CostStatus ?? "Unknown", imageOperation: true,
                            imageRequestedCount: 1, imageGeneratedCount: Math.Max(1, imageUsage?.ImageCount ?? 1),
                            imageStoredCount: 0, imageStorageFailedCount: Math.Max(1, imageUsage?.ImageCount ?? 1));
                        reservationFinalized = true;
                    }
                    throw;
                }
                prompt.ImageGeneratedAt = DateTime.UtcNow;
                if (_usage is not null)
                {
                    await _usage.CompleteReservationAsync(_currentTeacher.TeacherId, "image", reservationKey, true,
                        metrics, ct, imageCount: Math.Max(1, imageUsage?.ImageCount ?? 1),
                        providerCostMicros: imageUsage?.ProviderCostMicros,
                        costStatus: imageUsage?.CostStatus ?? "Unknown", imageOperation: true,
                        imageRequestedCount: 1, imageGeneratedCount: Math.Max(1, imageUsage?.ImageCount ?? 1),
                        imageStoredCount: 1, imageStorageFailedCount: 0);
                    reservationFinalized = true;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Finalize only this slot's admission; a previous successful image must not
                // suppress the failure record of a later slot.
                if (_usage is not null && reservationAdmitted && !reservationFinalized &&
                    await _usage.IsEnabledAsync(_currentTeacher.TeacherId, "image", reservationKey, ct))
                    await _usage.CompleteReservationAsync(_currentTeacher.TeacherId, "image", reservationKey, false,
                        new AiCallMetrics(Attempts: 1, Provider: _images.Name, LessonId: lessonId, GenerationJobId: JobId), ct,
                        imageCount: 0, costStatus: "Unknown", imageOperation: true, imageRequestedCount: 1,
                        imageGeneratedCount: 0, imageStoredCount: 0, imageStorageFailedCount: 0);
                _logger.LogWarning(ex, "Image rendering failed for prompt {Index}", i + 1);
            }
        }

        // Reserved slots that no prompt consumed (fewer prompts than the configured limit or a
        // zero limit) must not hold the teacher's image quota until lease reconciliation.
        // Also covers admission rows for slots beyond the provider's own limit (admission
        // reserved more slots than the provider renders).
        if (_usage is not null)
        {
            var i = limit;
            while (await _usage.HasPendingReservationAsync(_currentTeacher.TeacherId, "image", UsageReservationKeys.Image(UsageRequestKey, i), ct))
            {
                await ReleaseUnusedImageReservationAsync(lessonId, UsageReservationKeys.Image(UsageRequestKey, i), ct);
                i++;
            }
        }

        return new ImageOutcomeCounts(limit, generated, stored, storageFailed);
    }

    private async Task ReleaseUnusedImageReservationAsync(int lessonId, string reservationKey, CancellationToken ct)
    {
        if (_usage is null) return;
        try
        {
            await _usage.ReleaseReservationAsync(_currentTeacher.TeacherId, "image", reservationKey, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to release unused image reservation for lesson {LessonId}", lessonId);
        }
    }

    private static string UsageOperation(int sectionType) => sectionType switch
    {
        ContentTypes.LessonPlan => "lesson-plan", ContentTypes.EducationalContent => "content",
        ContentTypes.Activity => "activity", ContentTypes.Quiz => "quiz",
        ContentTypes.ImagePrompt => "image-prompt", ContentTypes.VideoPrompt => "video-prompt", _ => "other"
    };

    private async Task<TeachingPackage> CreatePackageAsync(Lesson lesson, CancellationToken ct)
    {
        var package = new TeachingPackage
        {
            LessonId = lesson.Id,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        await _packages.AddAsync(package, ct);
        lesson.Package = package;
        return package;
    }

    private static void MarkSectionCompleted(Lesson lesson, TeachingPackage package, int sectionType)
    {
        var code = sectionType.ToString();
        if (!package.CompletedSections.Contains(code))
            package.CompletedSections = package.CompletedSections.Append(code).ToArray();

        if (lesson.PackageStatus is PackageStatus.Generating or PackageStatus.Draft or PackageStatus.Failed)
        {
            lesson.PackageStatus = ParseSections(lesson.RequestedSections)
                .All(s => package.CompletedSections.Contains(s.ToString()))
                ? PackageStatus.Ready
                : PackageStatus.Generating;
        }

        // A manual regenerate of a missing section effectively runs a mini-package run:
        // if everything requested is now present, the package is Ready.
        if (lesson.PackageStatus == PackageStatus.Generating && package.CompletedSections.Length == 0)
            lesson.PackageStatus = PackageStatus.Draft;

        package.UpdatedAt = DateTime.UtcNow;
    }

    internal static List<int> ParseSections(string stored)
    {
        var parsed = stored
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => int.TryParse(s, out var n) ? n : -1)
            .Where(n => n > 0)
            .Distinct()
            .ToList();
        return parsed.Count == 0 ? ContentTypes.AllSections.ToList() : parsed;
    }

    private static string ToPersianDigits(int value)
    {
        var digits = "۰۱۲۳۴۵۶۷۸۹";
        return string.Concat(value.ToString().Select(d => digits[d - '0']));
    }
}
