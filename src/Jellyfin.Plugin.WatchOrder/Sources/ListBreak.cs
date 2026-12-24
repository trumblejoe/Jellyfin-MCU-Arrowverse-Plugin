using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.WatchOrder.Sources;

public enum BreakUnit
{
    Day,
    Week,
    Month
}

/// <summary>
/// A recommended break after an entry of a watch order: "break: 3 days", "break: 1 week",
/// "break: 3 months", or "break:" alone for a good place to stop, with nothing to wait for.
/// Jellyfin's playlists can't hold one, so apps that show breaks (Nitrate) ask for them:
/// see <c>GuidesController</c>.
/// </summary>
/// <param name="Amount">How many <paramref name="Unit"/>s; 0 = no countdown.</param>
public sealed partial record ListBreak(int Amount, BreakUnit Unit)
{
    public const int MaxAmount = 365;

    /// <summary>A month counts as 30 days, as in the apps.</summary>
    public int Days => Amount * (Unit switch { BreakUnit.Day => 1, BreakUnit.Week => 7, _ => 30 });

    [GeneratedRegex(@"^(\d{1,3})\s*(day|week|month)s?$", RegexOptions.IgnoreCase)]
    private static partial Regex LengthRegex();

    /// <summary>The break "1 week" or "3 days" (blank: no countdown), or null if it isn't one.</summary>
    public static ListBreak? Parse(string text)
    {
        text = text.Trim();
        if (text.Length == 0)
        {
            return new ListBreak(0, BreakUnit.Day);
        }

        return LengthRegex().Match(text) is { Success: true } m
            && int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) is >= 1 and <= MaxAmount and var amount
            ? new ListBreak(amount, Enum.Parse<BreakUnit>(m.Groups[2].Value, ignoreCase: true))
            : null;
    }

    /// <summary>Of two breaks that fall in the same place, the longer.</summary>
    public static ListBreak? Longer(ListBreak? a, ListBreak? b) => a is null ? b : b is null || a.Days >= b.Days ? a : b;
}
