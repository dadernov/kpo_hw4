using VyshMarket.Contracts;

namespace VyshMarket.Payments.Domain;

/// <summary>Снимок счёта. Version — счётчик для Compare-and-Swap.</summary>
public sealed record AccountState(Guid Id, Guid UserId, decimal Balance, long Version);

public sealed record PaymentDecision(bool Success, string? FailureReason)
{
    public static readonly PaymentDecision Approved = new(true, null);
    public static PaymentDecision Declined(string reason) => new(false, reason);
}

/// <summary>Чистая бизнес-логика списания: решает, можно ли оплатить заказ с данного счёта.</summary>
public static class PaymentPolicy
{
    public static PaymentDecision Decide(AccountState? account, decimal amount)
    {
        if (amount <= 0) return PaymentDecision.Declined(PaymentFailureReasons.InvalidAmount);
        if (account is null) return PaymentDecision.Declined(PaymentFailureReasons.AccountNotFound);
        if (account.Balance < amount) return PaymentDecision.Declined(PaymentFailureReasons.InsufficientFunds);
        return PaymentDecision.Approved;
    }
}

public static class OperationKinds
{
    public const string TopUp = "TOP_UP";
    public const string Withdrawal = "WITHDRAWAL";
}

public static class PaymentStatuses
{
    public const string Processing = "PROCESSING";
    public const string Succeeded = "SUCCEEDED";
    public const string Failed = "FAILED";
}
