using Dapper;
using Npgsql;
using VyshMarket.Contracts;
using VyshMarket.Payments.Application;

namespace VyshMarket.Payments.Messaging;

/// <summary>
/// Transactional Inbox, часть 2: берёт необработанные записи из inbox_messages
/// (FOR UPDATE SKIP LOCKED — безопасно для нескольких реплик) и в ОДНОЙ транзакции:
/// выполняет списание, кладёт результат в outbox и помечает запись обработанной.
/// Ошибка — откат всего и повтор с экспоненциальной задержкой (next_attempt_at).
/// </summary>
public sealed class InboxProcessorWorker : BackgroundService
{
    private readonly NpgsqlDataSource _db;
    private readonly PaymentProcessor _processor;
    private readonly ILogger<InboxProcessorWorker> _logger;

    public InboxProcessorWorker(NpgsqlDataSource db, PaymentProcessor processor, ILogger<InboxProcessorWorker> logger)
    {
        _db = db;
        _processor = processor;
        _logger = logger;
    }

    private sealed record InboxRow(Guid MessageId, string Payload, int Attempts);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var processed = await ProcessNextAsync(stoppingToken);
                if (!processed) await Task.Delay(300, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Inbox processor loop failed");
                await Task.Delay(2000, stoppingToken);
            }
        }
    }

    private async Task<bool> ProcessNextAsync(CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var row = await conn.QuerySingleOrDefaultAsync<InboxRow>(
            """
            SELECT message_id AS MessageId, payload::text AS Payload, attempts
            FROM inbox_messages
            WHERE processed_at IS NULL AND next_attempt_at <= now()
            ORDER BY received_at
            LIMIT 1
            FOR UPDATE SKIP LOCKED
            """, transaction: tx);

        if (row is null)
        {
            await tx.CommitAsync(ct);
            return false;
        }

        try
        {
            var request = MessageJson.Deserialize<PaymentRequested>(row.Payload)
                          ?? throw new InvalidOperationException("Empty payload");

            await _processor.ProcessAsync(conn, tx, request);

            await conn.ExecuteAsync(
                "UPDATE inbox_messages SET processed_at = now(), attempts = attempts + 1, last_error = NULL WHERE message_id = @id",
                new { id = row.MessageId }, tx);

            await tx.CommitAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await tx.RollbackAsync(CancellationToken.None);
            await ScheduleRetryAsync(row, ex);
            return true;
        }
    }

    private async Task ScheduleRetryAsync(InboxRow row, Exception ex)
    {
        var delaySeconds = Math.Min(Math.Pow(2, row.Attempts), 60);
        _logger.LogError(ex, "Inbox message {MessageId} failed (attempt {Attempt}), retry in {Delay}s",
            row.MessageId, row.Attempts + 1, delaySeconds);
        try
        {
            await using var conn = await _db.OpenConnectionAsync();
            await conn.ExecuteAsync(
                """
                UPDATE inbox_messages
                SET attempts = attempts + 1, last_error = @error,
                    next_attempt_at = now() + make_interval(secs => @delaySeconds)
                WHERE message_id = @id AND processed_at IS NULL
                """, new { id = row.MessageId, error = ex.Message, delaySeconds });
        }
        catch (Exception inner)
        {
            _logger.LogWarning(inner, "Could not schedule retry for inbox message {MessageId}", row.MessageId);
        }
    }
}
