using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using VyshMarket.Contracts;

namespace VyshMarket.BuildingBlocks.Messaging;

public sealed class RabbitMqOptions
{
    public const string Section = "RabbitMq";

    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string User { get; set; } = "guest";
    public string Password { get; set; } = "guest";
    public string VirtualHost { get; set; } = "/";
}

/// <summary>
/// Одно долгоживущее AMQP-соединение на процесс. Каналы (IModel) не потокобезопасны,
/// поэтому каждый воркер открывает свой канал.
/// Соединение создаётся лениво и с повторами — сервис не падает, если брокер ещё не поднялся.
/// </summary>
public sealed class RabbitMqConnectionProvider : IDisposable
{
    private readonly RabbitMqOptions _options;
    private readonly ILogger<RabbitMqConnectionProvider> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IConnection? _connection;

    public RabbitMqConnectionProvider(IOptions<RabbitMqOptions> options, ILogger<RabbitMqConnectionProvider> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IConnection> GetConnectionAsync(CancellationToken ct)
    {
        if (_connection is { IsOpen: true }) return _connection;

        await _lock.WaitAsync(ct);
        try
        {
            if (_connection is { IsOpen: true }) return _connection;
            _connection?.Dispose();

            var factory = new ConnectionFactory
            {
                HostName = _options.Host,
                Port = _options.Port,
                UserName = _options.User,
                Password = _options.Password,
                VirtualHost = _options.VirtualHost,
                DispatchConsumersAsync = true,
                // Восстановление делаем сами: при обрыве соединение пересоздаётся здесь,
                // топология объявляется заново, воркеры пересоздают свои каналы и консьюмеры.
                AutomaticRecoveryEnabled = false,
                RequestedHeartbeat = TimeSpan.FromSeconds(30),
                ClientProvidedName = AppDomain.CurrentDomain.FriendlyName
            };

            _connection = await Retry.ForeverAsync(
                () => Task.FromResult(factory.CreateConnection()),
                _logger, "RabbitMQ connection", ct);

            using var channel = _connection.CreateModel();
            TopologyDeclarer.Declare(channel);
            _logger.LogInformation("Connected to RabbitMQ {Host}:{Port}, topology declared", _options.Host, _options.Port);
            return _connection;
        }
        finally
        {
            _lock.Release();
        }
    }

    public void Dispose() => _connection?.Dispose();
}

public static class TopologyDeclarer
{
    /// <summary>
    /// Durable direct exchange + quorum-очереди (реплицируемые, переживают рестарт брокера)
    /// с ограничением числа доставок и dead-letter очередью для «ядовитых» сообщений.
    /// Объявление идемпотентно — оба сервиса вызывают его при старте.
    /// </summary>
    public static void Declare(IModel channel)
    {
        channel.ExchangeDeclare(Topology.Exchange, ExchangeType.Direct, durable: true, autoDelete: false);
        channel.ExchangeDeclare(Topology.DeadLetterExchange, ExchangeType.Direct, durable: true, autoDelete: false);

        DeclareQueue(channel, Topology.PaymentsQueue, Topology.PaymentRequestedRoutingKey);
        DeclareQueue(channel, Topology.OrdersQueue, Topology.PaymentResultRoutingKey);
    }

    private static void DeclareQueue(IModel channel, string queue, string routingKey)
    {
        var dlq = Topology.DeadLetterQueue(queue);
        channel.QueueDeclare(dlq, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object> { ["x-queue-type"] = "quorum" });
        channel.QueueBind(dlq, Topology.DeadLetterExchange, routingKey);

        channel.QueueDeclare(queue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object>
            {
                ["x-queue-type"] = "quorum",
                ["x-delivery-limit"] = Topology.DeliveryLimit,
                ["x-dead-letter-exchange"] = Topology.DeadLetterExchange
            });
        channel.QueueBind(queue, Topology.Exchange, routingKey);
    }
}
