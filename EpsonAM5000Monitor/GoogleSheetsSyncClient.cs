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
        bool HasWebConfigPassword,
        bool? Online,
        string Status);

    public sealed record SyncResult(
        bool Success,
        string Message,
        int DailyRows,
        int MonthlyRows,
        int MonthTabs);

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
            printers = printers.Select(p => new { p.Name, p.Address, p.QueueMatch, p.HasWebConfigPassword, p.Online })
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    public static async Task<SyncResult> PushAsync(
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
                0, 0, 0);
        }

        if (string.IsNullOrWhiteSpace(secret))
        {
            return new SyncResult(false, AppText.Pick(
                "Լրացրեք Google Sheets Sync գաղտնաբառը (SYNC_SECRET)։",
                "Enter the Google Sheets sync secret (SYNC_SECRET)."),
                0, 0, 0);
        }

        var payload = new
        {
            secret = secret.Trim(),
            appVersion,
            today = DateTime.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            syncedAt = DateTime.UtcNow.ToString("O"),
            daily = daily.Select(r => new
            {
                date = r.Date,
                printer = r.Printer,
                user = r.User,
                printed = r.PrintedPages,
                scanned = r.ScannedPages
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
                hasWebConfigPassword = p.HasWebConfigPassword,
                online = p.Online,
                status = p.Status
            })
        };

        var json = JsonSerializer.Serialize(payload);
        using var handler = new HttpClientHandler { AllowAutoRedirect = true };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(45) };
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(webAppUrl.Trim(), content, cancellationToken);

        if (response.RequestMessage?.RequestUri is not { } finalUri
            || !string.Equals(finalUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !IsTrustedScriptHost(finalUri.Host))
        {
            return new SyncResult(false, AppText.Pick(
                "Google Sheets պատասխանը վստահելի HTTPS Google հասցեից չէր։",
                "Google Sheets response did not come from a trusted HTTPS Google endpoint."),
                0, 0, 0);
        }

        var responseText = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return new SyncResult(false, AppText.Pick(
                $"Google Sheets սխալ ({(int)response.StatusCode})։ Ստուգեք Web App deploy կարգավորումները։",
                $"Google Sheets error ({(int)response.StatusCode}). Check the Web App deployment settings."),
                0, 0, 0);
        }

        if (responseText.TrimStart().StartsWith("<", StringComparison.Ordinal))
        {
            return new SyncResult(false, AppText.Pick(
                "Apps Script-ը JSON-ի փոխարեն HTML վերադարձրեց։ Ստուգեք, որ Web App-ում ընտրված է «Who has access: Anyone»։",
                "Apps Script returned HTML instead of JSON. Confirm the Web App is deployed with 'Who has access: Anyone'."),
                0, 0, 0);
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
                0, 0, 0);
        }

        var dailyCount = root.TryGetProperty("dailyRows", out var dProp) ? dProp.GetInt32() : daily.Count;
        var monthlyCount = root.TryGetProperty("monthlyRows", out var mProp) ? mProp.GetInt32() : monthly.Count;
        var monthsCount = root.TryGetProperty("months", out var msProp) && msProp.ValueKind == JsonValueKind.Array
            ? msProp.GetArrayLength()
            : 0;

        return new SyncResult(true, AppText.Pick(
            $"Google Sheets-ը թարմացվեց՝ {dailyCount} օրական տող, {monthlyCount} ամսական տող, {monthsCount} ամսվա էջ։",
            $"Google Sheets updated: {dailyCount} daily rows, {monthlyCount} monthly rows, {monthsCount} month tabs."),
            dailyCount, monthlyCount, monthsCount);
    }

    private static bool IsTrustedScriptHost(string host) =>
        string.Equals(host, "script.google.com", StringComparison.OrdinalIgnoreCase)
        || string.Equals(host, "script.googleusercontent.com", StringComparison.OrdinalIgnoreCase);
}
