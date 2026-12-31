using AI.TeachingAssistant.Infrastructure;
using AI.TeachingAssistant.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AI.TeachingAssistant.Tests;

/// <summary>
/// Connection-string precedence for <see cref="DependencyInjection.ResolveConnectionString"/>:
/// panel/appsettings value → SQLITE_PATH → DATABASE_URL (path form) → development default.
/// Pure in-memory; no network, no process environment mutation.
/// </summary>
public class ConnectionStringResolutionTests
{
    private static IConfiguration Config(string? connectionString) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = connectionString
            })
            .Build();

    [Fact]
    public void Configured_panel_value_wins_over_environment_fallbacks()
    {
        var resolved = DependencyInjection.ResolveConnectionString(
            Config("Data Source=/data/app.db"),
            name => name == "SQLITE_PATH" ? "/app/data/madreseai.db" : null);

        Assert.Equal("Data Source=/data/app.db", resolved);
    }

    [Fact]
    public void Whitespace_configuration_counts_as_unset_and_falls_back_to_sqlite_path()
    {
        // A blank panel variable must never reach UseSqlite("   ") — that silently creates
        // an unnamed on-disk database nobody can find.
        var resolved = DependencyInjection.ResolveConnectionString(
            Config("   "),
            name => name == "SQLITE_PATH" ? "/app/data/madreseai.db" : null);

        Assert.Equal("Data Source=/app/data/madreseai.db", resolved);
    }

    [Fact]
    public void Sqlite_path_wins_over_database_url()
    {
        var resolved = DependencyInjection.ResolveConnectionString(
            Config(null),
            name => name switch
            {
                "SQLITE_PATH" => "/app/data/madreseai.db",
                "DATABASE_URL" => "/data/ignored.db",
                _ => null
            });

        Assert.Equal("Data Source=/app/data/madreseai.db", resolved);
    }

    [Fact]
    public void Database_url_plain_path_form_is_accepted()
    {
        var resolved = DependencyInjection.ResolveConnectionString(
            Config(null),
            name => name == "DATABASE_URL" ? "/data/app.db" : null);

        Assert.Equal("Data Source=/data/app.db", resolved);
    }

    [Fact]
    public void Database_url_in_url_form_is_rejected()
    {
        // postgres://… belongs to another datastore and must never reach the SQLite provider.
        var resolved = DependencyInjection.ResolveConnectionString(
            Config(null),
            name => name == "DATABASE_URL" ? "postgres://user:pass@host/db" : null);

        Assert.Equal("Data Source=madreseai.db", resolved);
    }

    [Fact]
    public void Nothing_configured_yields_the_development_default()
    {
        var resolved = DependencyInjection.ResolveConnectionString(Config(null), _ => null);

        Assert.Equal("Data Source=madreseai.db", resolved);
    }

    [Fact]
    public void Infrastructure_registration_uses_the_resolved_connection_string()
    {
        // Wiring test: AddTeachingAssistantInfrastructure must consume ResolveConnectionString,
        // not re-read configuration with its own (previously weaker) ?? fallback.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTeachingAssistantInfrastructure(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AI:Provider"] = "mock",
                ["ImageGeneration:Provider"] = "disabled",
                ["ConnectionStrings:Default"] = "Data Source=/data/app.db"
            }).Build());

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        Assert.Equal("Data Source=/data/app.db", db.Database.GetConnectionString());
    }
}
