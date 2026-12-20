using Dapper;
using Npgsql;
using VyshMarket.Payments.Domain;

namespace VyshMarket.Payments.Infrastructure;

public sealed record BalanceChange(AccountState Before, decimal NewBalance);

/// <summary>
/// Изменение баланса через оптимистичный Compare-and-Swap:
///   1) читаем (balance, version);
///   2) UPDATE ... SET balance = new, version = version + 1 WHERE id = @id AND version = @expected;
///   3) если обновилось 0 строк — кто-то успел раньше, перечитываем и повторяем.
/// Параллельные пополнения/списания никогда не теряют обновления, а CHECK (balance >= 0)
/// в БД — последняя линия защиты от ухода в минус.
/// </summary>
public static class AccountStore
{
    private const int MaxCasAttempts = 50;

    public static Task<AccountState?> GetByUserAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid userId) =>
        conn.QuerySingleOrDefaultAsync<AccountState>(
            "SELECT id, user_id AS UserId, balance, version FROM accounts WHERE user_id = @userId",
            new { userId }, tx);

    /// <param name="precondition">Проверка бизнес-правила на свежем снимке; вернула ошибку — изменение не делаем.</param>
    /// <returns>null, если счёта нет.</returns>
    public static async Task<(BalanceChange? Change, AccountState? Account, string? Error)> TryChangeBalanceAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid userId, decimal delta,
        Func<AccountState, string?>? precondition = null)
    {
        for (var attempt = 1; attempt <= MaxCasAttempts; attempt++)
        {
            var account = await GetByUserAsync(conn, tx, userId);
            if (account is null) return (null, null, null);

            var error = precondition?.Invoke(account);
            if (error is not null) return (null, account, error);

            var newBalance = account.Balance + delta;
            var updated = await conn.ExecuteAsync(
                """
                UPDATE accounts
                SET balance = @newBalance, version = version + 1, updated_at = now()
                WHERE id = @id AND version = @expectedVersion
                """,
                new { newBalance, id = account.Id, expectedVersion = account.Version }, tx);

            if (updated == 1) return (new BalanceChange(account, newBalance), account, null);

            // CAS не удался — конкурентная операция изменила счёт. Небольшой джиттер и повтор.
            await Task.Delay(Random.Shared.Next(1, 5 * attempt));
        }

        throw new InvalidOperationException($"Could not update balance for user {userId}: too much contention");
    }

    public static Task InsertOperationAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid accountId, string kind, decimal amount,
        decimal balanceAfter, Guid? orderId, string? idempotencyKey) =>
        conn.ExecuteAsync(
            """
            INSERT INTO account_operations (id, account_id, kind, amount, balance_after, order_id, idempotency_key)
            VALUES (@id, @accountId, @kind, @amount, @balanceAfter, @orderId, @idempotencyKey)
            """,
            new { id = Guid.NewGuid(), accountId, kind, amount, balanceAfter, orderId, idempotencyKey }, tx);
}
