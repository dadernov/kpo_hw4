using Dapper;
using Npgsql;
using VyshMarket.BuildingBlocks.Messaging;
using VyshMarket.Contracts;
using VyshMarket.Payments.Domain;
using VyshMarket.Payments.Infrastructure;

namespace VyshMarket.Payments.Application;

public enum ProcessOutcome { Succeeded, Failed, AlreadyProcessed }

/// <summary>
/// Обработка команды на оплату заказа. Вызывается внутри транзакции inbox-процессора, поэтому
/// «отметить inbox обработанным + списать деньги + записать журнал + положить результат в outbox»
/// фиксируются атомарно.
///
/// Effectively exactly-once списание обеспечивается тремя уровнями:
///  1. inbox_messages.message_id PK — один и тот же message_id не попадёт в обработку дважды;
///  2. payments.order_id PK — даже другое сообщение про тот же заказ не приведёт ко второму решению
///     (INSERT ... ON CONFLICT DO NOTHING; конкурентная вставка ждёт коммита первой и получает конфликт);
///  3. account_operations.order_id UNIQUE — страховка на уровне журнала.
/// </summary>
public sealed class PaymentProcessor
{
    private readonly ILogger<PaymentProcessor> _logger;

    public PaymentProcessor(ILogger<PaymentProcessor> logger) => _logger = logger;

    public async Task<ProcessOutcome> ProcessAsync(NpgsqlConnection conn, NpgsqlTransaction tx, PaymentRequested request)
    {
        var claimed = await conn.ExecuteAsync(
            """
            INSERT INTO payments (order_id, user_id, amount, status)
            VALUES (@OrderId, @UserId, @Amount, 'PROCESSING')
            ON CONFLICT (order_id) DO NOTHING
            """, request, tx);

        if (claimed == 0)
        {
            _logger.LogInformation("Payment for order {OrderId} already processed — duplicate ignored", request.OrderId);
            return ProcessOutcome.AlreadyProcessed;
        }

        var (change, _, error) = await AccountStore.TryChangeBalanceAsync(
            conn, tx, request.UserId, -request.Amount,
            precondition: account => PaymentPolicy.Decide(account, request.Amount).FailureReason);

        var decision = change is not null
            ? PaymentDecision.Approved
            : PaymentDecision.Declined(error ?? PaymentFailureReasons.AccountNotFound);

        if (change is not null)
        {
            await AccountStore.InsertOperationAsync(conn, tx, change.Before.Id, OperationKinds.Withdrawal,
                -request.Amount, change.NewBalance, request.OrderId, idempotencyKey: null);
        }

        await conn.ExecuteAsync(
            """
            UPDATE payments SET status = @status, failure_reason = @reason, processed_at = now()
            WHERE order_id = @orderId
            """,
            new
            {
                orderId = request.OrderId,
                status = decision.Success ? PaymentStatuses.Succeeded : PaymentStatuses.Failed,
                reason = decision.FailureReason
            }, tx);

        // Transactional Outbox (часть 1) в Payments Service: результат оплаты — в той же транзакции.
        await OutboxWriter.EnqueueAsync(conn, tx, MessageTypes.PaymentResult, Topology.PaymentResultRoutingKey,
            new PaymentResult(request.OrderId, request.UserId, request.Amount, decision.Success, decision.FailureReason));

        _logger.LogInformation("Order {OrderId}: payment {Result} {Reason}", request.OrderId,
            decision.Success ? "SUCCEEDED" : "FAILED", decision.FailureReason);

        return decision.Success ? ProcessOutcome.Succeeded : ProcessOutcome.Failed;
    }
}
