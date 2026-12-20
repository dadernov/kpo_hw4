using Microsoft.Extensions.Logging;

namespace VyshMarket.BuildingBlocks;

public static class Retry
{
    /// <summary>Повторяет операцию с экспоненциальной задержкой (до 10 c), пока она не выполнится или не отменят.</summary>
    public static async Task<T> ForeverAsync<T>(Func<Task<T>> action, ILogger logger, string what, CancellationToken ct)
    {
        var delay = TimeSpan.FromMilliseconds(500);
        var attempt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await action();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                attempt++;
                logger.LogWarning("{What} failed (attempt {Attempt}): {Error}. Retrying in {Delay}",
                    what, attempt, ex.Message, delay);
                await Task.Delay(delay, ct);
                delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 10_000));
            }
        }
    }

    public static Task ForeverAsync(Func<Task> action, ILogger logger, string what, CancellationToken ct) =>
        ForeverAsync(async () => { await action(); return true; }, logger, what, ct);
}
