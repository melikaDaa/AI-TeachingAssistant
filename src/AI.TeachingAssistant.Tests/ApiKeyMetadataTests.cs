using AI.TeachingAssistant.Infrastructure;
using Xunit;

namespace AI.TeachingAssistant.Tests;

public class ApiKeyMetadataTests
{
    [Fact]
    public void CleanKeyIsPreservedAndHasNoControlCharacters()
    {
        var result = DependencyInjection.ResolveApiKey("clean-key", null, null);
        Assert.Equal("clean-key", result.Value);
        Assert.Equal("AI_API_KEY", result.Source);
        Assert.Equal(9, result.Length);
        Assert.False(result.Empty);
        Assert.Equal("none", result.CrPositions);
        Assert.Equal("none", result.LfPositions);
    }

    [Theory]
    [InlineData("\rkey", "start")]
    [InlineData("key\r", "end")]
    [InlineData("ke\ry", "inside")]
    public void ReportsCrPositionWithoutChangingValue(string key, string expected)
    {
        var result = DependencyInjection.ResolveApiKey(key, null, null);
        Assert.Equal(key, result.Value);
        Assert.Equal(expected, result.CrPositions);
    }

    [Theory]
    [InlineData("\nkey", "start")]
    [InlineData("key\n", "end")]
    [InlineData("ke\ny", "inside")]
    public void ReportsLfPositionWithoutChangingValue(string key, string expected)
    {
        var result = DependencyInjection.ResolveApiKey(key, null, null);
        Assert.Equal(key, result.Value);
        Assert.Equal(expected, result.LfPositions);
    }

    [Theory]
    [InlineData(null, null, null, "none", true)]
    [InlineData("", "", "", "none", true)]
    public void ReportsMissingOrEmptyKey(string? generic, string? xkiro, string? configured, string source, bool empty)
    {
        var result = DependencyInjection.ResolveApiKey(generic, xkiro, configured);
        Assert.Equal(source, result.Source);
        Assert.Equal(empty, result.Empty);
        Assert.Equal(0, result.Length);
    }

    [Fact]
    public void GenericEnvironmentWinsThenXkiroThenConfiguration()
    {
        Assert.Equal("AI_API_KEY", DependencyInjection.ResolveApiKey("generic", "alias", "configured").Source);
        Assert.Equal("XKIRO_API_KEY", DependencyInjection.ResolveApiKey(null, "alias", "configured").Source);
        Assert.Equal("configuration", DependencyInjection.ResolveApiKey(null, null, "configured").Source);
        Assert.Equal(" \tkey ", DependencyInjection.ResolveApiKey(" \tkey ", null, null).Value);
    }
}
