using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;

namespace VyshMarket.BuildingBlocks.Web;

public static class UserHeader
{
    /// <summary>
    /// Идентификатор пользователя приходит от инфраструктуры компании в каждом запросе.
    /// При тестировании указывается вручную (Swagger / Postman).
    /// </summary>
    public const string Name = "X-User-Id";

    public static bool TryGet(HttpContext http, out Guid userId, out IResult? error)
    {
        error = null;
        if (http.Request.Headers.TryGetValue(Name, out var raw) && Guid.TryParse(raw.ToString(), out userId) && userId != Guid.Empty)
            return true;

        userId = Guid.Empty;
        error = Results.Problem(
            title: "Missing or invalid user id",
            detail: $"Header '{Name}' with a non-empty GUID is required.",
            statusCode: StatusCodes.Status400BadRequest);
        return false;
    }
}

public static class OpenApiExtensions
{
    /// <summary>Добавляет в Swagger обязательный заголовок X-User-Id.</summary>
    public static TBuilder RequireUserHeader<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.WithOpenApi(op =>
        {
            op.Parameters.Add(new OpenApiParameter
            {
                Name = UserHeader.Name,
                In = ParameterLocation.Header,
                Required = true,
                Description = "Идентификатор пользователя (GUID), в проде проставляется инфраструктурой",
                Schema = new OpenApiSchema { Type = "string", Format = "uuid" },
                Example = new OpenApiString("11111111-1111-1111-1111-111111111111")
            });
            return op;
        });
}
