using System.Globalization;

namespace Ayakta.Web.Monitoring;

/// <summary>Parses expected status codes such as "200-399" or "200, 204, 301-302".</summary>
public static class StatusCodeRange
{
    public static bool TryParse(string? text, out List<(int From, int To)> ranges)
    {
        ranges = [];
        foreach (var part in (text ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var ends = part.Split('-', StringSplitOptions.TrimEntries);
            if (ends.Length > 2 || !TryCode(ends[0], out var from) || !TryCode(ends[^1], out var to) || from > to) return false;
            ranges.Add((from, to));
        }
        return ranges.Count > 0;
    }

    public static bool Matches(string text, int code) =>
        TryParse(text, out var ranges) && ranges.Any(r => code >= r.From && code <= r.To);

    private static bool TryCode(string s, out int code) =>
        int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out code) && code is >= 100 and <= 599;
}
