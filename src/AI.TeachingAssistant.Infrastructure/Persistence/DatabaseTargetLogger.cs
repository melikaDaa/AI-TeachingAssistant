using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AI.TeachingAssistant.Infrastructure.Persistence;

/// <summary>
/// Prints the effective SQLite file at startup. Production incidents were undiagnosable
/// because the app never said where it wrote: a wrong connection string silently pointed
/// at an ephemeral container file while the hosting panel showed a different, frozen
/// database — login "worked" but no row ever appeared in the panel.
/// </summary>
public static class DatabaseTargetLogger
{
    /// <param name="isDevelopment">Development legitimately uses local files, so only
    /// non-development hosts warn about paths outside the known persistent mounts.</param>
    public static void LogEffectiveDatabase(ILogger logger, AppDbContext db, bool isDevelopment)
    {
        string dataSource;
        try
        {
            dataSource = new SqliteConnectionStringBuilder(db.Database.GetConnectionString()).DataSource;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not parse the effective SQLite connection string; database target unknown.");
            return;
        }

        logger.LogInformation("SQLite database file: {DataSource}", dataSource);

        if (isDevelopment)
            return;

        // Known persistent mounts: Bavrik panel mounts /data, Liara disks mount /app/data.
        var onPersistentDisk =
            dataSource.StartsWith("/data/", StringComparison.Ordinal) ||
            dataSource.StartsWith("/app/data/", StringComparison.Ordinal);
        if (!onPersistentDisk)
            logger.LogWarning(
                "SQLite file {DataSource} is outside the known persistent directories (/data, /app/data). " +
                "Rows written here are lost on the next deployment — set ConnectionStrings__Default " +
                "(panel env) or SQLITE_PATH to a file on the mounted disk.",
                dataSource);
    }
}
