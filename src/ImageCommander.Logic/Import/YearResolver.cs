using System.Globalization;
using System.Text.RegularExpressions;

namespace ImageCommander.Logic.Import;

/// <summary>Reads the date (and time, if present) from names like 20250312_143000.jpg,
/// IMG_20250312_..., IMG-20250312-WA0001.jpg, PXL_20250312..., Screenshot_2025-03-12-10-00-00.png.</summary>
public static partial class FileNameDate
{
    [GeneratedRegex(@"(?<!\d)(?<y>19\d\d|20\d\d)(?<s>[-_.]?)(?<m>0[1-9]|1[0-2])\k<s>(?<d>0[1-9]|[12]\d|3[01])(?:[-_ T]?(?<H>[01]\d|2[0-3])[-_.:]?(?<M>[0-5]\d)[-_.:]?(?<S>[0-5]\d))?")]
    private static partial Regex DateInName();

    public static bool TryParse(string fileName, out DateTime date, out bool hasTime, DateTime? now = null)
    {
        var today = now ?? DateTime.Now;
        date = default;
        hasTime = false;

        var m = DateInName().Match(Path.GetFileNameWithoutExtension(fileName));
        if (!m.Success) return false;

        int y = Int(m, "y"), mo = Int(m, "m"), d = Int(m, "d");
        if (!IsPlausibleYear(y, today) || d > DateTime.DaysInMonth(y, mo)) return false;

        hasTime = m.Groups["H"].Success;
        date = hasTime ? new DateTime(y, mo, d, Int(m, "H"), Int(m, "M"), Int(m, "S")) : new DateTime(y, mo, d);
        return true;
    }

    public static bool IsPlausibleYear(int year, DateTime today) => year >= 1990 && year <= today.Year + 1;

    private static int Int(Match m, string group) => int.Parse(m.Groups[group].Value, CultureInfo.InvariantCulture);
}

/// <summary>Decides which year folder a picture belongs in.</summary>
public static class YearResolver
{
    /// <summary>The date in the file name if it has one, else the date the phone reports for the file,
    /// else today.</summary>
    public static int Resolve(string fileName, DateTime? phoneDate, DateTime? now = null)
    {
        var today = now ?? DateTime.Now;
        if (FileNameDate.TryParse(fileName, out var date, out _, today))
            return date.Year;

        if (phoneDate is { } pd && FileNameDate.IsPlausibleYear(pd.Year, today))
            return pd.Year;

        return today.Year;
    }
}
