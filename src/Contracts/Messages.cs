using System.Text.Json;

namespace VyshMarket.Contracts;

/// <summary>
/// Команда на оплату заказа. Публикуется Orders Service через Transactional Outbox,
/// потребляется Payments Service через Transactional Inbox.
/// </summary>
public sealed record PaymentRequested(Guid OrderId, Guid UserId, decimal Amount);

/// <summary>
/// Результат оплаты заказа. Публикуется Payments Service через Transactional Outbox,
/// потребляется Orders Service (идемпотентное обновление статуса).
/// </summary>
public sealed record PaymentResult(Guid OrderId, Guid UserId, decimal Amount, bool Success, string? FailureReason);

public static class MessageTypes
{
    public const string PaymentRequested = "payment.requested.v1";
    public const string PaymentResult = "payment.result.v1";
}

public static class PaymentFailureReasons
{
    public const string AccountNotFound = "ACCOUNT_NOT_FOUND";
    public const string InsufficientFunds = "INSUFFICIENT_FUNDS";
    public const string InvalidAmount = "INVALID_AMOUNT";
}

/// <summary>Топология RabbitMQ. Объявляется идемпотентно обоими сервисами при старте.</summary>
public static class Topology
{
    public const string Exchange = "vyshmarket.events";
    public const string DeadLetterExchange = "vyshmarket.dlx";

    public const string PaymentRequestedRoutingKey = "payment.requested";
    public const string PaymentResultRoutingKey = "payment.result";

    public const string PaymentsQueue = "payments.payment-requested";
    public const string OrdersQueue = "orders.payment-result";

    /// <summary>После стольких неудачных доставок сообщение уходит в DLQ (poison message).</summary>
    public const int DeliveryLimit = 10;

    public static string DeadLetterQueue(string queue) => queue + ".dlq";
}

public static class MessageJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);
}
