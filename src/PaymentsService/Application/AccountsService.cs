using Dapper;
using Npgsql;
using VyshMarket.Payments.Domain;
using VyshMarket.Payments.Infrastructure;

namespace VyshMarket.Payments.Application;

public sealed record AccountDto(Guid AccountId, Guid UserId, decimal Balance);
public sealed record OperationDto(Guid Id, string Kind, decimal Amount, decimal BalanceAfter, Guid? OrderId, DateTime CreatedAt);

public enum CreateAccountStatus { Created, AlreadyExists }
public enum TopUpStatus { Done, Replayed, AccountNotFound, IdempotencyKeyReused }

public sealed class AccountsService
{
    private readonly NpgsqlDataSource _db;

    public AccountsService(NpgsqlDataSource db) => _db = db;

    public async Task<(CreateAccountStatus Status, AccountDto Account)> CreateAsync(Guid userId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        // ON CONFLICT: параллельные запросы на создание не приведут ни к ошибке 500, ни ко второму счёту.
        var inserted = await conn.ExecuteAsync(
            "INSERT INTO accounts (id, user_id) VALUES (@id, @userId) ON CONFLICT (user_id) DO NOTHING",
            new { id = Guid.NewGuid(), userId });

        var account = (await AccountStore.GetByUserAsync(conn, null, userId))!;
        return (inserted == 1 ? CreateAccountStatus.Created : CreateAccountStatus.AlreadyExists, ToDto(account));
    }

    public async Task<AccountDto?> GetAsync(Guid userId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        var account = await AccountStore.GetByUserAsync(conn, null, userId);
        return account is null ? null : ToDto(account);
    }

    public async Task<IReadOnlyList<OperationDto>?> GetOperationsAsync(Guid userId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        var account = await AccountStore.GetByUserAsync(conn, null, userId);
        if (account is null) return null;
        var ops = await conn.QueryAsync<OperationDto>(
            """
            SELECT id, kind, amount, balance_after AS BalanceAfter, order_id AS OrderId, created_at AS CreatedAt
            FROM account_operations WHERE account_id = @id ORDER BY created_at, id
            """, new { id = account.Id });
        return ops.ToList();
    }

    /// <summary>
    /// Пополнение. Атомарно: CAS по балансу + запись в журнал операций в одной транзакции.
    /// Необязательный Idempotency-Key защищает от двойного пополнения при повторе запроса клиентом.
    /// </summary>
    public async Task<(TopUpStatus Status, AccountDto? Account)> TopUpAsync(
        Guid userId, decimal amount, string? idempotencyKey, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var conn = await _db.OpenConnectionAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);

            if (idempotencyKey is not null)
            {
                var previous = await conn.QuerySingleOrDefaultAsync<decimal?>(
                    """
                    SELECT op.amount FROM account_operations op
                    JOIN accounts a ON a.id = op.account_id
                    WHERE a.user_id = @userId AND op.idempotency_key = @idempotencyKey
                    """, new { userId, idempotencyKey }, tx);
                if (previous is not null)
                {
                    var current = await AccountStore.GetByUserAsync(conn, tx, userId);
                    await tx.CommitAsync(ct);
                    return previous == amount
                        ? (TopUpStatus.Replayed, ToDto(current!))
                        : (TopUpStatus.IdempotencyKeyReused, ToDto(current!));
                }
            }

            var (change, _, _) = await AccountStore.TryChangeBalanceAsync(conn, tx, userId, amount);
            if (change is null)
            {
                await tx.RollbackAsync(ct);
                return (TopUpStatus.AccountNotFound, null);
            }

            try
            {
                await AccountStore.InsertOperationAsync(conn, tx, change.Before.Id, OperationKinds.TopUp,
                    amount, change.NewBalance, orderId: null, idempotencyKey);
                await tx.CommitAsync(ct);
            }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation && idempotencyKey is not null)
            {
                // Параллельный запрос с тем же ключом успел раньше — откатываемся и отдаём его результат.
                await tx.RollbackAsync(ct);
                continue;
            }

            return (TopUpStatus.Done, new AccountDto(change.Before.Id, userId, change.NewBalance));
        }

        throw new InvalidOperationException("Unreachable: idempotent replay failed");
    }

    private static AccountDto ToDto(AccountState a) => new(a.Id, a.UserId, a.Balance);
}
