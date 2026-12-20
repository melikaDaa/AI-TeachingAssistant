using Xunit;

namespace AI.TeachingAssistant.Tests;

/// <summary>
/// HTTP pipeline tests spin up full hosts with temporary SQLite files; run them serially
/// with respect to each other/other collections to avoid shared process-level state races.
/// </summary>
[CollectionDefinition("WebPipeline", DisableParallelization = true)]
public sealed class WebPipelineCollection;
