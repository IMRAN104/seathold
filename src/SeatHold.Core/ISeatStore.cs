namespace SeatHold.Core;

/// <summary>
/// The seat store. Every rule about who gets a seat lives behind this
/// interface, and every implementation has to enforce it inside the storage
/// write itself (a conditional write, or a lock in the in-memory version).
/// Callers never read-then-write to decide availability.
/// </summary>
/// <remarks>
/// Time comes from the TimeProvider the store was built with. A hold is live
/// while now &lt;= expiresAt and claimable once now &gt; expiresAt. Nothing
/// has to run at expiry for a lapsed seat to become claimable: the next hold
/// attempt checks the expiry itself. The sweeper and any TTL cleanup are only
/// there to tidy the stored state.
/// </remarks>
public interface ISeatStore
{
    /// <summary>
    /// Creates the seats for an event as available. Seats that already exist
    /// are left untouched, so running a seed twice is harmless. Returns the
    /// number of seats actually created.
    /// </summary>
    Task<int> CreateSeatsAsync(string eventId, IReadOnlyList<string> seatIds, CancellationToken ct = default);

    /// <summary>
    /// Holds all the requested seats or none of them. A seat can be taken if
    /// it is available or its current hold has lapsed. Losing the race is
    /// reported as <see cref="HoldOutcome.SeatsTaken"/>, not thrown.
    /// </summary>
    Task<HoldResult> TryHoldAsync(string eventId, IReadOnlyList<string> seatIds, CancellationToken ct = default);

    /// <summary>
    /// Turns a live hold into an order. The idempotency key identifies the
    /// purchase: calling again with the same key and hold returns the same
    /// order and changes nothing. The seats flip to sold and the order is
    /// written in one atomic step, so there is never a sold seat without an
    /// order or an order without its seats.
    /// </summary>
    /// <exception cref="SeatStoreBusyException">
    /// Thrown when concurrent writes keep conflicting after retries; nothing was written and the call is safe to retry.
    /// </exception>
    Task<ConfirmResult> ConfirmAsync(string holdId, string idempotencyKey, CancellationToken ct = default);

    /// <summary>
    /// Gives the seats of a hold back. Only seats still carrying this hold id
    /// are touched, so releasing a lapsed hold never frees a seat that a
    /// later buyer has since claimed. A confirmed hold cannot be released.
    /// </summary>
    /// <exception cref="SeatStoreBusyException">
    /// Thrown when concurrent writes keep conflicting after retries; nothing was written and the call is safe to retry.
    /// </exception>
    Task<ReleaseOutcome> ReleaseAsync(string holdId, CancellationToken ct = default);

    /// <summary>
    /// All seats of an event in row and number order, as a buyer would see
    /// them now. Lapsed holds come back as available.
    /// </summary>
    Task<IReadOnlyList<Seat>> GetSeatMapAsync(string eventId, CancellationToken ct = default);

    /// <summary>
    /// Writes lapsed holds back to available. Correctness does not depend on
    /// this ever running; it keeps the stored data honest for reporting.
    /// Returns how many seats were reset.
    /// </summary>
    Task<int> SweepExpiredHoldsAsync(CancellationToken ct = default);
}
