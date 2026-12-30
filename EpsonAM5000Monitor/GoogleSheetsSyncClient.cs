using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace EpsonAM5000Monitor;

internal static class GoogleSheetsSyncClient
{
    public sealed record PrinterPayload(
        string Name,
        string Address,
        string QueueMatch,
        string PrinterType,
        string SourceHost,
        bool HasWebConfigPassword,
        bool? Online,
        string Status);

    public sealed record SyncResult(
        bool Success,
        string Message,
        int DailyRows,
        int MonthlyRows,
        int MonthTabs,
        int ProtocolVersion,
        IReadOnlyList<MonitorService.DailyReportEntry> MergedDaily);

    public static string LoadEmbeddedScript()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("GoogleSheetsSync.gs", StringComparison.OrdinalIgnoreCase))
            ?? throw new FileNotFoundException("Embedded GoogleSheetsSync.gs script was not found.");
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new FileNotFoundException("Could not read embedded GoogleSheetsSync.gs script.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    public static bool IsValidWebAppUrl(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        return string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
               && IsTrustedScriptHost(uri.Host);
    }

    public static string ComputeFingerprint(
        IReadOnlyList<MonitorService.DailyReportEntry> daily,
        IReadOnlyList<MonitorService.MonthlyReportItem> monthly,
        IReadOnlyList<PrinterPayload> printers)
    {
        var data = new
        {
            daily = daily.Select(r => new { r.Date, r.Printer, r.User, r.PrintedPages, r.ScannedPages }),
            monthly = monthly.Select(r => new { r.Month, r.Printer, r.User, r.Activity, r.Jobs, r.Successful, r.Canceled, r.PrintedPages, r.ScannedPages }),
            printers = printers.Select(p => new { p.Name, p.Address, p.QueueMatch, p.PrinterType, p.HasWebConfigPassword, p.Online })
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    public static async Task<SyncResult> SyncTwoWayAsync(
        string webAppUrl,
        string secret,
        string appVersion,
        IReadOnlyList<MonitorService.DailyReportEntry> daily,
        IReadOnlyList<MonitorService.MonthlyReportItem> monthly,
        IReadOnlyList<PrinterPayload> printers,
        CancellationToken cancellationToken)
    {
        if (!IsValidWebAppUrl(webAppUrl))
        {
            return new SyncResult(false, AppText.Pick(
                "Մուտքագրեք վավեր HTTPS Google Apps Script Web App հղում (https://script.google.com/...)։",
                "Enter a valid HTTPS Google Apps Script Web App URL (https://script.google.com/...)."),
                0, 0, 0, 0, []);
        }

        if (string.IsNullOrWhiteSpace(secret))
        {
            return new SyncResult(false, AppText.Pick(
                "Լրացրեք Google Sheets Sync գաղտնաբառը (SYNC_SECRET)։",
                "Enter the Google Sheets sync secret (SYNC_SECRET)."),
                0, 0, 0, 0, []);
        }

        var sourceHost = Environment.MachineName;
        var syncedAt = DateTime.UtcNow.ToString("O");

        var payload = new
        {
            action = "sync",
            secret = secret.Trim(),
            appVersion,
            sourceHost,
            today = DateTime.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            syncedAt,
            daily = daily.Select(r => new
            {
                date = r.Date,
                printer = r.Printer,
                user = r.User,
                printed = r.PrintedPages,
                scanned = r.ScannedPages,
                sourceHost,
                updatedAt = syncedAt
            }),
            monthly = monthly.Select(r => new
            {
                month = r.Month,
                printer = r.Printer,
                user = r.User,
                activity = r.Activity,
                jobs = r.Jobs,
                successful = r.Successful,
                canceled = r.Canceled,
                printed = r.PrintedPages,
                scanned = r.ScannedPages
            }),
            printers = printers.Select(p => new
            {
                name = p.Name,
                address = p.Address,
                queueMatch = p.QueueMatch,
                printerType = p.PrinterType,
                sourceHost = p.SourceHost,
                hasWebConfigPassword = p.HasWebConfigPassword,
                online = p.Online,
                status = p.Status
            })
        };

        return await SendRequestAsync(webAppUrl.Trim(), payload, daily.Count, monthly.Count, cancellationToken);
    }

    public static async Task<SyncResult> PullOnlyAsync(
        string webAppUrl,
        string secret,
        CancellationToken cancellationToken)
    {
        if (!IsValidWebAppUrl(webAppUrl) || string.IsNullOrWhiteSpace(secret))
            return new SyncResult(false, "", 0, 0, 0, 0, []);

        var payload = new
        {
            action = "pull",
            secret = secret.Trim()
        };
        return await SendRequestAsync(webAppUrl.Trim(), payload, 0, 0, cancellationToken);
    }

    private static async Task<SyncResult> SendRequestAsync(
        string webAppUrl,
        object payload,
        int fallbackDailyCount,
        int fallbackMonthlyCount,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(payload);
        using var handler = new HttpClientHandler { AllowAutoRedirect = true };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(50) };
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(webAppUrl, content, cancellationToken);

        if (response.RequestMessage?.RequestUri is not { } finalUri
            || !string.Equals(finalUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !IsTrustedScriptHost(finalUri.Host))
        {
            return new SyncResult(false, AppText.Pick(
                "Google Sheets պատասխանը վստահելի HTTPS Google հասցեից չէր։",
                "Google Sheets response did not come from a trusted HTTPS Google endpoint."),
                0, 0, 0, 0, []);
        }

        var responseText = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return new SyncResult(false, AppText.Pick(
                $"Google Sheets սխալ ({(int)response.StatusCode})։ Ստուգեք Web App deploy կարգավորումները։",
                $"Google Sheets error ({(int)response.StatusCode}). Check the Web App deployment settings."),
                0, 0, 0, 0, []);
        }

        if (responseText.TrimStart().StartsWith("<", StringComparison.Ordinal))
        {
            return new SyncResult(false, AppText.Pick(
                "Apps Script-ը JSON-ի փոխարեն HTML վերադարձրեց։ Ստուգեք, որ Web App-ում ընտրված է «Who has access: Anyone»։",
                "Apps Script returned HTML instead of JSON. Confirm the Web App is deployed with 'Who has access: Anyone'."),
                0, 0, 0, 0, []);
        }

        using var doc = JsonDocument.Parse(responseText);
        var root = doc.RootElement;
        var ok = root.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.True;
        if (!ok)
        {
            var err = root.TryGetProperty("error", out var errProp) ? errProp.GetString() ?? "Unknown error" : "Unknown error";
            return new SyncResult(false, AppText.Pick(
                $"Google Sheets սինխրոնացումը մերժվեց․ {err}",
                $"Google Sheets sync rejected: {err}"),
                0, 0, 0, 0, []);
        }

        var protocolVersion = root.TryGetProperty("protocolVersion", out var pv) && pv.TryGetInt32(out var pvInt) ? pvInt : 1;
        var dailyCount = root.TryGetProperty("dailyRows", out var dProp) && dProp.TryGetInt32(out var dc) ? dc : fallbackDailyCount;
        var monthlyCount = root.TryGetProperty("monthlyRows", out var mProp) && mProp.TryGetInt32(out var mc) ? mc : fallbackMonthlyCount;
        var monthsCount = root.TryGetProperty("months", out var msProp) && msProp.ValueKind == JsonValueKind.Array
            ? msProp.GetArrayLength()
            : 0;

        var mergedDaily = new List<MonitorService.DailyReportEntry>();
        if (root.TryGetProperty("daily", out var dailyArr) && dailyArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in dailyArr.EnumerateArray())
            {
                var date = item.TryGetProperty("date", out var dt) ? dt.GetString()?.Trim() ?? "" : "";
                var printer = item.TryGetProperty("printer", out var pr) ? pr.GetString()?.Trim() ?? "" : "";
                var user = item.TryGetProperty("user", out var u) ? u.GetString()?.Trim() ?? "" : "";
                var printed = item.TryGetProperty("printed", out var pp) && pp.TryGetInt32(out var pi) ? Math.Max(0, pi) : 0;
                var scanned = item.TryGetProperty("scanned", out var sp) && sp.TryGetInt32(out var si) ? Math.Max(0, si) : 0;
                if (date.Length == 10 && printer.Length > 0 && user.Length > 0)
                    mergedDaily.Add(new MonitorService.DailyReportEntry(date, printer, user, printed, scanned, printed + scanned));
            }
        }

        var msg = protocolVersion >= 2
            ? AppText.Pick(
                $"Երկկողմանի սինխրոնացումն ավարտվեց՝ {dailyCount} օրական տող, {monthlyCount} ամսական տող, {monthsCount} ամիս։",
                $"Two-way sync complete: {dailyCount} daily rows, {monthlyCount} monthly rows, {monthsCount} month tabs.")
            : AppText.Pick(
                $"Google Sheets-ը թարմացվեց ({dailyCount} տող)։ Հետստանալու (pull) համար պատճենեք և deploy արեք թարմացված Apps Script-ը (v2)։",
                $"Google Sheets updated ({dailyCount} rows). Paste & re-deploy the updated Apps Script (v2) to enable two-way pull.");

        return new SyncResult(true, msg, dailyCount, monthlyCount, monthsCount, protocolVersion, mergedDaily);
    }

    private static bool IsTrustedScriptHost(string host) =>
        string.Equals(host, "script.google.com", StringComparison.OrdinalIgnoreCase)
        || string.Equals(host, "script.googleusercontent.com", StringComparison.OrdinalIgnoreCase);
}
