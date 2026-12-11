using SeatHold.Core;

namespace SeatHold.Api;

/// <summary>
/// Writes lapsed holds back to available every so often. Buyers never wait on
/// this: an expired hold is claimable the moment it lapses. The sweep only
/// keeps the stored seat rows tidy.
/// </summary>
public sealed class ExpiredHoldSweeper(
    ISeatStore store, StoreSettings settings, TimeProvider clock, ILogger<ExpiredHoldSweeper> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.SweepSeconds), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var reset = await store.SweepExpiredHoldsAsync(stoppingToken);
                if (reset > 0)
                {
                    log.LogInformation("Sweep put {Count} lapsed seats back", reset);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Next tick will try again, and nothing is wrong for buyers meanwhile.
                log.LogWarning(ex, "Sweep failed, will retry next tick");
            }
        }
    }
}
