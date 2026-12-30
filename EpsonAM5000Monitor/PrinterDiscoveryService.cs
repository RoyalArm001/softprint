using System.Drawing.Printing;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace EpsonAM5000Monitor;

internal static class PrinterDiscoveryService
{
    public sealed record DiscoveredPrinter(
        string Name,
        string Address,
        string QueueMatch,
        string PrinterType,
        string SnmpCommunity,
        string Source,
        string Details,
        bool AlreadyAdded);

    public static List<string> GetLocalSubnets()
    {
        var subnets = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                foreach (var uni in ni.GetIPProperties().UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var bytes = uni.Address.GetAddressBytes();
                    if (bytes[0] == 127 || (bytes[0] == 169 && bytes[1] == 254)) continue;
                    var prefix = $"{bytes[0]}.{bytes[1]}.{bytes[2]}";
                    if (!subnets.Contains(prefix, StringComparer.OrdinalIgnoreCase))
                        subnets.Add(prefix);
                }
            }
        }
        catch { }
        return subnets;
    }

    public static async Task<List<DiscoveredPrinter>> DiscoverAllAsync(
        IEnumerable<string> subnetPrefixes,
        string snmpCommunity,
        IReadOnlyList<MonitorService.PrinterConfig> existingPrinters,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var results = new List<DiscoveredPrinter>();
        var community = string.IsNullOrWhiteSpace(snmpCommunity) ? "public" : snmpCommunity.Trim();

        // 1. Read installed Windows printers + TCP/IP port mappings (instant, works offline too)
        progress?.Report(AppText.Pick("Ստուգում եմ Windows-ում տեղադրված տպիչները…", "Reading installed Windows printers…"));
        var windowsPrinters = ReadInstalledWindowsPrinters();
        var existingAddresses = existingPrinters
            .Select(p => ExtractHost(p.Address))
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var existingQueues = existingPrinters
            .Select(p => p.QueueMatch.Trim())
            .Where(q => !string.IsNullOrWhiteSpace(q))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 2. Scan specified IPv4 /24 subnets in parallel
        var hostsToScan = new List<string>();
        foreach (var rawPrefix in subnetPrefixes)
        {
            var normalizedPrefix = NormalizeSubnetPrefix(rawPrefix);
            if (normalizedPrefix is null) continue;
            for (var i = 1; i <= 254; i++)
            {
                var ip = $"{normalizedPrefix}.{i}";
                if (!hostsToScan.Contains(ip, StringComparer.OrdinalIgnoreCase))
                    hostsToScan.Add(ip);
            }
        }

        // Also include IPs resolved from Windows TCP/IP printer ports even if on another VLAN
        foreach (var wp in windowsPrinters)
        {
            if (!string.IsNullOrWhiteSpace(wp.IpAddress)
                && !hostsToScan.Contains(wp.IpAddress, StringComparer.OrdinalIgnoreCase))
                hostsToScan.Add(wp.IpAddress);
        }

        var networkHits = new System.Collections.Concurrent.ConcurrentBag<DiscoveredPrinter>();
        using var httpHandler = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
        using var http = new HttpClient(httpHandler) { Timeout = TimeSpan.FromSeconds(3) };

        var scanned = 0;
        var total = hostsToScan.Count;
        using var gate = new SemaphoreSlim(32, 32);

        var scanTasks = hostsToScan.Select(async ip =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var hit = await ProbeHostAsPrinterAsync(ip, community, http, windowsPrinters, existingAddresses, existingQueues, cancellationToken);
                if (hit is not null) networkHits.Add(hit);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch { }
            finally
            {
                var done = Interlocked.Increment(ref scanned);
                if (done % 16 == 0 || done == total)
                    progress?.Report(AppText.Pick(
                        $"Ստուգում եմ ցանցը՝ {done}/{total} հասցե…",
                        $"Scanning network: {done}/{total} addresses…"));
                gate.Release();
            }
        });

        await Task.WhenAll(scanTasks);

        var matchedIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matchedQueues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var hit in networkHits.OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase))
        {
            results.Add(hit);
            var h = ExtractHost(hit.Address);
            if (!string.IsNullOrWhiteSpace(h)) matchedIps.Add(h);
            if (!string.IsNullOrWhiteSpace(hit.QueueMatch)) matchedQueues.Add(hit.QueueMatch);
        }

        // 3. Add any remaining Windows-installed printers (USB / shared / other subnet unreachable)
        foreach (var wp in windowsPrinters)
        {
            if (IsVirtualWindowsPrinter(wp.Name)) continue;
            if (!string.IsNullOrWhiteSpace(wp.IpAddress) && matchedIps.Contains(wp.IpAddress)) continue;
            if (matchedQueues.Contains(wp.Name)) continue;

            var hasIp = !string.IsNullOrWhiteSpace(wp.IpAddress);
            var address = hasIp ? $"https://{wp.IpAddress}" : "";
            var type = hasIp ? MonitorService.PrinterTypes.SnmpGeneric : MonitorService.PrinterTypes.WindowsQueueOnly;
            var already = (hasIp && existingAddresses.Contains(wp.IpAddress))
                          || existingQueues.Contains(wp.Name)
                          || existingQueues.Any(q => wp.Name.Contains(q, StringComparison.OrdinalIgnoreCase));

            results.Add(new DiscoveredPrinter(
                wp.Name,
                address,
                wp.Name,
                type,
                community,
                hasIp ? "Windows TCP/IP" : "Windows / USB",
                hasIp ? wp.PortName : AppText.Pick("Տեղական կամ տարածված հերթ", "Local or shared queue"),
                already));
        }

        return results
            .OrderBy(r => r.AlreadyAdded)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static async Task<DiscoveredPrinter?> ProbeHostAsPrinterAsync(
        string ip,
        string community,
        HttpClient http,
        List<WindowsPrinterEntry> windowsPrinters,
        HashSet<string> existingAddresses,
        HashSet<string> existingQueues,
        CancellationToken cancellationToken)
    {
        var open9100Task = IsTcpPortOpenAsync(ip, 9100, 380, cancellationToken);
        var open631Task = IsTcpPortOpenAsync(ip, 631, 380, cancellationToken);
        await Task.WhenAll(open9100Task, open631Task);
        var has9100 = open9100Task.Result;
        var has631 = open631Task.Result;
        if (!has9100 && !has631) return null;

        var matchedWin = windowsPrinters.FirstOrDefault(w => string.Equals(w.IpAddress, ip, StringComparison.OrdinalIgnoreCase));
        var sysDescr = await SnmpLiteClient.ReadSysDescrAsync(ip, community, cancellationToken, timeoutMs: 900);
        var hasSnmpCounter = (await SnmpLiteClient.ReadTotalPageCountAsync(ip, community, cancellationToken, timeoutMs: 900)) is not null;
        string? ippModel = null;
        var hasIpp = false;
        if (has631)
        {
            var ipp = await IppJobReader.ReadPrinterSuppliesAsync(http, $"https://{ip}", cancellationToken);
            if (ipp is not null)
            {
                hasIpp = true;
                ippModel = ipp.Model;
            }
        }

        var rawModel = FirstNonEmpty(ippModel, sysDescr, matchedWin?.Name, $"Printer {ip}");
        var friendlyName = CleanDisplayName(rawModel);
        var lower = $"{rawModel} {matchedWin?.Name}".ToLowerInvariant();

        string detectedType;
        if (lower.Contains("l6580") || lower.Contains("l6570") || lower.Contains("l6550")
            || lower.Contains("et-5880") || lower.Contains("et-5850") || lower.Contains("et-5800")
            || lower.Contains("ecotank"))
        {
            detectedType = MonitorService.PrinterTypes.EpsonEcoTank;
        }
        else if (lower.Contains("am-c") || lower.Contains("am-m") || lower.Contains("workforce enterprise")
                 || (lower.Contains("epson") && await LooksLikeEpsonAmWebConfigAsync(ip, http, cancellationToken)))
        {
            detectedType = MonitorService.PrinterTypes.EpsonAmSeries;
        }
        else if (hasSnmpCounter)
        {
            detectedType = MonitorService.PrinterTypes.SnmpGeneric;
        }
        else if (hasIpp)
        {
            detectedType = MonitorService.PrinterTypes.IppOnly;
        }
        else
        {
            detectedType = MonitorService.PrinterTypes.SnmpGeneric;
        }

        var scheme = MonitorService.IsEpsonSeries(detectedType) ? "https" : "http";
        var address = $"{scheme}://{ip}";
        var queueMatch = matchedWin?.Name ?? SuggestQueueMatch(friendlyName);
        var already = existingAddresses.Contains(ip)
                      || (!string.IsNullOrWhiteSpace(queueMatch) && existingQueues.Contains(queueMatch));

        var ports = new List<string>();
        if (has631) ports.Add(hasIpp ? "IPP" : "631");
        if (has9100) ports.Add("9100");
        if (hasSnmpCounter) ports.Add("SNMP");
        var details = string.Join(" · ", ports);
        if (!string.IsNullOrWhiteSpace(sysDescr))
            details = string.IsNullOrWhiteSpace(details) ? Shorten(sysDescr, 55) : $"{details} · {Shorten(sysDescr, 45)}";

        return new DiscoveredPrinter(
            Shorten(friendlyName, 50),
            address,
            queueMatch,
            detectedType,
            community,
            AppText.Pick("Ցանց", "Network"),
            details,
            already);
    }

    private static async Task<bool> LooksLikeEpsonAmWebConfigAsync(string ip, HttpClient http, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(1200));
            using var resp = await http.GetAsync($"https://{ip}/PRESENTATION/ADVANCED/INFO_MENTINFO/TOP", timeout.Token);
            if (!resp.IsSuccessStatusCode) return false;
            var html = await resp.Content.ReadAsStringAsync(timeout.Token);
            return html.Contains("B&W Print from Computer or Mobile Device", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static async Task<bool> IsTcpPortOpenAsync(string host, int port, int timeoutMs, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, timeout.Token);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static List<WindowsPrinterEntry> ReadInstalledWindowsPrinters()
    {
        var list = new List<WindowsPrinterEntry>();
        var portIpMap = ReadWindowsTcpIpPorts();
        try
        {
            foreach (string printerName in PrinterSettings.InstalledPrinters)
            {
                if (string.IsNullOrWhiteSpace(printerName)) continue;
                var portName = ReadPrinterPortName(printerName);
                var ip = ResolvePortIp(portName, portIpMap);
                list.Add(new WindowsPrinterEntry(printerName.Trim(), portName, ip));
            }
        }
        catch { }
        return list;
    }

    private static Dictionary<string, string> ReadWindowsTcpIpPorts()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var portsKey = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Print\Monitors\Standard TCP/IP Port\Ports");
            if (portsKey is null) return map;
            foreach (var subName in portsKey.GetSubKeyNames())
            {
                using var sub = portsKey.OpenSubKey(subName);
                var host = Convert.ToString(sub?.GetValue("HostName"))?.Trim();
                if (string.IsNullOrWhiteSpace(host))
                    host = Convert.ToString(sub?.GetValue("IPAddress"))?.Trim();
                if (!string.IsNullOrWhiteSpace(host))
                    map[subName] = host;
            }
        }
        catch { }
        return map;
    }

    private static string ReadPrinterPortName(string printerName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Control\Print\Printers\{printerName}");
            return Convert.ToString(key?.GetValue("Port"))?.Trim() ?? "";
        }
        catch { return ""; }
    }

    private static string ResolvePortIp(string portName, Dictionary<string, string> portIpMap)
    {
        if (string.IsNullOrWhiteSpace(portName)) return "";
        if (portIpMap.TryGetValue(portName, out var mapped) && IPAddress.TryParse(mapped, out _))
            return mapped;
        var match = Regex.Match(portName, @"\b(\d{1,3}(?:\.\d{1,3}){3})\b");
        if (match.Success && IPAddress.TryParse(match.Groups[1].Value, out _))
            return match.Groups[1].Value;
        return "";
    }

    private static bool IsVirtualWindowsPrinter(string name)
    {
        var lower = name.ToLowerInvariant();
        return lower.Contains("microsoft print to pdf")
               || lower.Contains("microsoft xps")
               || lower.Contains("onenote")
               || lower.Contains("fax")
               || lower.Contains("anydesk")
               || lower.Contains("pdf24")
               || lower.Contains("foxit")
               || lower.Contains("adobe pdf")
               || lower.Contains("cutepdf");
    }

    private static string? NormalizeSubnetPrefix(string raw)
    {
        var trimmed = raw.Trim();
        var match = Regex.Match(trimmed, @"^(\d{1,3})\.(\d{1,3})\.(\d{1,3})(?:\.\d{1,3}(?:/\d{1,2})?)?$");
        if (!match.Success) return null;
        if (!int.TryParse(match.Groups[1].Value, out var a) || a is < 1 or > 254) return null;
        if (!int.TryParse(match.Groups[2].Value, out var b) || b is < 0 or > 255) return null;
        if (!int.TryParse(match.Groups[3].Value, out var c) || c is < 0 or > 255) return null;
        return $"{a}.{b}.{c}";
    }

    private static string ExtractHost(string address)
    {
        if (string.IsNullOrWhiteSpace(address)) return "";
        if (Uri.TryCreate(address, UriKind.Absolute, out var uri)) return uri.Host;
        var match = Regex.Match(address, @"\b(\d{1,3}(?:\.\d{1,3}){3})\b");
        return match.Success ? match.Groups[1].Value : address.Trim();
    }

    private static string CleanDisplayName(string raw) =>
        raw.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)[0].Trim();

    private static string SuggestQueueMatch(string displayName)
    {
        var words = displayName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length >= 2 ? words[^1] : displayName;
    }

    private static string FirstNonEmpty(params string?[] candidates) =>
        candidates.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c))?.Trim() ?? "";

    private static string Shorten(string text, int max) =>
        text.Length <= max ? text : text[..(max - 1)] + "…";

    private sealed record WindowsPrinterEntry(string Name, string PortName, string IpAddress);
}
