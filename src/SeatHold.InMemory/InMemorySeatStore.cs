using SeatHold.Core;

namespace SeatHold.InMemory;

/// <summary>
/// Same rules as the DynamoDB store, enforced under one lock instead of
/// condition expressions. Every check and write for an operation happens
/// inside the lock, which is what a conditional write gives you for free.
/// Good for tests, the demo and running the API without any AWS setup.
/// </summary>
public sealed class InMemorySeatStore : ISeatStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Dictionary<string, Seat>> _events = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Hold> _holds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Order> _ordersByKey = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;
    private readonly SeatHoldOptions _options;

    public InMemorySeatStore(TimeProvider clock, SeatHoldOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
        var resolved = options ?? new SeatHoldOptions();
        if (resolved.HoldDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), resolved.HoldDuration, "HoldDuration must be positive.");
        }
        if (resolved.MaxSeatsPerHold is < 1 or > SeatHoldOptions.MaxSeatsLimit)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), resolved.MaxSeatsPerHold, $"MaxSeatsPerHold must be 1 to {SeatHoldOptions.MaxSeatsLimit}.");
        }
        _options = new SeatHoldOptions
        {
            HoldDuration = resolved.HoldDuration,
            MaxSeatsPerHold = resolved.MaxSeatsPerHold,
        };
    }

    public Task<int> CreateSeatsAsync(string eventId, IReadOnlyList<string> seatIds, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        HoldRequestRules.CheckEventId(eventId);
        HoldRequestRules.CheckSeedSeatIds(seatIds);

        var created = 0;
        lock (_gate)
        {
            if (!_events.TryGetValue(eventId, out var seats))
            {
                seats = new Dictionary<string, Seat>(StringComparer.Ordinal);
                _events[eventId] = seats;
            }
            foreach (var seatId in seatIds)
            {
                ct.ThrowIfCancellationRequested();
                if (seats.TryAdd(seatId, new Seat(eventId, seatId, SeatStatus.Available, null, null, 0)))
                {
                    created++;
                }
            }
        }
        return Task.FromResult(created);
    }

    public Task<HoldResult> TryHoldAsync(string eventId, IReadOnlyList<string> seatIds, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        HoldRequestRules.CheckEventId(eventId);
        var problem = HoldRequestRules.Problem(seatIds, _options.MaxSeatsPerHold);
        if (problem is not null)
        {
            throw new ArgumentException(problem, nameof(seatIds));
        }

        lock (_gate)
        {
            var now = StoreTime.Now(_clock);
            if (!_events.TryGetValue(eventId, out var seats))
            {
                return Task.FromResult(HoldResult.Unknown(seatIds));
            }

            var missing = seatIds.Where(id => !seats.ContainsKey(id)).ToList();
            if (missing.Count > 0)
            {
                return Task.FromResult(HoldResult.Unknown(missing));
            }

            var taken = seatIds.Where(id => !seats[id].IsClaimableAt(now)).ToList();
            if (taken.Count > 0)
            {
                return Task.FromResult(HoldResult.Taken(taken));
            }

            var hold = Hold.Create(eventId, seatIds, now, _options.HoldDuration);
            foreach (var id in seatIds)
            {
                var seat = seats[id];
                seats[id] = seat with
                {
                    Status = SeatStatus.Held,
                    HoldId = hold.HoldId,
                    HoldExpiresAt = hold.ExpiresAt,
                    Version = seat.Version + 1,
                };
            }
            _holds[hold.HoldId] = hold;
            return Task.FromResult(HoldResult.Won(hold));
        }
    }

    public Task<ConfirmResult> ConfirmAsync(string holdId, string idempotencyKey, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(holdId);
        HoldRequestRules.CheckIdempotencyKey(idempotencyKey);
        lock (_gate)
        {
            var now = StoreTime.Now(_clock);

            if (_ordersByKey.TryGetValue(idempotencyKey, out var existing))
            {
                return Task.FromResult(existing.HoldId == holdId
                    ? ConfirmResult.Replay(existing)
                    : ConfirmResult.Failed(ConfirmOutcome.KeyReused));
            }

            if (!_holds.TryGetValue(holdId, out var hold))
            {
                return Task.FromResult(ConfirmResult.Failed(ConfirmOutcome.HoldNotFound));
            }
            if (hold.State == HoldState.Confirmed)
            {
                return Task.FromResult(ConfirmResult.Failed(ConfirmOutcome.ConfirmedWithOtherKey));
            }

            var seats = _events[hold.EventId];
            // The hold record alone is not proof: a lapsed hold's seats can
            // have been claimed by someone else already, so check every seat.
            var stillOurs = hold.SeatIds.All(id =>
                seats[id] is { } s && s.HoldId == holdId && s.IsHeldAt(now));
            if (hold.IsExpiredAt(now) || !stillOurs)
            {
                return Task.FromResult(ConfirmResult.Failed(ConfirmOutcome.HoldExpired));
            }

            foreach (var id in hold.SeatIds)
            {
                var seat = seats[id];
                seats[id] = seat with { Status = SeatStatus.Sold, HoldExpiresAt = null, Version = seat.Version + 1 };
            }
            var order = new Order(Order.NewId(), idempotencyKey, holdId, hold.EventId, hold.SeatIds, now);
            _holds[holdId] = hold with { State = HoldState.Confirmed, IdempotencyKey = idempotencyKey };
            _ordersByKey[idempotencyKey] = order;
            return Task.FromResult(ConfirmResult.New(order));
        }
    }

    public Task<ReleaseOutcome> ReleaseAsync(string holdId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(holdId);
        lock (_gate)
        {
            if (!_holds.TryGetValue(holdId, out var hold))
            {
                return Task.FromResult(ReleaseOutcome.HoldNotFound);
            }
            if (hold.State == HoldState.Confirmed)
            {
                return Task.FromResult(ReleaseOutcome.AlreadySold);
            }

            _holds.Remove(holdId);
            var seats = _events[hold.EventId];
            foreach (var id in hold.SeatIds)
            {
                var seat = seats[id];
                if (seat.Status == SeatStatus.Held && seat.HoldId == holdId)
                {
                    seats[id] = ToAvailable(seat);
                }
            }
            return Task.FromResult(ReleaseOutcome.Released);
        }
    }

    public Task<IReadOnlyList<Seat>> GetSeatMapAsync(string eventId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        HoldRequestRules.CheckEventId(eventId);
        lock (_gate)
        {
            var now = StoreTime.Now(_clock);
            IReadOnlyList<Seat> map = _events.TryGetValue(eventId, out var seats)
                ? seats.Values.Select(s => s.AsSeenAt(now)).OrderBy(s => s.SeatId, SeatIds.Order).ToList()
                : [];
            return Task.FromResult(map);
        }
    }

    public Task<int> SweepExpiredHoldsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var reset = 0;
        lock (_gate)
        {
            var now = StoreTime.Now(_clock);
            foreach (var seats in _events.Values)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var seat in seats.Values.Where(s => s.Status == SeatStatus.Held && s.IsClaimableAt(now)).ToList())
                {
                    ct.ThrowIfCancellationRequested();
                    seats[seat.SeatId] = ToAvailable(seat);
                    reset++;
                }
            }
        }
        return Task.FromResult(reset);
    }

    private static Seat ToAvailable(Seat seat) => seat with
    {
        Status = SeatStatus.Available,
        HoldId = null,
        HoldExpiresAt = null,
        Version = seat.Version + 1,
    };
}
