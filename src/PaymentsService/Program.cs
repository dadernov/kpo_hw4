using System.Reflection;
using Microsoft.OpenApi.Models;
using Npgsql;
using VyshMarket.BuildingBlocks.Persistence;
using VyshMarket.BuildingBlocks.Web;
using VyshMarket.Payments.Api;
using VyshMarket.Payments.Application;
using VyshMarket.Payments.Infrastructure;
using VyshMarket.Payments.Messaging;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceInfrastructure();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "ВышМаркет — Payments Service",
        Version = "v1",
        Description = "Счета пользователей: создание, пополнение, баланс. Оплата заказов — асинхронно через RabbitMQ (Inbox + Outbox)."
    });
    var xml = Path.Combine(AppContext.BaseDirectory, $"{Assembly.GetExecutingAssembly().GetName().Name}.xml");
    if (File.Exists(xml)) c.IncludeXmlComments(xml);
});

builder.Services.AddSingleton<AccountsService>();
builder.Services.AddSingleton<PaymentProcessor>();
builder.Services.AddHostedService<PaymentRequestedConsumer>(); // Inbox, часть 1
builder.Services.AddHostedService<InboxProcessorWorker>();     // Inbox, часть 2 + Outbox, часть 1

var app = builder.Build();

await DbInitializer.InitializeAsync(
    app.Services.GetRequiredService<NpgsqlDataSource>(), Schema.Ddl,
    app.Services.GetRequiredService<ILogger<Program>>());

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseSwagger();
app.UseSwaggerUI(c => c.SwaggerEndpoint("/swagger/v1/swagger.json", "Payments v1"));

app.MapHealth();
app.MapAccountEndpoints();

app.Run();
