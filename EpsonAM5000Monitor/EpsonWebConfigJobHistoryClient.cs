using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace EpsonAM5000Monitor;

internal static class EpsonWebConfigJobHistoryClient
{
    public sealed record FetchResult(
        bool Success,
        string? CsvContent,
        string Message);

    public static async Task<FetchResult> FetchJobHistoryCsvAsync(
        string printerAddress,
        string username,
        string password,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(password))
        {
            return new FetchResult(false, null, AppText.Pick(
                "Տպիչի Web Config ադմինի գաղտնաբառը լրացված չէ։",
                "Printer Web Config administrator password is not configured."));
        }

        if (!Uri.TryCreate(printerAddress.TrimEnd('/') + "/", UriKind.Absolute, out var baseUri))
        {
            return new FetchResult(false, null, AppText.Pick(
                "Տպիչի հասցեն սխալ է։",
                "Invalid printer address."));
        }

        var cookies = new CookieContainer();
        using var handler = new HttpClientHandler
        {
            CookieContainer = cookies,
            UseCookies = true,
            AllowAutoRedirect = true,
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) EpsonAM5000Monitor");

        string? logoutUrl = null;
        try
        {
            var loginPageUrl = new Uri(baseUri, "/PRESENTATION/ADVANCED/PASSWORD/TOP");
            var loginHtml = await GetStringSafeAsync(http, loginPageUrl, cancellationToken);
            if (string.IsNullOrWhiteSpace(loginHtml))
            {
                return new FetchResult(false, null, AppText.Pick(
                    "Չհաջողվեց բացել տպիչի Web Config մուտքի էջը։",
                    "Failed to open printer Web Config login page."));
            }

            var formAction = ExtractFormAction(loginHtml) ?? "SET";
            var loginPostUrl = new Uri(loginPageUrl, formAction);
            var formFields = ExtractFormInputs(loginHtml);
            formFields["SEL_SESSIONTYPE"] = "ADMIN";
            formFields["INPUTT_USERNAME"] = username.Trim();
            formFields["INPUTT_PASSWORD"] = password;
            formFields["access"] = baseUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ? "http" : "https";
            if (!formFields.ContainsKey("INPUTT_ACCSESSMETHOD")) formFields["INPUTT_ACCSESSMETHOD"] = "0";
            if (!formFields.ContainsKey("INPUTT_DUMMY")) formFields["INPUTT_DUMMY"] = "";

            using var loginContent = new FormUrlEncodedContent(formFields);
            using var loginResp = await http.PostAsync(loginPostUrl, loginContent, cancellationToken);
            var loginRespHtml = await loginResp.Content.ReadAsStringAsync(cancellationToken);

            // Follow any meta/JS redirect if present on login response
            var postLoginRedirect = ExtractJsRedirect(loginRespHtml);
            if (!string.IsNullOrWhiteSpace(postLoginRedirect))
            {
                var redirectUri = new Uri(loginPostUrl, postLoginRedirect);
                if (!redirectUri.AbsolutePath.Contains("PASSWORD/TOP", StringComparison.OrdinalIgnoreCase))
                    await GetStringSafeAsync(http, redirectUri, cancellationToken);
            }

            var commonTopUrl = new Uri(baseUri, "/PRESENTATION/ADVANCED/COMMON/TOP");
            var commonHtml = await GetStringSafeAsync(http, commonTopUrl, cancellationToken) ?? "";
            logoutUrl = FindLinkByKeyword(commonHtml, commonTopUrl, "LOGOUT");

            var loginFailed =
                loginRespHtml.Contains("password is incorrect", StringComparison.OrdinalIgnoreCase)
                || loginRespHtml.Contains("failed", StringComparison.OrdinalIgnoreCase) && loginRespHtml.Contains("PASSWORD", StringComparison.OrdinalIgnoreCase)
                || loginRespHtml.Contains("another user is logged in", StringComparison.OrdinalIgnoreCase)
                || (loginRespHtml.Contains("INPUTT_PASSWORD", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(logoutUrl));

            if (loginFailed)
            {
                var busy = loginRespHtml.Contains("another user", StringComparison.OrdinalIgnoreCase)
                    || loginRespHtml.Contains("busy", StringComparison.OrdinalIgnoreCase);
                return new FetchResult(false, null, busy
                    ? AppText.Pick(
                        "Տպիչի Web Config-ում այլ ադմինիստրատոր է մուտք գործած։ Փորձեք քիչ անց։",
                        "Another administrator is currently logged into Web Config. Try again shortly.")
                    : AppText.Pick(
                        "Տպիչի Web Config մուտքանունը կամ գաղտնաբառը սխալ է։",
                        "Printer Web Config username or password is incorrect."));
            }

            // Collect candidate Job History pages (discovered from authenticated menu + standard Epson AM-C5000 paths)
            var jobPageCandidates = new List<Uri>();
            AddDiscoveredJobPages(commonHtml, commonTopUrl, jobPageCandidates);
            foreach (var fallback in new[]
            {
                "/PRESENTATION/ADVANCED/INFO_JOBLOG/TOP",
                "/PRESENTATION/ADVANCED/INFO_JOBHISTORY/TOP",
                "/PRESENTATION/ADVANCED/INFO_JOB/TOP",
                "/PRESENTATION/ADVANCED/INFO_JOBINFO/TOP",
                "/PRESENTATION/ADVANCED/DEVICE_JOBHISTORY/TOP"
            })
            {
                var uri = new Uri(baseUri, fallback);
                if (!jobPageCandidates.Any(u => u.AbsoluteUri.Equals(uri.AbsoluteUri, StringComparison.OrdinalIgnoreCase)))
                    jobPageCandidates.Add(uri);
            }

            foreach (var pageUri in jobPageCandidates)
            {
                var pageHtml = await GetStringSafeAsync(http, pageUri, cancellationToken);
                if (string.IsNullOrWhiteSpace(pageHtml)) continue;
                if (IsPasswordRedirect(pageHtml)) continue;

                // 1. Try downloading CSV directly using discovered forms, links, and SCRIPT.JS actions
                var csv = await TryDownloadCsvFromJobPageAsync(http, pageUri, pageHtml, cancellationToken);
                if (!string.IsNullOrWhiteSpace(csv))
                    return new FetchResult(true, csv, AppText.Pick("Job History-ն հաջողությամբ բեռնվեց Web Config-ից։", "Job History downloaded from Web Config."));

                // 2. Fallback: convert HTML Job History table directly into Epson CSV format
                var tableCsv = TryConvertHtmlJobTableToCsv(pageHtml);
                if (!string.IsNullOrWhiteSpace(tableCsv))
                    return new FetchResult(true, tableCsv, AppText.Pick("Job History աղյուսակը կարդացվեց Web Config-ից։", "Job History table parsed from Web Config."));
            }

            return new FetchResult(false, null, AppText.Pick(
                "Web Config մուտքը հաջողվեց, բայց Job History CSV բեռնման հղումը չգտնվեց։",
                "Web Config login succeeded, but the Job History CSV export endpoint was not found."));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new FetchResult(false, null, AppText.Pick(
                $"Web Config կապի սխալ՝ {ex.Message}",
                $"Web Config connection error: {ex.Message}"));
        }
        finally
        {
            await TryLogoutAsync(http, baseUri, logoutUrl);
        }
    }

    private static async Task<string?> TryDownloadCsvFromJobPageAsync(
        HttpClient http,
        Uri pageUri,
        string pageHtml,
        CancellationToken cancellationToken)
    {
        var candidates = new List<(Uri Url, bool UsePost, Dictionary<string, string> FormFields)>();
        var baseFields = ExtractFormInputs(pageHtml);

        // Parse <form action="..."> elements
        foreach (Match m in Regex.Matches(pageHtml, @"<form\b[^>]*action\s*=\s*['""]([^'""]+)['""][^>]*>(.*?)</form>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            var action = WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
            if (string.IsNullOrWhiteSpace(action)) continue;
            var formInputs = ExtractFormInputs(m.Groups[2].Value);
            if (Uri.TryCreate(pageUri, action, out var actionUri))
            {
                candidates.Add((actionUri, true, formInputs));
                candidates.Add((actionUri, false, formInputs));
            }
        }

        // Parse <a href="..."> elements mentioning csv/download/export/save/jobhistory
        foreach (Match m in Regex.Matches(pageHtml, @"<a\b[^>]*href\s*=\s*['""]([^'""]+)['""][^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            var href = WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
            var text = StripHtml(m.Groups[2].Value);
            if (href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) || href.StartsWith("#")) continue;
            if (href.Contains("csv", StringComparison.OrdinalIgnoreCase)
                || href.Contains("download", StringComparison.OrdinalIgnoreCase)
                || href.Contains("export", StringComparison.OrdinalIgnoreCase)
                || href.Contains("save", StringComparison.OrdinalIgnoreCase)
                || text.Contains("csv", StringComparison.OrdinalIgnoreCase)
                || text.Contains("export", StringComparison.OrdinalIgnoreCase)
                || text.Contains("download", StringComparison.OrdinalIgnoreCase))
            {
                if (Uri.TryCreate(pageUri, href, out var linkUri))
                    candidates.Add((linkUri, false, baseFields));
            }
        }

        // Inspect referenced SCRIPT.JS for download/export/csv endpoints
        foreach (Match m in Regex.Matches(pageHtml, @"<script\b[^>]*src\s*=\s*['""]([^'""]+)['""]", RegexOptions.IgnoreCase))
        {
            var src = WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
            if (!Uri.TryCreate(pageUri, src, out var scriptUri)) continue;
            var js = await GetStringSafeAsync(http, scriptUri, cancellationToken);
            if (string.IsNullOrWhiteSpace(js)) continue;
            foreach (Match sm in Regex.Matches(js, @"['""]([^'""\s]{2,120}(?:CSV|DOWNLOAD|EXPORT|SAVE|JOBHISTORY|JOBLOG)[^'""\s]{0,60})['""]", RegexOptions.IgnoreCase))
            {
                var rel = sm.Groups[1].Value.Trim();
                if (Uri.TryCreate(pageUri, rel, out var jsUri))
                {
                    candidates.Add((jsUri, false, baseFields));
                    candidates.Add((jsUri, true, baseFields));
                }
            }
        }

        // Standard Epson CSV download relative paths under the same Job History folder
        foreach (var rel in new[] { "CSV", "DOWNLOAD", "EXPORT", "SAVE", "GET", "DOWNLOAD_CSV", "EXPORT_CSV", "SET" })
        {
            if (Uri.TryCreate(pageUri, rel, out var stdUri))
            {
                candidates.Add((stdUri, false, baseFields));
                candidates.Add((stdUri, true, baseFields));
            }
        }

        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (url, usePost, fields) in candidates)
        {
            var sig = $"{(usePost ? "POST" : "GET")}|{url.AbsoluteUri}";
            if (!tried.Add(sig)) continue;
            try
            {
                using var req = new HttpRequestMessage(usePost ? HttpMethod.Post : HttpMethod.Get, url);
                req.Headers.Referrer = pageUri;
                if (usePost)
                    req.Content = new FormUrlEncodedContent(fields);

                using var resp = await http.SendAsync(req, cancellationToken);
                if (!resp.IsSuccessStatusCode) continue;
                var bytes = await resp.Content.ReadAsByteArrayAsync(cancellationToken);
                if (bytes.Length < 40) continue;
                var text = DecodeText(bytes);
                if (LooksLikeJobHistoryCsv(text))
                    return text;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch { }
        }

        return null;
    }

    internal static bool LooksLikeJobHistoryCsv(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (text.TrimStart().StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase)
            || text.TrimStart().StartsWith("<html", StringComparison.OrdinalIgnoreCase))
            return false;
        return text.Contains("Receipt No.", StringComparison.OrdinalIgnoreCase)
            && text.Contains("Date/Time", StringComparison.OrdinalIgnoreCase)
            && text.Contains("Pages", StringComparison.OrdinalIgnoreCase);
    }

    internal static string? TryConvertHtmlJobTableToCsv(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var tableMatches = Regex.Matches(html, @"<table\b[^>]*>(.*?)</table>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        foreach (Match tm in tableMatches)
        {
            var rows = Regex.Matches(tm.Groups[1].Value, @"<tr\b[^>]*>(.*?)</tr>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (rows.Count < 2) continue;

            var parsedRows = new List<List<string>>();
            foreach (Match rm in rows)
            {
                var cells = Regex.Matches(rm.Groups[1].Value, @"<t[hd]\b[^>]*>(.*?)</t[hd]>", RegexOptions.IgnoreCase | RegexOptions.Singleline)
                    .Select(c => StripHtml(c.Groups[1].Value))
                    .ToList();
                if (cells.Count >= 4) parsedRows.Add(cells);
            }

            var headerIndex = parsedRows.FindIndex(r =>
                r.Any(c => c.Contains("Receipt", StringComparison.OrdinalIgnoreCase))
                && r.Any(c => c.Contains("Date", StringComparison.OrdinalIgnoreCase))
                && r.Any(c => c.Contains("Page", StringComparison.OrdinalIgnoreCase)));
            if (headerIndex < 0 || headerIndex + 1 >= parsedRows.Count) continue;

            var sb = new StringBuilder();
            sb.AppendLine("\"Device Name\",\"WebConfig\"");
            for (var i = headerIndex; i < parsedRows.Count; i++)
            {
                sb.AppendLine(string.Join(",", parsedRows[i].Select(v => $"\"{v.Replace("\"", "\"\"")}\"")));
            }
            var csv = sb.ToString();
            if (LooksLikeJobHistoryCsv(csv)) return csv;
        }
        return null;
    }

    private static void AddDiscoveredJobPages(string html, Uri pageUri, List<Uri> targets)
    {
        foreach (Match m in Regex.Matches(html, @"<a\b[^>]*href\s*=\s*['""]([^'""]+)['""][^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            var href = WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
            var text = StripHtml(m.Groups[2].Value);
            if (href.Contains("JOBLOG", StringComparison.OrdinalIgnoreCase)
                || href.Contains("JOBHISTORY", StringComparison.OrdinalIgnoreCase)
                || href.Contains("JOB_HISTORY", StringComparison.OrdinalIgnoreCase)
                || href.Contains("INFO_JOB", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Job History", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Job Log", StringComparison.OrdinalIgnoreCase))
            {
                if (Uri.TryCreate(pageUri, href, out var uri)
                    && !targets.Any(u => u.AbsoluteUri.Equals(uri.AbsoluteUri, StringComparison.OrdinalIgnoreCase)))
                {
                    targets.Add(uri);
                }
            }
        }
    }

    private static async Task TryLogoutAsync(HttpClient http, Uri baseUri, string? logoutUrl)
    {
        var targets = new List<string>();
        if (!string.IsNullOrWhiteSpace(logoutUrl)) targets.Add(logoutUrl);
        targets.Add(new Uri(baseUri, "/PRESENTATION/ADVANCED/PASSWORD/LOGOUT").AbsoluteUri);
        foreach (var target in targets.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                using var _ = await http.GetAsync(target, cts.Token);
                return;
            }
            catch { }
        }
    }

    private static async Task<string?> GetStringSafeAsync(HttpClient http, Uri url, CancellationToken cancellationToken)
    {
        try
        {
            using var resp = await http.GetAsync(url, cancellationToken);
            if (!resp.IsSuccessStatusCode) return null;
            var bytes = await resp.Content.ReadAsByteArrayAsync(cancellationToken);
            return DecodeText(bytes);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static string DecodeText(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        return Encoding.UTF8.GetString(bytes);
    }

    private static bool IsPasswordRedirect(string html) =>
        html.Contains("/PASSWORD/TOP", StringComparison.OrdinalIgnoreCase)
        || html.Contains("INPUTT_PASSWORD", StringComparison.OrdinalIgnoreCase);

    private static string? ExtractFormAction(string html)
    {
        var m = Regex.Match(html, @"<form\b[^>]*action\s*=\s*['""]([^'""]+)['""]", RegexOptions.IgnoreCase);
        return m.Success ? WebUtility.HtmlDecode(m.Groups[1].Value).Trim() : null;
    }

    private static string? ExtractJsRedirect(string html)
    {
        var m = Regex.Match(html, @"location\.href\s*=\s*['""]([^'""]+)['""]", RegexOptions.IgnoreCase);
        return m.Success ? WebUtility.HtmlDecode(m.Groups[1].Value).Trim() : null;
    }

    private static string? FindLinkByKeyword(string html, Uri baseUri, string keyword)
    {
        foreach (Match m in Regex.Matches(html, @"href\s*=\s*['""]([^'""]+)['""]", RegexOptions.IgnoreCase))
        {
            var href = WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
            if (href.Contains(keyword, StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(baseUri, href, out var uri))
                return uri.AbsoluteUri;
        }
        return null;
    }

    private static Dictionary<string, string> ExtractFormInputs(string html)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Regex.Matches(html, @"<input\b([^>]+)>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            var attrs = m.Groups[1].Value;
            var nameMatch = Regex.Match(attrs, @"\bname\s*=\s*['""]([^'""]+)['""]", RegexOptions.IgnoreCase);
            if (!nameMatch.Success) continue;
            var typeMatch = Regex.Match(attrs, @"\btype\s*=\s*['""]([^'""]+)['""]", RegexOptions.IgnoreCase);
            var type = typeMatch.Success ? typeMatch.Groups[1].Value : "text";
            if (type.Equals("button", StringComparison.OrdinalIgnoreCase) || type.Equals("reset", StringComparison.OrdinalIgnoreCase))
                continue;
            var valueMatch = Regex.Match(attrs, @"\bvalue\s*=\s*['""]([^'""]*)['""]", RegexOptions.IgnoreCase);
            var name = WebUtility.HtmlDecode(nameMatch.Groups[1].Value);
            var value = valueMatch.Success ? WebUtility.HtmlDecode(valueMatch.Groups[1].Value) : "";
            values[name] = value;
        }
        return values;
    }

    private static string StripHtml(string html) =>
        WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", " "))
            .Replace('\u00a0', ' ')
            .Trim();
}
