using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using SeatHold.Api;
using SeatHold.Core;

namespace SeatHold.Tests;

public sealed class ExpiredHoldSweeperTests
{
    [Fact]
    public async Task Sweeps_on_timer_ticks_survives_errors_and_stops_cleanly()
    {
        var clock = new TrackingTimeProvider(new DateTimeOffset(2026, 6, 1, 18, 0, 0, TimeSpan.Zero));
        var calls = 0;
        var errorLogged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new CountingSweepStore(() =>
        {
            var n = Interlocked.Increment(ref calls);
            if (n == 1)
            {
                throw new InvalidOperationException("transient sweep failure");
            }
            secondDone.TrySetResult();
            return 3;
        });
        var logger = new SignalLogger<ExpiredHoldSweeper>(level =>
        {
            if (level == LogLevel.Warning)
            {
                errorLogged.TrySetResult();
            }
        });

        var sweeper = new ExpiredHoldSweeper(store, new StoreSettings { SweepSeconds = 5 }, clock, logger);

        await sweeper.StartAsync(CancellationToken.None);
        await clock.TimerCreated.WaitAsync(TimeSpan.FromSeconds(5));

        clock.Advance(TimeSpan.FromSeconds(5));
        await errorLogged.Task.WaitAsync(TimeSpan.FromSeconds(5));

        clock.Advance(TimeSpan.FromSeconds(5));
        await secondDone.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await sweeper.StopAsync(CancellationToken.None);

        Assert.Equal(2, Volatile.Read(ref calls));
    }

    private sealed class TrackingTimeProvider(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private readonly TaskCompletionSource _timerCreated = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task TimerCreated => _timerCreated.Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            _timerCreated.TrySetResult();
            return timer;
        }
    }

    private sealed class SignalLogger<T>(Action<LogLevel> onLog) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            onLog(logLevel);
    }

    private sealed class CountingSweepStore(Func<int> onSweep) : ISeatStore
    {
        public Task<int> CreateSeatsAsync(string eventId, IReadOnlyList<string> seatIds, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<HoldResult> TryHoldAsync(string eventId, IReadOnlyList<string> seatIds, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<ConfirmResult> ConfirmAsync(string holdId, string idempotencyKey, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<ReleaseOutcome> ReleaseAsync(string holdId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<Seat>> GetSeatMapAsync(string eventId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<int> SweepExpiredHoldsAsync(CancellationToken ct = default) =>
            Task.FromResult(onSweep());
    }
}
