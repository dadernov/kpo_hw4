// API Gateway отвечает ТОЛЬКО за маршрутизацию (YARP reverse proxy) — бизнес-логики здесь нет.
//   /accounts/**                      -> Payments Service
//   /orders/**                        -> Orders Service
//   /swagger/{payments|orders}/...    -> swagger.json соответствующего сервиса
//   /swagger                          -> единый Swagger UI для обоих сервисов (запросы идут через gateway)

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"));

var app = builder.Build();

app.UseSwaggerUI(c =>
{
    c.RoutePrefix = "swagger";
    c.DocumentTitle = "ВышМаркет API Gateway";
    c.SwaggerEndpoint("/swagger/orders/v1/swagger.json", "Orders Service");
    c.SwaggerEndpoint("/swagger/payments/v1/swagger.json", "Payments Service");
});

app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();
app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));
app.MapReverseProxy();

app.Run();
