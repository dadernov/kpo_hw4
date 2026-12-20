using System.Text;
using Dapper;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using RabbitMQ.Client;
using VyshMarket.Contracts;

namespace VyshMarket.BuildingBlocks.Messaging;

/// <summary>
/// Transactional Outbox, часть 1: событие пишется в таблицу outbox_messages
/// В ТОЙ ЖЕ транзакции, что и бизнес-изменение. Либо сохранится и то, и другое, либо ничего.
/// </summary>
public static class OutboxWriter
{
    public static async Task<Guid> EnqueueAsync<T>(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        string type, string routingKey, T payload)
    {
        var id = Guid.NewGuid();
        await connection.ExecuteAsync(
            """
            INSERT INTO outbox_messages (id, type, routing_key, payload)
            VALUES (@id, @type, @routingKey, @payload::jsonb)
            """,
            new { id, type, routingKey, payload = MessageJson.Serialize(payload) },
            transaction);
        return id;
    }
}

public sealed class OutboxOptions
{
    public const string Section = "Outbox";
    public int BatchSize { get; set; } = 100;
    public int PollIntervalMs { get; set; } = 300;
}

/// <summary>
/// Transactional Outbox, часть 2: фоновый релей читает неотправленные записи,
/// публикует их в RabbitMQ с publisher confirms и только после подтверждения брокера
/// помечает sent_at. Строки блокируются FOR UPDATE SKIP LOCKED — можно запускать несколько реплик.
/// Падение между confirm и commit приведёт к повторной публикации — это at-least-once,
/// дубликаты гасятся идемпотентностью потребителей (message_id = outbox.id).
/// </summary>
public sealed class OutboxPublisherWorker : BackgroundService
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly RabbitMqConnectionProvider _rabbit;
    private readonly OutboxOptions _options;
    private readonly ILogger<OutboxPublisherWorker> _logger;
    private IModel? _channel;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _returned = new();

    public OutboxPublisherWorker(
        NpgsqlDataSource dataSource, RabbitMqConnectionProvider rabbit,
        IOptions<OutboxOptions> options, ILogger<OutboxPublisherWorker> logger)
    {
        _dataSource = dataSource;
        _rabbit = rabbit;
        _options = options.Value;
        _logger = logger;
    }

    private sealed record OutboxRow(Guid Id, string Type, string RoutingKey, string Payload);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var errorDelay = TimeSpan.FromSeconds(1);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var published = await PublishBatchAsync(stoppingToken);
                errorDelay = TimeSpan.FromSeconds(1);
                if (published == 0)
                    await Task.Delay(_options.PollIntervalMs, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Outbox publishing failed, will retry in {Delay}", errorDelay);
                ResetChannel();
                await Task.Delay(errorDelay, stoppingToken);
                errorDelay = TimeSpan.FromSeconds(Math.Min(errorDelay.TotalSeconds * 2, 30));
            }
        }
    }

    private async Task<int> PublishBatchAsync(CancellationToken ct)
    {
        // Канал берём ДО открытия транзакции, чтобы не держать блокировки строк, пока ждём брокер.
        var channel = await GetChannelAsync(ct);

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var rows = (await conn.QueryAsync<OutboxRow>(
            """
            SELECT id, type, routing_key AS RoutingKey, payload::text AS Payload
            FROM outbox_messages
            WHERE sent_at IS NULL
            ORDER BY created_at
            LIMIT @batch
            FOR UPDATE SKIP LOCKED
            """,
            new { batch = _options.BatchSize }, tx)).ToList();

        if (rows.Count == 0)
        {
            await tx.CommitAsync(ct);
            return 0;
        }

        _returned.Clear();
        try
        {
            foreach (var row in rows)
            {
                var props = channel.CreateBasicProperties();
                props.Persistent = true;               // переживёт рестарт брокера
                props.MessageId = row.Id.ToString();   // ключ дедупликации для inbox
                props.Type = row.Type;
                props.ContentType = "application/json";
                props.Timestamp = new AmqpTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

                channel.BasicPublish(Topology.Exchange, row.RoutingKey, mandatory: true, props,
                    Encoding.UTF8.GetBytes(row.Payload));
            }

            // Ждём подтверждения брокера, что сообщения записаны. Иначе — исключение, ничего не помечаем.
            channel.WaitForConfirmsOrDie(TimeSpan.FromSeconds(10));

            // mandatory=true: если сообщение не попало ни в одну очередь, брокер вернёт его (basic.return)
            // до подтверждения. Такое сообщение НЕ считаем отправленным.
            if (rows.Any(r => _returned.ContainsKey(r.Id.ToString())))
                throw new InvalidOperationException("Some messages were unroutable (no bound queue)");
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(CancellationToken.None);
            await MarkFailedAsync(rows.Select(r => r.Id).ToArray(), ex.Message);
            throw;
        }

        await conn.ExecuteAsync(
            "UPDATE outbox_messages SET sent_at = now(), attempts = attempts + 1, last_error = NULL WHERE id = ANY(@ids)",
            new { ids = rows.Select(r => r.Id).ToArray() }, tx);
        await tx.CommitAsync(ct);

        _logger.LogInformation("Outbox: published {Count} message(s)", rows.Count);
        return rows.Count;
    }

    private async Task MarkFailedAsync(Guid[] ids, string error)
    {
        try
        {
            await using var conn = await _dataSource.OpenConnectionAsync();
            await conn.ExecuteAsync(
                "UPDATE outbox_messages SET attempts = attempts + 1, last_error = @error WHERE id = ANY(@ids)",
                new { ids, error });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not record outbox failure");
        }
    }

    private async Task<IModel> GetChannelAsync(CancellationToken ct)
    {
        if (_channel is { IsOpen: true }) return _channel;
        ResetChannel();
        var connection = await _rabbit.GetConnectionAsync(ct);
        _channel = connection.CreateModel();
        _channel.ConfirmSelect();
        _channel.BasicReturn += (_, args) =>
        {
            _returned[args.BasicProperties.MessageId ?? string.Empty] = args.ReplyText;
            _logger.LogError("Message {MessageId} was unroutable ({ReplyText})",
                args.BasicProperties.MessageId, args.ReplyText);
        };
        return _channel;
    }

    private void ResetChannel()
    {
        try { _channel?.Dispose(); } catch { /* ignore */ }
        _channel = null;
    }

    public override void Dispose()
    {
        ResetChannel();
        base.Dispose();
    }
}
