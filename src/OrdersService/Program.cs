using System.Reflection;
using Microsoft.OpenApi.Models;
using Npgsql;
using VyshMarket.BuildingBlocks.Persistence;
using VyshMarket.BuildingBlocks.Web;
using VyshMarket.Orders.Api;
using VyshMarket.Orders.Application;
using VyshMarket.Orders.Infrastructure;
using VyshMarket.Orders.Messaging;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceInfrastructure(); // включает OutboxPublisherWorker (Outbox, часть 2)
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "ВышМаркет — Orders Service",
        Version = "v1",
        Description = "Заказы: создание (асинхронная оплата через Transactional Outbox), список, статус."
    });
    var xml = Path.Combine(AppContext.BaseDirectory, $"{Assembly.GetExecutingAssembly().GetName().Name}.xml");
    if (File.Exists(xml)) c.IncludeXmlComments(xml);
});

builder.Services.AddSingleton<OrdersAppService>();
builder.Services.AddHostedService<PaymentResultConsumer>();

var app = builder.Build();

await DbInitializer.InitializeAsync(
    app.Services.GetRequiredService<NpgsqlDataSource>(), Schema.Ddl,
    app.Services.GetRequiredService<ILogger<Program>>());

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseSwagger();
app.UseSwaggerUI(c => c.SwaggerEndpoint("/swagger/v1/swagger.json", "Orders v1"));

app.MapHealth();
app.MapOrderEndpoints();

app.Run();
