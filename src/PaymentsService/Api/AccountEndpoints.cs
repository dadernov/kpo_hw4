using Microsoft.AspNetCore.Mvc;
using VyshMarket.BuildingBlocks.Domain;
using VyshMarket.BuildingBlocks.Web;
using VyshMarket.Payments.Application;

namespace VyshMarket.Payments.Api;

/// <summary>Тело запроса на пополнение счёта.</summary>
/// <param name="Amount">Сумма пополнения, &gt; 0, не более 2 знаков после запятой.</param>
public sealed record TopUpRequest(decimal Amount);

public static class AccountEndpoints
{
    public static IEndpointRouteBuilder MapAccountEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/accounts").WithTags("Accounts (Payments Service)");

        group.MapPost("", async (HttpContext http, AccountsService service, CancellationToken ct) =>
            {
                if (!UserHeader.TryGet(http, out var userId, out var error)) return error!;
                var (status, account) = await service.CreateAsync(userId, ct);
                return status == CreateAccountStatus.Created
                    ? Results.Created("/accounts/balance", account)
                    : Results.Problem(title: "Account already exists",
                        detail: $"User already has account {account.AccountId}. Only one account per user is allowed.",
                        statusCode: StatusCodes.Status409Conflict);
            })
            .WithName("CreateAccount")
            .WithSummary("Создать счёт (не более одного на пользователя)")
            .Produces<AccountDto>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .RequireUserHeader();

        group.MapPost("/top-up", async (
                HttpContext http, [FromBody] TopUpRequest request,
                [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
                AccountsService service, CancellationToken ct) =>
            {
                if (!UserHeader.TryGet(http, out var userId, out var error)) return error!;
                if (Money.Validate(request.Amount) is { } amountError)
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["amount"] = [amountError] });
                if (idempotencyKey is { Length: > 128 })
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["Idempotency-Key"] = ["Max length is 128."] });

                var (status, account) = await service.TopUpAsync(userId, request.Amount,
                    string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey, ct);

                return status switch
                {
                    TopUpStatus.Done or TopUpStatus.Replayed => Results.Ok(account),
                    TopUpStatus.AccountNotFound => Results.Problem(title: "Account not found",
                        detail: "Create an account first (POST /accounts).", statusCode: StatusCodes.Status404NotFound),
                    TopUpStatus.IdempotencyKeyReused => Results.Problem(title: "Idempotency key reused",
                        detail: "This Idempotency-Key was already used with a different amount.",
                        statusCode: StatusCodes.Status422UnprocessableEntity),
                    _ => Results.StatusCode(500)
                };
            })
            .WithName("TopUpAccount")
            .WithSummary("Пополнить счёт")
            .WithDescription("Необязательный заголовок Idempotency-Key: повтор запроса с тем же ключом не пополнит счёт второй раз.")
            .Produces<AccountDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .RequireUserHeader();

        group.MapGet("/balance", async (HttpContext http, AccountsService service, CancellationToken ct) =>
            {
                if (!UserHeader.TryGet(http, out var userId, out var error)) return error!;
                var account = await service.GetAsync(userId, ct);
                return account is null
                    ? Results.Problem(title: "Account not found", statusCode: StatusCodes.Status404NotFound)
                    : Results.Ok(account);
            })
            .WithName("GetBalance")
            .WithSummary("Посмотреть баланс счёта")
            .Produces<AccountDto>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .RequireUserHeader();

        group.MapGet("/operations", async (HttpContext http, AccountsService service, CancellationToken ct) =>
            {
                if (!UserHeader.TryGet(http, out var userId, out var error)) return error!;
                var ops = await service.GetOperationsAsync(userId, ct);
                return ops is null
                    ? Results.Problem(title: "Account not found", statusCode: StatusCodes.Status404NotFound)
                    : Results.Ok(ops);
            })
            .WithName("GetOperations")
            .WithSummary("Журнал операций по счёту (для проверки: одно списание на заказ)")
            .Produces<IReadOnlyList<OperationDto>>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .RequireUserHeader();

        return app;
    }
}
