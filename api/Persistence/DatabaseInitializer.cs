using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace SqlDeploy.Api.Persistence;

public static class DatabaseInitializer
{
    // The app used to call Database.EnsureCreatedAsync() at startup, which only
    // creates tables on a brand-new database file and is a no-op once the file
    // already exists - so it silently skipped every table added by a later
    // model change (e.g. SchemaSnapshots) on any already-deployed database,
    // and every request touching that table failed with a bare 500. Moving to
    // real migrations needs a one-time baseline: an already-deployed database
    // has the original tables but no migration history, so InitialCreate must
    // be recorded as already applied - without running it, since those tables
    // already exist - before MigrateAsync() applies only what's actually new.
    public static async Task EnsureMigratedAsync(AppDbContext db)
    {
        var applied = await db.Database.GetAppliedMigrationsAsync();
        if (!applied.Any() && await TableExistsAsync(db, "Targets"))
        {
            var historyRepository = db.GetService<IHistoryRepository>();
            await db.Database.ExecuteSqlRawAsync(historyRepository.GetCreateIfNotExistsScript());
            await db.Database.ExecuteSqlRawAsync(historyRepository.GetInsertScript(new HistoryRow("20260924054903_InitialCreate", "8.0.7")));

            // SchemaSnapshots shipped in a pre-migrations deploy via the old
            // EnsureCreatedAsync() codepath, so an already-deployed database can
            // have it even though InitialCreate doesn't create it - baseline
            // AddSchemaSnapshots too in that case, or MigrateAsync() below fails
            // with "table SchemaSnapshots already exists".
            if (await TableExistsAsync(db, "SchemaSnapshots"))
            {
                await db.Database.ExecuteSqlRawAsync(historyRepository.GetInsertScript(new HistoryRow("20260924054932_AddSchemaSnapshots", "8.0.7")));
            }
        }
        await db.Database.MigrateAsync();
    }

    private static async Task<bool> TableExistsAsync(AppDbContext db, string tableName) =>
        await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS \"Value\" FROM sqlite_master WHERE type = 'table' AND name = {0}", tableName).SingleAsync() > 0;
}
