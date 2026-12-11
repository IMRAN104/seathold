namespace SeatHold.Core;

/// <summary>
/// The store kept running into other in-flight writes on the same items and
/// gave up before it could decide anything. Nothing was changed; the caller
/// can simply try again.
/// </summary>
public sealed class SeatStoreBusyException(string message, Exception? inner = null) : Exception(message, inner);
