namespace VyshMarket.BuildingBlocks.Domain;

/// <summary>Правила для денежных сумм: строго положительные, не более 2 знаков после запятой, разумный максимум.</summary>
public static class Money
{
    public const decimal MaxAmount = 1_000_000_000m;

    public static string? Validate(decimal amount)
    {
        if (amount <= 0) return "Amount must be greater than zero.";
        if (amount > MaxAmount) return $"Amount must not exceed {MaxAmount}.";
        if (decimal.Round(amount, 2) != amount) return "Amount must have at most 2 decimal places.";
        return null;
    }
}
