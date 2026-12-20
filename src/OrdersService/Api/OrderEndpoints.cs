using VyshMarket.BuildingBlocks.Web;
using VyshMarket.Orders.Application;
using VyshMarket.Orders.Domain;

namespace VyshMarket.Orders.Api;

/// <summary>Тело запроса на создание заказа.</summary>
/// <param name="Amount">Сумма заказа, &gt; 0, не более 2 знаков после запятой.</param>
/// <param name="Description">Описание заказа (до 500 символов).</param>
public sealed record CreateOrderRequest(decimal Amount, string? Description);

public static class OrderEndpoints
{
    public static IEndpointRouteBuilder MapOrderEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/orders").WithTags("Orders (Orders Service)");

        group.MapPost("", async (HttpContext http, CreateOrderRequest request, OrdersAppService service, CancellationToken ct) =>
            {
                if (!UserHeader.TryGet(http, out var userId, out var error)) return error!;
                var errors = Order.Validate(request.Amount, request.Description);
                if (errors.Count > 0) return Results.ValidationProblem(errors);

                var order = await service.CreateAsync(userId, request.Amount, request.Description!, ct);
                // 202: заказ принят, оплата пройдёт асинхронно — статус смотрим через GET /orders/{id}.
                return Results.Accepted($"/orders/{order.Id}", order);
            })
            .WithName("CreateOrder")
            .WithSummary("Создать заказ (асинхронно запускает оплату)")
            .WithDescription("Заказ создаётся в статусе NEW. Затем Payments Service списывает деньги, и статус становится FINISHED или CANCELLED.")
            .Produces<OrderDto>(StatusCodes.Status202Accepted)
            .ProducesValidationProblem()
            .RequireUserHeader();

        group.MapGet("", async (HttpContext http, OrdersAppService service, CancellationToken ct) =>
            {
                if (!UserHeader.TryGet(http, out var userId, out var error)) return error!;
                return Results.Ok(await service.ListAsync(userId, ct));
            })
            .WithName("ListOrders")
            .WithSummary("Список заказов пользователя")
            .Produces<IReadOnlyList<OrderDto>>()
            .RequireUserHeader();

        group.MapGet("/{orderId:guid}", async (HttpContext http, Guid orderId, OrdersAppService service, CancellationToken ct) =>
            {
                if (!UserHeader.TryGet(http, out var userId, out var error)) return error!;
                var order = await service.GetAsync(userId, orderId, ct);
                return order is null
                    ? Results.Problem(title: "Order not found", statusCode: StatusCodes.Status404NotFound)
                    : Results.Ok(order);
            })
            .WithName("GetOrder")
            .WithSummary("Заказ целиком (включая статус)")
            .Produces<OrderDto>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .RequireUserHeader();

        group.MapGet("/{orderId:guid}/status", async (HttpContext http, Guid orderId, OrdersAppService service, CancellationToken ct) =>
            {
                if (!UserHeader.TryGet(http, out var userId, out var error)) return error!;
                var order = await service.GetAsync(userId, orderId, ct);
                return order is null
                    ? Results.Problem(title: "Order not found", statusCode: StatusCodes.Status404NotFound)
                    : Results.Ok(new OrderStatusDto(order.Id, order.Status, order.FailureReason));
            })
            .WithName("GetOrderStatus")
            .WithSummary("Статус отдельного заказа")
            .Produces<OrderStatusDto>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .RequireUserHeader();

        return app;
    }
}
