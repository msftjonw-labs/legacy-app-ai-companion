using System.Globalization;
using System.Text.RegularExpressions;
using LegacyAI.BusinessRules;

namespace LegacyAI.Service;

public sealed record QueryScope(DateOnly Start, DateOnly End, string Resolution)
{
    public static DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTimeOffset.UtcNow, "Pacific Standard Time").DateTime);
    public static QueryScope Resolve(string date, string? through, string? query, DateOnly? reference = null)
    {
        var today = reference ?? Today;
        var first = RestaurantRules.WeekOf(today);
        var last = first.AddDays(26 * 7 + 6);
        var start = DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var end = through is null ? start.AddDays(6) : DateOnly.ParseExact(through, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var text = query?.Trim() ?? "";
        if (text.Length > 1000) throw new ArgumentException("Questions are limited to one thousand characters.");
        var resolution = "Calendar dates selected explicitly.";
        var dates = Regex.Matches(text, @"\b\d{4}-\d{2}-\d{2}\b").Select(m => DateOnly.ParseExact(m.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture)).ToArray();
        if (dates.Length > 2) throw new ArgumentException("Use one date or two range dates in the question.");
        if (dates.Length > 0) { start = dates[0]; end = dates.Length == 2 ? dates[1] : start; resolution = "ISO dates in the question override the calendar selection."; }
        else if (Regex.IsMatch(text, @"\bnext (four|4) weeks\b", RegexOptions.IgnoreCase))
        { start = today; end = today.AddDays(27); resolution = "Next four weeks: today through the following twenty-seven days."; }
        else if (Regex.IsMatch(text, @"\bnext week\b", RegexOptions.IgnoreCase))
        { start = first.AddDays(7); end = start.AddDays(6); resolution = "Next Monday through Sunday."; }
        else if (Regex.IsMatch(text, @"\b(this|current) week\b", RegexOptions.IgnoreCase))
        { start = first; end = first.AddDays(6); resolution = "Current Monday through Sunday."; }
        else if (Regex.IsMatch(text, @"\bnext month\b", RegexOptions.IgnoreCase))
        { start = new DateOnly(today.Year, today.Month, 1).AddMonths(1); end = start.AddMonths(1).AddDays(-1); resolution = "Next calendar month."; }
        else if (Regex.IsMatch(text, @"\b(tomorrow|today)\b", RegexOptions.IgnoreCase))
        {
            if (Regex.IsMatch(text, @"\btoday\b", RegexOptions.IgnoreCase) && Regex.IsMatch(text, @"\btomorrow\b", RegexOptions.IgnoreCase))
                throw new ArgumentException("Choose one day or specify an explicit date range.");
            start = Regex.IsMatch(text, @"\btomorrow\b", RegexOptions.IgnoreCase) ? today.AddDays(1) : today;
            end = start; resolution = "Relative day resolved in Pacific local time.";
        }
        if (start < first || end > last || end < start) throw new ArgumentException("Choose dates within the current week and next twenty-six weeks.");
        return new(start, end, resolution);
    }
    public static bool IncludesTopic(string code, string? question)
    {
        var text = question ?? "";
        var staffing = Regex.IsMatch(text, @"staff|server|employee|shift|leave|approval", RegexOptions.IgnoreCase);
        var capacity = Regex.IsMatch(text, @"reservation|booking|capacity|table|seat", RegexOptions.IgnoreCase);
        var inventory = Regex.IsMatch(text, @"inventory|stock|ingredient|steak|vegetable|seafood|rice|dairy", RegexOptions.IgnoreCase);
        return !staffing && !capacity && !inventory || staffing && code.StartsWith("staffing", StringComparison.Ordinal) ||
            capacity && code.StartsWith("capacity", StringComparison.Ordinal) || inventory && code.StartsWith("inventory", StringComparison.Ordinal);
    }
}
