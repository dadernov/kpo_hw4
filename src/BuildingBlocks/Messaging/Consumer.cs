using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace VyshMarket.BuildingBlocks.Messaging;

public enum ConsumeOutcome
{
    /// <summary>Сообщение обработано (или уже было обработано) — ack.</summary>
    Ack,
    /// <summary>Временная ошибка — nack с requeue. После Topology.DeliveryLimit попыток брокер переложит в DLQ.</summary>
    Retry,
    /// <summary>Сообщение некорректно и никогда не будет обработано — сразу в DLQ.</summary>
    Reject
}

/// <summary>
/// Базовый потребитель RabbitMQ: ручные подтверждения (manual ack) — ack отправляется
/// ТОЛЬКО после того, как результат обработки зафиксирован в БД. Это даёт at-least-once.
/// </summary>
public abstract class RabbitConsumerWorker : BackgroundService
{
    private readonly RabbitMqConnectionProvider _rabbit;
    protected readonly ILogger Logger;
    private IModel? _channel;

    protected RabbitConsumerWorker(RabbitMqConnectionProvider rabbit, ILogger logger)
    {
        _rabbit = rabbit;
        Logger = logger;
    }

    protected abstract string QueueName { get; }
    protected virtual ushort PrefetchCount => 20;

    /// <summary>~1 минута повторов на одну доставку; с x-delivery-limit=10 это ~10 минут до DLQ.</summary>
    protected virtual int MaxHandleAttempts => 8;

    protected abstract Task<ConsumeOutcome> HandleAsync(BasicDeliverEventArgs message, CancellationToken ct);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var connection = await _rabbit.GetConnectionAsync(stoppingToken);
                _channel = connection.CreateModel();
                _channel.BasicQos(0, PrefetchCount, global: false);

                var consumer = new AsyncEventingBasicConsumer(_channel);
                consumer.Received += async (_, ea) => await OnReceivedAsync(ea, stoppingToken);
                _channel.BasicConsume(QueueName, autoAck: false, consumer);
                Logger.LogInformation("Consuming from {Queue}", QueueName);

                // Держим канал, пока он жив; при обрыве — пересоздаём.
                while (!stoppingToken.IsCancellationRequested && _channel.IsOpen)
                    await Task.Delay(1000, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Consumer for {Queue} failed, restarting", QueueName);
                await Task.Delay(2000, stoppingToken);
            }
            finally
            {
                try { _channel?.Dispose(); } catch { /* ignore */ }
                _channel = null;
            }
        }
    }

    private async Task OnReceivedAsync(BasicDeliverEventArgs ea, CancellationToken ct)
    {
        var channel = _channel;
        if (channel is null) return;

        // Временные сбои (например, БД недоступна) повторяем прямо здесь с экспоненциальной паузой,
        // удерживая сообщение неподтверждённым: оно не теряется и не «сгорает» о x-delivery-limit
        // за несколько секунд простоя БД. Только после серии неудач — nack с requeue.
        ConsumeOutcome outcome;
        var attempt = 0;
        var delay = TimeSpan.FromMilliseconds(500);
        while (true)
        {
            try
            {
                outcome = await HandleAsync(ea, ct);
                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return; // остановка сервиса: не подтверждаем, брокер переотправит сообщение
            }
            catch (Exception ex)
            {
                attempt++;
                if (attempt >= MaxHandleAttempts)
                {
                    Logger.LogError(ex, "Failed to handle message {MessageId} from {Queue} after {Attempts} attempts, requeue",
                        ea.BasicProperties?.MessageId, QueueName, attempt);
                    outcome = ConsumeOutcome.Retry;
                    break;
                }
                Logger.LogWarning("Handling message {MessageId} failed (attempt {Attempt}): {Error}. Retry in {Delay}",
                    ea.BasicProperties?.MessageId, attempt, ex.Message, delay);
                try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { return; }
                delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 15_000));
            }
        }

        try
        {
            switch (outcome)
            {
                case ConsumeOutcome.Ack:
                    channel.BasicAck(ea.DeliveryTag, multiple: false);
                    break;
                case ConsumeOutcome.Retry:
                    channel.BasicNack(ea.DeliveryTag, multiple: false, requeue: true);
                    break;
                case ConsumeOutcome.Reject:
                    channel.BasicReject(ea.DeliveryTag, requeue: false); // -> dead-letter exchange
                    break;
            }
        }
        catch (Exception ex)
        {
            // Канал упал до ack: брокер переотправит сообщение — обработка идемпотентна.
            Logger.LogWarning(ex, "Could not settle message {MessageId}", ea.BasicProperties?.MessageId);
        }
    }

    public override void Dispose()
    {
        try { _channel?.Dispose(); } catch { /* ignore */ }
        base.Dispose();
    }
}
