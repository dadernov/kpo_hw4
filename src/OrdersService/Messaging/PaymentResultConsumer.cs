using System.Text;
using RabbitMQ.Client.Events;
using VyshMarket.BuildingBlocks.Messaging;
using VyshMarket.Contracts;
using VyshMarket.Orders.Application;

namespace VyshMarket.Orders.Messaging;

/// <summary>
/// Получает результат оплаты и обновляет статус заказа (NEW → FINISHED / CANCELLED).
/// Ack — только после успешного UPDATE. Дубликаты безопасны: переход разрешён только из NEW.
/// </summary>
public sealed class PaymentResultConsumer : RabbitConsumerWorker
{
    private readonly OrdersAppService _orders;

    public PaymentResultConsumer(RabbitMqConnectionProvider rabbit, OrdersAppService orders, ILogger<PaymentResultConsumer> logger)
        : base(rabbit, logger) => _orders = orders;

    protected override string QueueName => Topology.OrdersQueue;

    protected override async Task<ConsumeOutcome> HandleAsync(BasicDeliverEventArgs message, CancellationToken ct)
    {
        PaymentResult? result;
        try
        {
            result = MessageJson.Deserialize<PaymentResult>(Encoding.UTF8.GetString(message.Body.Span));
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Malformed PaymentResult {MessageId} rejected to DLQ", message.BasicProperties?.MessageId);
            return ConsumeOutcome.Reject;
        }

        if (result is null || result.OrderId == Guid.Empty)
        {
            Logger.LogError("Invalid PaymentResult {MessageId} rejected to DLQ", message.BasicProperties?.MessageId);
            return ConsumeOutcome.Reject;
        }

        var changed = await _orders.ApplyPaymentResultAsync(result, ct);
        if (changed)
            Logger.LogInformation("Order {OrderId} -> {Status}", result.OrderId,
                result.Success ? "FINISHED" : $"CANCELLED ({result.FailureReason})");
        else
            Logger.LogInformation("PaymentResult for order {OrderId} ignored (duplicate or already final)", result.OrderId);

        return ConsumeOutcome.Ack;
    }
}
