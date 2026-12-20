using System.Text;
using Dapper;
using Npgsql;
using RabbitMQ.Client.Events;
using VyshMarket.BuildingBlocks.Messaging;
using VyshMarket.Contracts;

namespace VyshMarket.Payments.Messaging;

/// <summary>
/// Transactional Inbox, часть 1: принимаем сообщение из очереди и сохраняем его в inbox_messages.
/// Ack брокеру — только после коммита. Повторная доставка того же message_id — ON CONFLICT DO NOTHING + ack.
/// Сама бизнес-обработка выполняется отдельно (InboxProcessorWorker), поэтому
/// приём сообщения быстрый и не зависит от логики списания.
/// </summary>
public sealed class PaymentRequestedConsumer : RabbitConsumerWorker
{
    private readonly NpgsqlDataSource _db;

    public PaymentRequestedConsumer(RabbitMqConnectionProvider rabbit, NpgsqlDataSource db, ILogger<PaymentRequestedConsumer> logger)
        : base(rabbit, logger) => _db = db;

    protected override string QueueName => Topology.PaymentsQueue;

    protected override async Task<ConsumeOutcome> HandleAsync(BasicDeliverEventArgs message, CancellationToken ct)
    {
        if (!Guid.TryParse(message.BasicProperties?.MessageId, out var messageId))
        {
            Logger.LogError("Message without valid message_id rejected to DLQ");
            return ConsumeOutcome.Reject;
        }

        var json = Encoding.UTF8.GetString(message.Body.Span);
        PaymentRequested? payload;
        try
        {
            payload = MessageJson.Deserialize<PaymentRequested>(json);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Malformed payload in message {MessageId} rejected to DLQ", messageId);
            return ConsumeOutcome.Reject;
        }

        if (payload is null || payload.OrderId == Guid.Empty || payload.UserId == Guid.Empty)
        {
            Logger.LogError("Invalid PaymentRequested {MessageId} rejected to DLQ", messageId);
            return ConsumeOutcome.Reject;
        }

        await using var conn = await _db.OpenConnectionAsync(ct);
        var inserted = await conn.ExecuteAsync(
            """
            INSERT INTO inbox_messages (message_id, type, payload)
            VALUES (@messageId, @type, @payload::jsonb)
            ON CONFLICT (message_id) DO NOTHING
            """,
            new { messageId, type = message.BasicProperties?.Type ?? MessageTypes.PaymentRequested, payload = json });

        if (inserted == 0)
            Logger.LogInformation("Duplicate delivery of message {MessageId} (order {OrderId}) ignored", messageId, payload.OrderId);
        else
            Logger.LogInformation("Message {MessageId} (order {OrderId}) stored in inbox", messageId, payload.OrderId);

        return ConsumeOutcome.Ack;
    }
}
