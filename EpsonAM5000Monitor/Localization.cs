namespace EpsonAM5000Monitor;

internal static class AppText
{
    public const string CanonicalUnknownUser = "Անհայտ";
    public const string CanonicalScanUser = "Սկան (օգտվողը Job History-ում նշված չէ)";

    private static volatile bool _isEnglish;

    public static bool IsEnglish => _isEnglish;

    public static void SetLanguage(string? language) =>
        _isEnglish = string.Equals(language?.Trim(), "English", StringComparison.OrdinalIgnoreCase);

    public static void SetLanguage(bool english) => _isEnglish = english;

    public static string Pick(string armenian, string english) => _isEnglish ? english : armenian;

    public static bool IsUnknownUser(string? user) =>
        string.Equals(user?.Trim(), CanonicalUnknownUser, StringComparison.OrdinalIgnoreCase)
        || string.Equals(user?.Trim(), "Unknown", StringComparison.OrdinalIgnoreCase);

    public static string DisplayUser(string user)
    {
        if (string.Equals(user, CanonicalUnknownUser, StringComparison.OrdinalIgnoreCase)
            || string.Equals(user, "Unknown", StringComparison.OrdinalIgnoreCase))
            return Pick(CanonicalUnknownUser, "Unknown");

        if (string.Equals(user, CanonicalScanUser, StringComparison.OrdinalIgnoreCase)
            || string.Equals(user, "Scan (user not listed in Job History)", StringComparison.OrdinalIgnoreCase))
            return Pick(CanonicalScanUser, "Scan (user not listed in Job History)");

        return user;
    }

    public static string DisplayActivity(string activity) => activity.Trim() switch
    {
        "Տպում" or "Print" => Pick("Տպում", "Print"),
        "Սկան" or "Scan" => Pick("Սկան", "Scan"),
        "Պատճենում" or "Copy" => Pick("Պատճենում", "Copy"),
        "Պահված փաստաթուղթ" or "Stored document" => Pick("Պահված փաստաթուղթ", "Stored document"),
        "Հաշվիչի տարբերություն" or "Counter difference" => Pick("Հաշվիչի տարբերություն", "Counter difference"),
        _ => activity
    };

    public static string MonthName(int month) => month switch
    {
        1 => Pick("Հունվար", "January"),
        2 => Pick("Փետրվար", "February"),
        3 => Pick("Մարտ", "March"),
        4 => Pick("Ապրիլ", "April"),
        5 => Pick("Մայիս", "May"),
        6 => Pick("Հունիս", "June"),
        7 => Pick("Հուլիս", "July"),
        8 => Pick("Օգոստոս", "August"),
        9 => Pick("Սեպտեմբեր", "September"),
        10 => Pick("Հոկտեմբեր", "October"),
        11 => Pick("Նոյեմբեր", "November"),
        12 => Pick("Դեկտեմբեր", "December"),
        _ => ""
    };

    public static string MonthlyTotals(int year, int month, int printed, int scanned) => _isEnglish
        ? $"{MonthName(month)} {year}  •  Printed: {printed:N0} pages  •  Scanned: {scanned:N0} pages  •  Total: {printed + scanned:N0} pages"
        : $"{MonthName(month)} {year}  •  Տպած՝ {printed:N0} էջ  •  Սկանավորված՝ {scanned:N0} էջ  •  Ընդամենը՝ {printed + scanned:N0} էջ";

    public static string DailyTotals(DateTime date, int printed, int scanned) => _isEnglish
        ? $"{date:dd.MM.yyyy}  •  Printed: {printed:N0} pages  •  Scanned: {scanned:N0} pages  •  Total: {printed + scanned:N0} pages"
        : $"{date:dd.MM.yyyy}  •  Տպած՝ {printed:N0} էջ  •  Սկանավորված՝ {scanned:N0} էջ  •  Ընդամենը՝ {printed + scanned:N0} էջ";

    public static string FormatStatusChecking() =>
        Pick("Ստուգում եմ տպիչների կապը…", "Checking printer connection…");

    public static string FormatStatusSummary(int successful, int total, DateTime checkedAt, IReadOnlyList<string> issues)
    {
        if (issues.Count == 0)
        {
            return _isEnglish
                ? $"Online printers: {successful}/{total}. Checked at {checkedAt:HH:mm:ss}. Report updates automatically."
                : $"Հասանելի տպիչներ՝ {successful}/{total}։ Ստուգվել է՝ {checkedAt:HH:mm:ss}։ Հաշվետվությունը թարմացվում է ավտոմատ։";
        }

        var joined = string.Join("; ", issues);
        return _isEnglish
            ? $"Online printers: {successful}/{total}. {joined}"
            : $"Հասանելի տպիչներ՝ {successful}/{total}։ {joined}";
    }
}
