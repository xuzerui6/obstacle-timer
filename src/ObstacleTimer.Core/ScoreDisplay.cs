using System.Globalization;

namespace ObstacleTimer.Core;

// Presentation only. Raw microseconds remain authoritative for ranking and mixed sums.
public static class ScoreDisplay
{
    public static string Seconds(long us) => (us / 10_000 / 100m).ToString("F2", CultureInfo.InvariantCulture);
    public static string Team(string value) =>
        decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds)
        ? (decimal.Truncate(seconds * 100m) / 100m).ToString("F2", CultureInfo.InvariantCulture) : value;
}
