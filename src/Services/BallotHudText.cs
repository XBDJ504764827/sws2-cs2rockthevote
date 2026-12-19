using System.Globalization;

namespace Sws2Cs2RockTheVote.Services;

/// <summary>Formatting helpers for the live RTV ballot HUD.</summary>
internal static class BallotHudText
{
    /// <summary>Whole seconds left, rounded up so a fresh countdown starts at its full duration.</summary>
    public static int RemainingSeconds(DateTimeOffset deadline, DateTimeOffset now)
    {
        var remaining = deadline - now;
        if (remaining <= TimeSpan.Zero) return 0;
        return (int)Math.Ceiling(remaining.TotalSeconds);
    }

    /// <summary>Short clock used by the MapVote HUD, for example 0:58.</summary>
    public static string FormatCountdown(int seconds)
    {
        var clamped = Math.Max(0, seconds);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{clamped / 60}:{clamped % 60:00}");
    }
}
