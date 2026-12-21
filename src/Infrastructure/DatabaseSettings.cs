using Npgsql;

namespace Portfolio.Infrastructure;

/// <summary>
/// slice-05.md (S5-3): the database's own settings, re-asserted by the Migrator on every run, as
/// <see cref="DatabaseLogins"/> re-asserts the grants. A dump of one database does not carry them
/// (DBS-2, EXECUTED), and a restored database's migration history says the migration that first set
/// them has run, so without this a restore loses them silently.
/// </summary>
public static class DatabaseSettings
{
    /// <summary>
    /// The IngestRun migration's reason, still true: the data layer is UTC by declaration, not because
    /// the image happens to default to it, and current_date (the date spine's "today") reads the
    /// session's zone. The database's name differs per environment and in tests, so it is read.
    /// </summary>
    public static async Task EnsureAsync(NpgsqlConnection superuser, CancellationToken ct = default)
    {
        await using var command = new NpgsqlCommand("""
            DO $$ BEGIN
                EXECUTE format('ALTER DATABASE %I SET timezone TO %L', current_database(), 'UTC');
            END $$;
            """, superuser);
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// The migrations the database records that the given list does not hold: a database from newer
    /// code (slice-05.md, "Then up -d"). Empty for a database that does not exist yet.
    /// </summary>
    public static IReadOnlyList<string> Unknown(IEnumerable<string> applied, IEnumerable<string> known)
    {
        var knownSet = known.ToHashSet(StringComparer.Ordinal);
        return applied.Where(m => !knownSet.Contains(m)).ToList();
    }
}
