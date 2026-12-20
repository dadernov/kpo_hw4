using Microsoft.Extensions.Logging;
using Npgsql;

namespace VyshMarket.BuildingBlocks.Persistence;

public static class DbInitializer
{
    /// <summary>Применяет идемпотентный DDL-скрипт; ждёт, пока БД станет доступна.</summary>
    public static Task InitializeAsync(NpgsqlDataSource dataSource, string ddl, ILogger logger, CancellationToken ct = default) =>
        Retry.ForeverAsync(async () =>
        {
            await using var conn = await dataSource.OpenConnectionAsync(ct);
            // Advisory lock: несколько реплик сервиса не будут применять схему одновременно.
            await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_lock(424242)", conn))
                await lockCmd.ExecuteNonQueryAsync(ct);
            try
            {
                await using var cmd = new NpgsqlCommand(ddl, conn);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            finally
            {
                await using var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock(424242)", conn);
                await unlock.ExecuteNonQueryAsync(ct);
            }
            logger.LogInformation("Database schema is up to date");
        }, logger, "Database initialization", ct);

    /// <summary>DDL таблицы outbox — одинаковый для обоих сервисов (у каждого своя БД).</summary>
    public const string OutboxDdl = """
        CREATE TABLE IF NOT EXISTS outbox_messages (
            id           uuid        PRIMARY KEY,
            type         text        NOT NULL,
            routing_key  text        NOT NULL,
            payload      jsonb       NOT NULL,
            created_at   timestamptz NOT NULL DEFAULT now(),
            sent_at      timestamptz NULL,
            attempts     int         NOT NULL DEFAULT 0,
            last_error   text        NULL
        );
        CREATE INDEX IF NOT EXISTS ix_outbox_unsent ON outbox_messages (created_at) WHERE sent_at IS NULL;
        """;
}
