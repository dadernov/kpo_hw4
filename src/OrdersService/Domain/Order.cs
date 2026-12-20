using VyshMarket.BuildingBlocks.Domain;

namespace VyshMarket.Orders.Domain;

/// <summary>NEW — сразу после создания; FINISHED — оплата прошла; CANCELLED — оплата не удалась.</summary>
public enum OrderStatus
{
    New,
    Finished,
    Cancelled
}

public sealed record Order(
    Guid Id,
    Guid UserId,
    decimal Amount,
    string Description,
    OrderStatus Status,
    string? FailureReason,
    DateTime CreatedAt,
    DateTime UpdatedAt)
{
    public const int MaxDescriptionLength = 500;

    public static IDictionary<string, string[]> Validate(decimal amount, string? description)
    {
        var errors = new Dictionary<string, string[]>();
        if (Money.Validate(amount) is { } amountError) errors["amount"] = [amountError];
        if (string.IsNullOrWhiteSpace(description)) errors["description"] = ["Description is required."];
        else if (description.Length > MaxDescriptionLength) errors["description"] = [$"Max length is {MaxDescriptionLength}."];
        return errors;
    }

    public static Order Create(Guid userId, decimal amount, string description)
    {
        var errors = Validate(amount, description);
        if (errors.Count > 0) throw new ArgumentException(string.Join("; ", errors.SelectMany(e => e.Value)));
        var now = DateTime.UtcNow;
        return new Order(Guid.NewGuid(), userId, amount, description.Trim(), OrderStatus.New, null, now, now);
    }

    /// <summary>
    /// Переход по результату оплаты. Разрешён только из NEW — это делает обработку события
    /// идемпотентной: повторный (или запоздалый) результат не меняет финальный статус.
    /// </summary>
    public static OrderStatus? NextStatus(OrderStatus current, bool paymentSucceeded) =>
        current == OrderStatus.New
            ? paymentSucceeded ? OrderStatus.Finished : OrderStatus.Cancelled
            : null;
}

public static class OrderStatusDb
{
    public static string ToDb(this OrderStatus s) => s switch
    {
        OrderStatus.New => "NEW",
        OrderStatus.Finished => "FINISHED",
        OrderStatus.Cancelled => "CANCELLED",
        _ => throw new ArgumentOutOfRangeException(nameof(s))
    };

    public static OrderStatus FromDb(string s) => s switch
    {
        "NEW" => OrderStatus.New,
        "FINISHED" => OrderStatus.Finished,
        "CANCELLED" => OrderStatus.Cancelled,
        _ => throw new ArgumentOutOfRangeException(nameof(s), s, null)
    };
}
