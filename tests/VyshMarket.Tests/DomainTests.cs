using VyshMarket.BuildingBlocks.Domain;
using VyshMarket.Contracts;
using VyshMarket.Orders.Domain;
using VyshMarket.Payments.Domain;
using Xunit;

namespace VyshMarket.Tests;

public class PaymentPolicyTests
{
    private static AccountState Account(decimal balance) => new(Guid.NewGuid(), Guid.NewGuid(), balance, 0);

    [Fact]
    public void Approves_when_balance_is_enough() =>
        Assert.True(PaymentPolicy.Decide(Account(100m), 100m).Success);

    [Fact]
    public void Declines_when_no_account() =>
        Assert.Equal(PaymentFailureReasons.AccountNotFound, PaymentPolicy.Decide(null, 10m).FailureReason);

    [Fact]
    public void Declines_when_insufficient_funds() =>
        Assert.Equal(PaymentFailureReasons.InsufficientFunds, PaymentPolicy.Decide(Account(9.99m), 10m).FailureReason);

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Declines_non_positive_amount(int amount) =>
        Assert.Equal(PaymentFailureReasons.InvalidAmount, PaymentPolicy.Decide(Account(100m), amount).FailureReason);
}

public class OrderTests
{
    [Fact]
    public void New_order_has_status_NEW()
    {
        var order = Order.Create(Guid.NewGuid(), 120m, "Кружка «Я сдал КПО»");
        Assert.Equal(OrderStatus.New, order.Status);
    }

    [Theory]
    [InlineData(true, OrderStatus.Finished)]
    [InlineData(false, OrderStatus.Cancelled)]
    public void Payment_result_moves_NEW_to_final_status(bool success, OrderStatus expected) =>
        Assert.Equal(expected, Order.NextStatus(OrderStatus.New, success));

    [Theory]
    [InlineData(OrderStatus.Finished, false)]
    [InlineData(OrderStatus.Cancelled, true)]
    public void Final_status_is_never_changed_by_duplicate_or_late_event(OrderStatus current, bool success) =>
        Assert.Null(Order.NextStatus(current, success));

    [Fact]
    public void Validation_rejects_bad_input()
    {
        var errors = Order.Validate(0m, " ");
        Assert.Contains("amount", errors.Keys);
        Assert.Contains("description", errors.Keys);
    }

    [Fact]
    public void Status_round_trips_to_db_strings()
    {
        foreach (var s in Enum.GetValues<OrderStatus>())
            Assert.Equal(s, OrderStatusDb.FromDb(s.ToDb()));
        Assert.Equal("CANCELLED", OrderStatus.Cancelled.ToDb());
    }
}

public class MoneyTests
{
    [Theory]
    [InlineData(0.01, true)]
    [InlineData(100, true)]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    [InlineData(1.001, false)]
    public void Validates_amounts(double amount, bool valid) =>
        Assert.Equal(valid, Money.Validate((decimal)amount) is null);
}

public class ContractsTests
{
    [Fact]
    public void Messages_round_trip_with_snake_case()
    {
        var msg = new PaymentRequested(Guid.NewGuid(), Guid.NewGuid(), 90.50m);
        var json = MessageJson.Serialize(msg);
        Assert.Contains("\"order_id\"", json);
        Assert.Equal(msg, MessageJson.Deserialize<PaymentRequested>(json));
    }
}
