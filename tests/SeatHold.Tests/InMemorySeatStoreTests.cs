using SeatHold.Core;
using SeatHold.InMemory;

namespace SeatHold.Tests;

public sealed class InMemorySeatStoreTests : SeatStoreContract
{
    protected override Task<ISeatStore> CreateStoreAsync(TimeProvider clock, SeatHoldOptions options) =>
        Task.FromResult<ISeatStore>(new InMemorySeatStore(clock, options));
}
