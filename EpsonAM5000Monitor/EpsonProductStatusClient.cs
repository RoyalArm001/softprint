using System.Net;
using System.Text.RegularExpressions;

namespace EpsonAM5000Monitor;

internal static class EpsonProductStatusClient
{
    public sealed record TankItem(
        string Code,
        string Label,
        string Type,
        string ColorHex,
        int Percent,
        string PartCode);

    public sealed record PaperTrayInfo(
        string Name,
        string PaperSize,
        string PaperType,
        string Level);

    public sealed record ProductStatusResult(
        string Model,
        string PrinterStatus,
        string ScannerStatus,
        string OtherStatus,
        IReadOnlyList<TankItem> Tanks,
        IReadOnlyList<PaperTrayInfo> PaperTrays);

    public static async Task<ProductStatusResult?> FetchAsync(
        HttpClient http,
        string printerAddress,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(printerAddress, UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
            return null;

        var schemes = new List<string> { baseUri.Scheme };
        var altScheme = baseUri.Scheme == Uri.UriSchemeHttps ? Uri.UriSchemeHttp : Uri.UriSchemeHttps;
        schemes.Add(altScheme);

        var candidates = new[]
        {
            "/PRESENTATION/ADVANCED/INFO_PRTINFO/TOP",
            "/PRESENTATION/HTML/TOP/PRTINFO.HTML"
        };

        foreach (var scheme in schemes)
        {
            var hostBase = new UriBuilder(baseUri) { Scheme = scheme, Port = scheme == baseUri.Scheme ? baseUri.Port : -1 }.Uri;
            foreach (var path in candidates)
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(7));
                    var url = new Uri(hostBase, path);
                    using var resp = await http.GetAsync(url, timeout.Token);
                    if (!resp.IsSuccessStatusCode) continue;
                    var html = await resp.Content.ReadAsStringAsync(timeout.Token);
                    var parsed = ParseHtml(html);
                    if (parsed is not null) return parsed;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // Try fallback endpoint/scheme.
                }
            }
        }

        return null;
    }

    internal static ProductStatusResult? ParseHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        if (!html.Contains("Printer Status", StringComparison.OrdinalIgnoreCase)
            && !html.Contains("inksection", StringComparison.OrdinalIgnoreCase))
            return null;

        var modelMatch = Regex.Match(html, @"<title\b[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        var model = modelMatch.Success ? CleanText(modelMatch.Groups[1].Value) : "";

        var printerStatus = ExtractLegendSectionText(html, "Printer Status");
        var scannerStatus = ExtractLegendSectionText(html, "Scanner Status");
        var otherStatus = ExtractOtherStatus(html);

        var partCodes = ExtractPartCodes(html);
        var tanks = ExtractTanks(html, partCodes);
        var paperTrays = ExtractPaperTrays(html);

        if (string.IsNullOrWhiteSpace(printerStatus) && string.IsNullOrWhiteSpace(scannerStatus) && tanks.Count == 0)
            return null;

        // Provide known Epson EcoTank L6580/ET-5880 supply codes when firmware omits part codes in HTML.
        if (model.Contains("L6580", StringComparison.OrdinalIgnoreCase)
            || model.Contains("ET-5880", StringComparison.OrdinalIgnoreCase)
            || model.Contains("L6570", StringComparison.OrdinalIgnoreCase)
            || model.Contains("L6550", StringComparison.OrdinalIgnoreCase))
        {
            tanks = tanks.Select(t => string.IsNullOrWhiteSpace(t.PartCode)
                ? t with
                {
                    PartCode = t.Code switch
                    {
                        "BK" => "112 BK",
                        "C" => "112 C",
                        "M" => "112 M",
                        "Y" => "112 Y",
                        "MB" => "C9345",
                        _ => t.PartCode
                    }
                }
                : t).ToList();
        }

        return new ProductStatusResult(model, printerStatus, scannerStatus, otherStatus, tanks, paperTrays);
    }

    private static string ExtractLegendSectionText(string html, string legendTitle)
    {
        var escaped = Regex.Escape(legendTitle);
        var match = Regex.Match(
            html,
            $@"<fieldset\b[^>]*>\s*<legend\b[^>]*>\s*{escaped}\s*</legend>(.*?)</fieldset>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (!match.Success) return "";
        var text = Regex.Replace(match.Groups[1].Value, @"<noscript\b[^>]*>.*?</noscript>", " ", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        return CleanText(text);
    }

    private static string ExtractOtherStatus(string html)
        => ExtractLegendSectionText(html, "Other Status");

    private static Dictionary<string, string> ExtractPartCodes(string html)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Regex.Matches(
            html,
            @"<dt\b[^>]*>(.*?)</dt>\s*<dd\b[^>]*>(.*?)</dd>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            var key = CleanText(m.Groups[1].Value).TrimEnd(':').Trim();
            var value = CleanText(m.Groups[2].Value);
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value)) continue;
            if (key.Contains("(BK)", StringComparison.OrdinalIgnoreCase)) map["BK"] = value;
            else if (key.Contains("(Y)", StringComparison.OrdinalIgnoreCase)) map["Y"] = value;
            else if (key.Contains("(M)", StringComparison.OrdinalIgnoreCase)) map["M"] = value;
            else if (key.Contains("(C)", StringComparison.OrdinalIgnoreCase)) map["C"] = value;
            else if (key.Contains("Maintenance Box", StringComparison.OrdinalIgnoreCase)) map["MB"] = value;
        }
        return map;
    }

    private static List<TankItem> ExtractTanks(string html, Dictionary<string, string> partCodes)
    {
        var list = new List<TankItem>();
        var ulMatch = Regex.Match(html, @"<ul\b[^>]*class\s*=\s*['""][^'""]*inksection[^'""]*['""][^>]*>(.*?)</ul>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (!ulMatch.Success) return list;

        foreach (Match li in Regex.Matches(ulMatch.Groups[1].Value, @"<li\b[^>]*class\s*=\s*['""][^'""]*tank[^'""]*['""][^>]*>(.*?)</li>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            var body = li.Groups[1].Value;
            var gradMatch = Regex.Match(
                body,
                @"linear-gradient\s*\(\s*to\s+top\s*,\s*(#[0-9A-Fa-f]{6})\s+\d+%\s*,\s*#[0-9A-Fa-f]{6}\s+(\d+(?:\.\d+)?)%",
                RegexOptions.IgnoreCase);
            if (!gradMatch.Success) continue;

            var colorHex = gradMatch.Groups[1].Value.ToUpperInvariant();
            var pctRaw = double.Parse(gradMatch.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            var percent = Math.Clamp((int)Math.Round(pctRaw), 0, 100);

            var nameMatch = Regex.Match(body, @"<div\b[^>]*class\s*=\s*['""]clrname['""][^>]*>(.*?)</div>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            var isMaintBox = body.Contains("mbicn", StringComparison.OrdinalIgnoreCase)
                             || body.Contains("Icn_Mb", StringComparison.OrdinalIgnoreCase);

            string code;
            string label;
            string type;
            if (isMaintBox)
            {
                code = "MB";
                label = "Maintenance Box";
                type = "waste-ink";
            }
            else
            {
                code = nameMatch.Success ? CleanText(nameMatch.Groups[1].Value).ToUpperInvariant() : "";
                label = code switch
                {
                    "BK" => "Black (BK)",
                    "Y" => "Yellow (Y)",
                    "M" => "Magenta (M)",
                    "C" => "Cyan (C)",
                    _ => string.IsNullOrWhiteSpace(code) ? "Ink" : code
                };
                type = "ink";
            }

            partCodes.TryGetValue(code, out var partCode);
            list.Add(new TankItem(code, label, type, colorHex, percent, partCode ?? ""));
        }

        return list;
    }

    private static List<PaperTrayInfo> ExtractPaperTrays(string html)
    {
        var trays = new List<PaperTrayInfo>();
        foreach (Match m in Regex.Matches(
            html,
            @"<fieldset\b[^>]*>\s*<legend\b[^>]*>\s*((?:Cassette\s*\d+|Paper\s*Tray))\s*</legend>(.*?)</fieldset>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            var trayName = CleanText(m.Groups[1].Value);
            var size = "";
            var type = "";
            var level = "";
            foreach (Match kv in Regex.Matches(m.Groups[2].Value, @"<dt\b[^>]*>(.*?)</dt>\s*<dd\b[^>]*>(.*?)</dd>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
            {
                var k = CleanText(kv.Groups[1].Value).TrimEnd(':').Trim();
                var v = CleanText(kv.Groups[2].Value);
                if (k.Contains("Paper Size", StringComparison.OrdinalIgnoreCase)) size = v;
                else if (k.Contains("Paper Type", StringComparison.OrdinalIgnoreCase)) type = v;
                else if (k.Contains("Remaining Level", StringComparison.OrdinalIgnoreCase)) level = v;
            }
            trays.Add(new PaperTrayInfo(trayName, size, type, level));
        }
        return trays;
    }

    private static string CleanText(string raw)
    {
        var noTags = Regex.Replace(raw, "<[^>]+>", " ");
        var decoded = WebUtility.HtmlDecode(noTags).Replace('\u00a0', ' ');
        return Regex.Replace(decoded, @"\s+", " ").Trim();
    }
}
