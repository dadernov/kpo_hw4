using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using VyshMarket.BuildingBlocks.Messaging;

namespace VyshMarket.BuildingBlocks.Web;

public static class ServiceHosting
{
    /// <summary>Общая инфраструктура микросервиса: JSON, БД, RabbitMQ, outbox-релей, health.</summary>
    public static WebApplicationBuilder AddServiceInfrastructure(this WebApplicationBuilder builder)
    {
        DefaultTypeMap.MatchNamesWithUnderscores = true;

        builder.Services.ConfigureHttpJsonOptions(o => ConfigureJson(o.SerializerOptions));
        // Swashbuckle читает настройки MVC — дублируем, чтобы схемы в Swagger совпадали с реальным JSON.
        builder.Services.Configure<Microsoft.AspNetCore.Mvc.JsonOptions>(o => ConfigureJson(o.JsonSerializerOptions));

        var connectionString = builder.Configuration.GetConnectionString("Default")
            ?? throw new InvalidOperationException("ConnectionStrings:Default is not configured");
        builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));

        builder.Services.Configure<RabbitMqOptions>(builder.Configuration.GetSection(RabbitMqOptions.Section));
        builder.Services.Configure<OutboxOptions>(builder.Configuration.GetSection(OutboxOptions.Section));
        builder.Services.AddSingleton<RabbitMqConnectionProvider>();
        builder.Services.AddHostedService<OutboxPublisherWorker>();

        builder.Services.AddProblemDetails();
        builder.Services.AddEndpointsApiExplorer();
        return builder;
    }

    public static void ConfigureJson(JsonSerializerOptions o)
    {
        o.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseUpper));
    }

    public static WebApplication MapHealth(this WebApplication app)
    {
        app.MapGet("/health", async (NpgsqlDataSource db, CancellationToken ct) =>
        {
            try
            {
                await using var conn = await db.OpenConnectionAsync(ct);
                await conn.ExecuteScalarAsync<int>("SELECT 1");
                return Results.Ok(new { status = "healthy" });
            }
            catch (Exception ex)
            {
                return Results.Json(new { status = "unhealthy", error = ex.Message }, statusCode: 503);
            }
        }).ExcludeFromDescription();
        return app;
    }
}
