using Dapper;
using Npgsql;
using VyshMarket.BuildingBlocks.Messaging;
using VyshMarket.Contracts;
using VyshMarket.Orders.Domain;

namespace VyshMarket.Orders.Application;

public sealed record OrderDto(
    Guid Id, Guid UserId, decimal Amount, string Description, OrderStatus Status,
    string? FailureReason, DateTime CreatedAt, DateTime UpdatedAt);

public sealed record OrderStatusDto(Guid OrderId, OrderStatus Status, string? FailureReason);

public sealed class OrdersAppService
{
    private const string SelectColumns =
        "id, user_id AS UserId, amount, description, status, failure_reason AS FailureReason, " +
        "created_at AS CreatedAt, updated_at AS UpdatedAt";

    private readonly NpgsqlDataSource _db;

    public OrdersAppService(NpgsqlDataSource db) => _db = db;

    private sealed record OrderRow(
        Guid Id, Guid UserId, decimal Amount, string Description, string Status,
        string? FailureReason, DateTime CreatedAt, DateTime UpdatedAt)
    {
        public OrderDto ToDto() => new(Id, UserId, Amount, Description, OrderStatusDb.FromDb(Status),
            FailureReason, CreatedAt, UpdatedAt);
    }

    /// <summary>
    /// Transactional Outbox (часть 1): заказ и задача на оплату сохраняются в ОДНОЙ транзакции.
    /// Не бывает ни «заказа без оплаты», ни «оплаты без заказа».
    /// </summary>
    public async Task<OrderDto> CreateAsync(Guid userId, decimal amount, string description, CancellationToken ct)
    {
        var order = Order.Create(userId, amount, description);

        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await conn.ExecuteAsync(
            """
            INSERT INTO orders (id, user_id, amount, description, status, created_at, updated_at)
            VALUES (@Id, @UserId, @Amount, @Description, @status, @CreatedAt, @UpdatedAt)
            """,
            new { order.Id, order.UserId, order.Amount, order.Description, status = order.Status.ToDb(), order.CreatedAt, order.UpdatedAt },
            tx);

        await OutboxWriter.EnqueueAsync(conn, tx, MessageTypes.PaymentRequested, Topology.PaymentRequestedRoutingKey,
            new PaymentRequested(order.Id, order.UserId, order.Amount));

        await tx.CommitAsync(ct);
        return new OrderDto(order.Id, order.UserId, order.Amount, order.Description, order.Status, null,
            order.CreatedAt, order.UpdatedAt);
    }

    public async Task<IReadOnlyList<OrderDto>> ListAsync(Guid userId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        var rows = await conn.QueryAsync<OrderRow>(
            $"SELECT {SelectColumns} FROM orders WHERE user_id = @userId ORDER BY created_at DESC, id",
            new { userId });
        return rows.Select(r => r.ToDto()).ToList();
    }

    /// <summary>Чужой заказ не отдаём (возвращаем null → 404, чтобы не раскрывать факт существования).</summary>
    public async Task<OrderDto?> GetAsync(Guid userId, Guid orderId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<OrderRow>(
            $"SELECT {SelectColumns} FROM orders WHERE id = @orderId AND user_id = @userId",
            new { orderId, userId });
        return row?.ToDto();
    }

    /// <summary>
    /// Применение результата оплаты. Идемпотентно за счёт условия WHERE status = 'NEW':
    /// повторное событие обновит 0 строк. Поэтому inbox в Orders Service не обязателен (см. ТЗ).
    /// </summary>
    public async Task<bool> ApplyPaymentResultAsync(PaymentResult result, CancellationToken ct)
    {
        var next = Order.NextStatus(OrderStatus.New, result.Success)!.Value;
        await using var conn = await _db.OpenConnectionAsync(ct);
        var updated = await conn.ExecuteAsync(
            """
            UPDATE orders
            SET status = @status, failure_reason = @reason, updated_at = now()
            WHERE id = @orderId AND user_id = @userId AND status = 'NEW'
            """,
            new { status = next.ToDb(), reason = result.FailureReason, orderId = result.OrderId, userId = result.UserId });
        return updated == 1;
    }
}
