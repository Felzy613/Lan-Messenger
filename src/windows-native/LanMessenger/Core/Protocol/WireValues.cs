namespace LanMessenger.Core.Protocol;

// Values a peer puts in a packet that something here later trusts: a date that
// gets formatted, an id that becomes part of a file name. Anybody on the LAN can
// send any JSON, so both are checked on arrival. The Swift twin is
// WireValues.swift and the two must accept the same set.

/// <summary>
/// Unix seconds as they arrive in <c>timestamp</c>, <c>edited_at</c> and relay
/// records.
///
/// A bad one is not a cosmetic problem. <c>DateTimeOffset</c> throws on
/// <c>1e300</c>, which broke the conversation list at every launch afterwards,
/// and System.Text.Json refuses to write an infinite one, so every later history
/// save failed.
/// </summary>
public static class WireTimestamp
{
    /// 1 January 2100, in Unix seconds.
    public const double Latest = 4_102_444_800;

    // NaN and the infinities fail these comparisons by themselves.
    public static bool IsValid(double seconds) => seconds >= 0 && seconds <= Latest;

    /// <paramref name="seconds"/>, or <paramref name="fallback"/> when it is not
    /// a usable date.
    public static double Usable(double seconds, double fallback) =>
        IsValid(seconds) ? seconds : fallback;
}

/// <summary>
/// <c>message_id</c> and <c>transfer_id</c>: 32 lowercase hex characters. Every
/// version ever shipped generates them that way, and the relay Worker requires it.
/// </summary>
public static class WireId
{
    public static bool IsValid(string? id) =>
        id is { Length: 32 } && id.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
}
