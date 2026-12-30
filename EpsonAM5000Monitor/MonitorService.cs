using System.Diagnostics.Eventing.Reader;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace EpsonAM5000Monitor;

internal sealed class MonitorService : IDisposable
{
    private const string PrintLogName = "Microsoft-Windows-PrintService/Operational";
    private const int IppPollSeconds = 5;
    private int _pollSeconds = 60;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    private readonly HttpClient _http;
    private readonly HttpClient _ippHttp;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _refreshSignal = new(0, 1);
    private readonly object _refreshWaitersLock = new();
    private readonly List<TaskCompletionSource<RefreshResult>> _refreshWaiters = [];
    private readonly object _configLock = new();
    private readonly string _dataDirectory = AppStorage.DirectoryPath;
    private readonly string _settingsPath;
    private readonly string _statePath;
    private readonly string _reportPath;
    private readonly string _jobHistoryPath;
    private readonly object _historyLock = new();
    private readonly object _dailyReportLock = new();
    private readonly object _monthlyReportLock = new();
    private readonly object _stateLock = new();
    private readonly Dictionary<string, JobHistoryEntry> _jobHistory = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _importedFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _lastWebConfigSyncUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _lastWebConfigPrintedCounter = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _webConfigSyncLock = new(1, 1);
    private List<PrinterConfig> _printers;
    private readonly Dictionary<string, PrinterState> _states = new(StringComparer.OrdinalIgnoreCase);
    private Task? _worker;
    private Task? _ippWorker;
    private int _disposeStarted;
    private Func<string>? _lastStatusBuilder;

    public event Action<string>? StatusChanged;
    public event Action<IReadOnlyList<ReportItem>>? ReportUpdated;
    public event Action<IReadOnlyList<PrinterConfig>>? PrintersUpdated;
    public string ReportPath => _reportPath;
    public string MonthlyReportDirectory => _dataDirectory;
    public string GetMonthlyReportPath(DateTime month) => Path.Combine(_dataDirectory, $"monthly_report_{month:yyyy-MM}.csv");
    public IReadOnlyList<MonthlyReportItem> GetMonthlyReportItems()
    {
        lock (_monthlyReportLock)
        {
            GenerateMonthlyReports();
            var items = new List<MonthlyReportItem>();
            foreach (var file in Directory.EnumerateFiles(_dataDirectory, "monthly_report_????-??.csv").OrderBy(Path.GetFileName))
            {
                foreach (var line in File.ReadLines(file).Skip(1))
                {
                    var fields = ParseCsv(line);
                    if (fields.Count < 8 || !Regex.IsMatch(fields[0], @"^\d{4}-\d{2}$")) continue;
                    var offset = fields.Count >= 9 ? 1 : 0;
                    var activity = offset == 1 ? fields[3] : "Տպում";
                    int.TryParse(fields[3 + offset], out var jobs);
                    int.TryParse(fields[4 + offset], out var successful);
                    int.TryParse(fields[5 + offset], out var canceled);
                    int.TryParse(fields[6 + offset], out var printed);
                    int.TryParse(fields[7 + offset], out var scanned);
                    items.Add(new MonthlyReportItem(fields[0], fields[1], fields[2], activity, jobs, successful, canceled, printed, scanned));
                }
            }
            return items.OrderBy(i => i.Month).ThenBy(i => i.Printer).ThenBy(i => i.User, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }
    public int PollSeconds => Volatile.Read(ref _pollSeconds);

    public void SetPollSeconds(int seconds) => Volatile.Write(ref _pollSeconds, Math.Clamp(seconds, 10, 3600));

    public void RefreshNow()
    {
        if (Volatile.Read(ref _disposeStarted) != 0) return;
        try { _refreshSignal.Release(); }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    public async Task<RefreshResult> RefreshNowAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _disposeStarted) != 0) throw new ObjectDisposedException(nameof(MonitorService));

        var completion = new TaskCompletionSource<RefreshResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_refreshWaitersLock)
        {
            if (Volatile.Read(ref _disposeStarted) != 0) throw new ObjectDisposedException(nameof(MonitorService));
            _refreshWaiters.Add(completion);
        }

        try
        {
            RefreshNow();
            return await completion.Task.WaitAsync(TimeSpan.FromMinutes(3), cancellationToken);
        }
        finally
        {
            lock (_refreshWaitersLock) _refreshWaiters.Remove(completion);
        }
    }

    private List<TaskCompletionSource<RefreshResult>> TakeRefreshWaiters()
    {
        lock (_refreshWaitersLock)
        {
            var waiters = _refreshWaiters.ToList();
            _refreshWaiters.Clear();
            return waiters;
        }
    }

    private void CompleteRefreshWaiters(IEnumerable<TaskCompletionSource<RefreshResult>> waiters, RefreshResult result)
    {
        foreach (var waiter in waiters) waiter.TrySetResult(result);
    }

    public MonitorService()
    {
        AppStorage.Ensure();
        Directory.CreateDirectory(_dataDirectory);
        _settingsPath = Path.Combine(_dataDirectory, "printers.json");
        _statePath = Path.Combine(_dataDirectory, "state.json");
        _reportPath = Path.Combine(_dataDirectory, "daily_report.csv");
        _jobHistoryPath = Path.Combine(_dataDirectory, "job_history.json");
        var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        var ippHandler = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
        _ippHttp = new HttpClient(ippHandler) { Timeout = TimeSpan.FromSeconds(8) };
        _printers = LoadPrinters();
        LoadStates();
        LoadJobHistory();
        GenerateMonthlyReports();
    }

    public static class PrinterTypes
    {
        public const string EpsonAmSeries = "EpsonAmSeries";
        public const string EpsonEcoTank = "EpsonEcoTank";
        public const string SnmpGeneric = "SnmpGeneric";
        public const string IppOnly = "IppOnly";
        public const string WindowsQueueOnly = "WindowsQueueOnly";
    }

    public static bool IsEpsonSeries(string? printerType) =>
        string.IsNullOrWhiteSpace(printerType)
        || string.Equals(printerType, PrinterTypes.EpsonAmSeries, StringComparison.OrdinalIgnoreCase)
        || string.Equals(printerType, PrinterTypes.EpsonEcoTank, StringComparison.OrdinalIgnoreCase);

    public static string FormatPrinterType(string? printerType) => printerType switch
    {
        PrinterTypes.EpsonEcoTank => AppText.Pick("Epson EcoTank (L6580 / ET-5880)", "Epson EcoTank (L6580 / ET-5880)"),
        PrinterTypes.SnmpGeneric => AppText.Pick("Ունիվերսալ ցանցային (SNMP)", "Universal Network (SNMP)"),
        PrinterTypes.IppOnly => AppText.Pick("Ունիվերսալ IPP / AirPrint", "Universal IPP / AirPrint"),
        PrinterTypes.WindowsQueueOnly => AppText.Pick("USB / Windows հերթ", "USB / Windows queue"),
        _ => AppText.Pick("Epson AM-C / WorkForce", "Epson AM-C / WorkForce")
    };

    public IReadOnlyList<PrinterConfig> GetPrinters()
    {
        lock (_configLock) return _printers.Select(p => p.Clone()).ToList();
    }

    public List<PortableConfigManager.PortablePrinter> ExportPortablePrinters()
    {
        lock (_configLock)
        {
            return _printers.Select(p => new PortableConfigManager.PortablePrinter
            {
                Id = p.Id,
                Name = p.Name,
                Address = p.Address,
                QueueMatch = p.QueueMatch,
                PrinterType = string.IsNullOrWhiteSpace(p.PrinterType) ? PrinterTypes.EpsonAmSeries : p.PrinterType,
                SnmpCommunity = string.IsNullOrWhiteSpace(p.SnmpCommunity) ? "public" : p.SnmpCommunity,
                WebConfigUsername = p.WebConfigUsername,
                WebConfigPassword = UnprotectSecret(p.EncryptedWebConfigPassword)
            }).ToList();
        }
    }

    public void ImportPortablePrinters(IEnumerable<PortableConfigManager.PortablePrinter> imported)
    {
        var list = imported.ToList();
        if (list.Count == 0) return;
        lock (_configLock)
        {
            _printers = list.Select(p => new PrinterConfig
            {
                Id = string.IsNullOrWhiteSpace(p.Id) ? Guid.NewGuid().ToString("N") : p.Id,
                Name = p.Name.Trim(),
                Address = string.IsNullOrWhiteSpace(p.Address) ? "" : NormalizeAddress(p.Address.Trim()),
                QueueMatch = p.QueueMatch.Trim(),
                PrinterType = string.IsNullOrWhiteSpace(p.PrinterType) ? PrinterTypes.EpsonAmSeries : p.PrinterType,
                SnmpCommunity = string.IsNullOrWhiteSpace(p.SnmpCommunity) ? "public" : p.SnmpCommunity.Trim(),
                WebConfigUsername = p.WebConfigUsername.Trim(),
                EncryptedWebConfigPassword = ProtectSecret(p.WebConfigPassword ?? "")
            }).ToList();
            SavePrinters();
        }
        PrintersUpdated?.Invoke(GetPrinters());
        RefreshNow();
    }

    public void AddPrinter(string name, string address, string queueMatch,
        string? webConfigUsername = null, string? webConfigPassword = null,
        string? printerType = null, string? snmpCommunity = null)
    {
        name = name.Trim();
        address = address.Trim();
        queueMatch = queueMatch.Trim();
        var type = string.IsNullOrWhiteSpace(printerType) ? PrinterTypes.EpsonAmSeries : printerType;
        var isWindowsOnly = string.Equals(type, PrinterTypes.WindowsQueueOnly, StringComparison.OrdinalIgnoreCase);

        if (name.Length == 0 || queueMatch.Length == 0 || (!isWindowsOnly && address.Length == 0))
            throw new ArgumentException(isWindowsOnly
                ? AppText.Pick("Լրացրեք տպիչի անունը և Windows-ում տպիչի անվան մասը։", "Enter the printer name and Windows printer queue match.")
                : AppText.Pick("Լրացրեք տպիչի անունը, IP հասցեն և Windows-ում տպիչի անվան մասը։", "Enter the printer name, IP address, and Windows printer queue match."));

        var normalized = string.IsNullOrWhiteSpace(address) ? "" : NormalizeAddress(address);
        if (!isWindowsOnly) ValidateAddress(normalized);
        lock (_configLock)
        {
            if (!isWindowsOnly && _printers.Any(p => p.Address.Equals(normalized, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException(AppText.Pick(
                    "Այս հասցեով տպիչն արդեն ավելացված է։",
                    "A printer with this address already exists."));
            _printers.Add(new PrinterConfig
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = name,
                Address = normalized,
                QueueMatch = queueMatch,
                PrinterType = type,
                SnmpCommunity = string.IsNullOrWhiteSpace(snmpCommunity) ? "public" : snmpCommunity.Trim(),
                WebConfigUsername = (webConfigUsername ?? "").Trim(),
                EncryptedWebConfigPassword = ProtectSecret(webConfigPassword ?? "")
            });
            SavePrinters();
        }
        PrintersUpdated?.Invoke(GetPrinters());
        RefreshNow();
    }

    public int AddPrintersBulk(IEnumerable<PrinterDiscoveryService.DiscoveredPrinter> discovered)
    {
        var added = 0;
        lock (_configLock)
        {
            foreach (var item in discovered)
            {
                var name = item.Name.Trim();
                var queueMatch = item.QueueMatch.Trim();
                var type = string.IsNullOrWhiteSpace(item.PrinterType) ? PrinterTypes.SnmpGeneric : item.PrinterType;
                var isWindowsOnly = string.Equals(type, PrinterTypes.WindowsQueueOnly, StringComparison.OrdinalIgnoreCase);
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(queueMatch)) continue;
                var normalized = string.IsNullOrWhiteSpace(item.Address) ? "" : NormalizeAddress(item.Address.Trim());
                if (!isWindowsOnly && string.IsNullOrWhiteSpace(normalized)) continue;
                if (!isWindowsOnly && _printers.Any(p => p.Address.Equals(normalized, StringComparison.OrdinalIgnoreCase))) continue;
                if (isWindowsOnly && _printers.Any(p => p.QueueMatch.Equals(queueMatch, StringComparison.OrdinalIgnoreCase))) continue;

                _printers.Add(new PrinterConfig
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = name,
                    Address = normalized,
                    QueueMatch = queueMatch,
                    PrinterType = type,
                    SnmpCommunity = string.IsNullOrWhiteSpace(item.SnmpCommunity) ? "public" : item.SnmpCommunity.Trim()
                });
                added++;
            }
            if (added > 0) SavePrinters();
        }
        if (added > 0)
        {
            PrintersUpdated?.Invoke(GetPrinters());
            RefreshNow();
        }
        return added;
    }

    public void RemovePrinter(string id)
    {
        lock (_configLock)
        {
            if (_printers.Count <= 1)
                throw new InvalidOperationException(AppText.Pick(
                    "Պետք է առնվազն մեկ տպիչ մնա։",
                    "At least one printer must remain."));
            _printers.RemoveAll(p => p.Id == id);
            lock (_stateLock)
            {
                _states.Remove(id);
                SaveStatesLocked();
            }
            SavePrinters();
        }
        PrintersUpdated?.Invoke(GetPrinters());
        RefreshNow();
    }

    public void UpdatePrinter(string id, string name, string address, string queueMatch,
        string? webConfigUsername = null, string? webConfigPassword = null, bool clearWebConfigPassword = false,
        string? printerType = null, string? snmpCommunity = null)
    {
        name = name.Trim();
        var rawAddress = address.Trim();
        queueMatch = queueMatch.Trim();
        var type = string.IsNullOrWhiteSpace(printerType) ? PrinterTypes.EpsonAmSeries : printerType;
        var isWindowsOnly = string.Equals(type, PrinterTypes.WindowsQueueOnly, StringComparison.OrdinalIgnoreCase);

        if (name.Length == 0 || queueMatch.Length == 0 || (!isWindowsOnly && rawAddress.Length == 0))
            throw new ArgumentException(isWindowsOnly
                ? AppText.Pick("Լրացրեք տպիչի անունը և Windows-ում տպիչի անվան մասը։", "Enter the printer name and Windows printer queue match.")
                : AppText.Pick("Լրացրեք տպիչի անունը, IP հասցեն և Windows-ում տպիչի անվան մասը։", "Enter the printer name, IP address, and Windows printer queue match."));

        var normalized = string.IsNullOrWhiteSpace(rawAddress) ? "" : NormalizeAddress(rawAddress);
        if (!isWindowsOnly) ValidateAddress(normalized);
        lock (_configLock)
        {
            var printer = _printers.FirstOrDefault(p => p.Id == id)
                          ?? throw new ArgumentException(AppText.Pick(
                              "Ընտրված տպիչը այլևս ցանկում չկա։",
                              "The selected printer is no longer in the list."));
            if (!isWindowsOnly && _printers.Any(p => p.Id != id && p.Address.Equals(normalized, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException(AppText.Pick(
                    "Այս հասցեով տպիչն արդեն ավելացված է։",
                    "A printer with this address already exists."));
            var addressChanged = !printer.Address.Equals(normalized, StringComparison.OrdinalIgnoreCase)
                                 || !string.Equals(printer.PrinterType, type, StringComparison.OrdinalIgnoreCase);
            printer.Name = name;
            printer.Address = normalized;
            printer.QueueMatch = queueMatch;
            printer.PrinterType = type;
            if (snmpCommunity is not null)
                printer.SnmpCommunity = string.IsNullOrWhiteSpace(snmpCommunity) ? "public" : snmpCommunity.Trim();
            if (webConfigUsername is not null)
                printer.WebConfigUsername = webConfigUsername.Trim();
            if (clearWebConfigPassword)
                printer.EncryptedWebConfigPassword = "";
            else if (!string.IsNullOrEmpty(webConfigPassword))
                printer.EncryptedWebConfigPassword = ProtectSecret(webConfigPassword);
            if (addressChanged)
            {
                lock (_stateLock)
                {
                    if (_states.TryGetValue(id, out var state)) state.HasBaseline = false;
                    SaveStatesLocked();
                }
            }
            SavePrinters();
        }
        _lastWebConfigSyncUtc.Remove(id);
        PrintersUpdated?.Invoke(GetPrinters());
        RefreshNow();
    }

    public void Start()
    {
        if (_worker is not null) return;
        _worker = Task.Run(() => RunAsync(_stop.Token));
        _ippWorker = Task.Run(() => RunIppWatcherAsync(_stop.Token));
    }

    public void PublishSavedCurrentReport()
    {
        var today = DateTime.Now.ToString("yyyy-MM-dd");
        var rows = ReadReportRows().Where(row => row.Date == today)
            .Select(row => new ReportItem(row.Printer, row.User, row.Printed, row.Scanned, row.Printed + row.Scanned)).ToList();
        if (rows.Count > 0) ReportUpdated?.Invoke(rows);
    }

    public IReadOnlyList<ReportItem> GetDailyReportItems(DateTime date) => ReadReportRows()
        .Where(row => row.Date == date.ToString("yyyy-MM-dd"))
        .Select(row => new ReportItem(row.Printer, row.User, row.Printed, row.Scanned, row.Printed + row.Scanned))
        .ToList();

    public IReadOnlyList<DailyReportEntry> GetAllDailyReportEntries() => ReadReportRows()
        .Select(row => new DailyReportEntry(row.Date, row.Printer, row.User, row.Printed, row.Scanned, row.Printed + row.Scanned))
        .OrderByDescending(row => row.Date, StringComparer.Ordinal)
        .ThenBy(row => row.Printer, StringComparer.OrdinalIgnoreCase)
        .ThenByDescending(row => row.TotalPages)
        .ThenBy(row => row.User, StringComparer.OrdinalIgnoreCase)
        .ToList();

    public IReadOnlySet<string> GetReportDatesWithData() => ReadReportRows()
        .Select(row => row.Date.Trim())
        .Where(date => date.Length == 10)
        .ToHashSet(StringComparer.Ordinal);

    public void ExportReport(DateTime from, DateTime to, string destination)
    {
        var rows = ReadReportRows().Where(r =>
        {
            return DateTime.TryParse(r.Date, out var day) && day.Date >= from.Date && day.Date <= to.Date;
        }).ToList();
        using var writer = new StreamWriter(destination, false, new UTF8Encoding(true));
        writer.WriteLine("Date,Printer,User,Printed pages,Scanned pages,Total pages");
        foreach (var row in rows) WriteCsvRow(writer, row);
    }

    public int ImportJobHistoryCsv(string path)
    {
        var imported = ParseJobHistoryCsv(path);
        return ApplyImportedJobHistory(imported, GetPrinters());
    }

    public async Task<WebConfigSyncResult> SyncWebConfigJobHistoryNowAsync(string printerId, CancellationToken cancellationToken)
    {
        var configs = GetPrinters();
        var config = configs.FirstOrDefault(p => p.Id == printerId)
                     ?? throw new ArgumentException(AppText.Pick("Տպիչը չի գտնվել։", "Printer not found."));
        var password = UnprotectSecret(config.EncryptedWebConfigPassword);
        if (string.IsNullOrWhiteSpace(password))
        {
            return new WebConfigSyncResult(false, 0, [], AppText.Pick(
                "Նախ լրացրեք և պահպանեք տպիչի Web Config ադմինի գաղտնաբառը։",
                "Enter and save the printer Web Config administrator password first."));
        }

        await _webConfigSyncLock.WaitAsync(cancellationToken);
        try
        {
            var fetch = await EpsonWebConfigJobHistoryClient.FetchJobHistoryCsvAsync(
                config.Address, config.WebConfigUsername, password, cancellationToken);
            if (!fetch.Success || string.IsNullOrWhiteSpace(fetch.CsvContent))
                return new WebConfigSyncResult(false, 0, [], fetch.Message);

            var lines = fetch.CsvContent.Replace("\r\n", "\n").Split('\n');
            var parsed = ParseJobHistoryLines(lines, config);
            var added = ApplyImportedJobHistory(parsed, configs);
            var dates = parsed.Select(p => p.JobDate.ToString("yyyy-MM-dd")).Distinct(StringComparer.Ordinal).OrderBy(d => d).ToList();
            _lastWebConfigSyncUtc[config.Id] = DateTime.UtcNow;
            var msg = dates.Count > 0
                ? AppText.Pick(
                    $"Web Config-ից կարդացվեց {parsed.Count} գրառում (նոր՝ {added})։ Ամսաթվեր՝ {string.Join(", ", dates)}",
                    $"Read {parsed.Count} records ({added} new) from Web Config. Dates: {string.Join(", ", dates)}")
                : AppText.Pick(
                    "Web Config-ում տպման գրառումներ չեն գտնվել։",
                    "No print records were found in Web Config Job History.");
            return new WebConfigSyncResult(true, added, dates, msg);
        }
        finally
        {
            _webConfigSyncLock.Release();
        }
    }

    private int ApplyImportedJobHistory(List<JobHistoryEntry> imported, IReadOnlyList<PrinterConfig> configs)
    {
        var added = 0;
        lock (_historyLock)
        {
            foreach (var item in imported)
            {
                if (!_jobHistory.ContainsKey(item.Key)) added++;
                _jobHistory[item.Key] = item;
            }
            SaveJobHistory();
        }
        var today = DateTime.Now.ToString("yyyy-MM-dd");
        foreach (var day in imported.Select(item => item.JobDate.ToString("yyyy-MM-dd"))
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .Where(day => day != today))
            RebuildHistoricalReportFromJobHistory(day, configs);
        GenerateMonthlyReports();
        bool hasAnyBaseline;
        lock (_stateLock) hasAnyBaseline = _states.Values.Any(s => s.HasBaseline);
        if (hasAnyBaseline)
        {
            WriteDailyReport(today, configs);
            PublishReport(BuildCurrentRows(today, configs));
        }
        else
        {
            PublishSavedCurrentReport();
        }
        return added;
    }

    private void RebuildHistoricalReportFromJobHistory(string day, IReadOnlyList<PrinterConfig> printers)
    {
        lock (_dailyReportLock)
        {
            var existingAll = ReadReportRows();
            var savedRows = existingAll.Where(row => row.Date == day).ToList();
            var allRows = existingAll.Where(row => row.Date != day).ToList();
            var localPrinterNames = printers.Select(p => p.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Preserve rows belonging to remote printers (e.g., pulled from Google Sheets for another site/PC).
            allRows.AddRange(savedRows.Where(row => !localPrinterNames.Contains(row.Printer.Trim())));
            foreach (var printer in printers)
            {
                var oldPrinterRows = savedRows.Where(row => row.Printer.Equals(printer.Name, StringComparison.OrdinalIgnoreCase)).ToList();
                List<JobHistoryEntry> entries;
                lock (_historyLock)
                    entries = SelectEffectiveEntries(_jobHistory.Values.Where(entry => entry.PrinterId == printer.Id
                        && entry.JobDate.ToString("yyyy-MM-dd") == day));
                if (entries.Count == 0)
                {
                    allRows.AddRange(oldPrinterRows);
                    continue;
                }

                var pagesByUser = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var group in entries.GroupBy(entry => entry.User, StringComparer.OrdinalIgnoreCase))
                    pagesByUser[group.Key] = group.Sum(entry => entry.Pages);

                var importedPages = pagesByUser.Values.Sum();
                var previousPrinted = oldPrinterRows.Sum(row => row.Printed);
                var targetPrinted = Math.Max(importedPages, previousPrinted);
                var unassignedPages = Math.Max(0, targetPrinted - importedPages);
                if (unassignedPages > 0)
                    pagesByUser[AppText.CanonicalUnknownUser] = pagesByUser.GetValueOrDefault(AppText.CanonicalUnknownUser) + unassignedPages;

                foreach (var (user, pages) in pagesByUser)
                    allRows.Add(new ReportRow(day, printer.Name, user, pages, 0));

                var previousScans = oldPrinterRows.Sum(row => row.Scanned);
                if (previousScans > 0)
                    allRows.Add(new ReportRow(day, printer.Name, AppText.CanonicalScanUser, 0, previousScans));
            }

            var temp = _reportPath + ".tmp";
            using (var writer = new StreamWriter(temp, false, new UTF8Encoding(true)))
            {
                writer.WriteLine("Date,Printer,User,Printed pages,Scanned pages,Total pages");
                foreach (var row in allRows.OrderBy(row => row.Date).ThenBy(row => row.Printer).ThenBy(row => row.User))
                    WriteCsvRow(writer, row);
            }
            File.Move(temp, _reportPath, true);
        }
    }

    private int ImportDownloadedJobHistoryFiles()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (!Directory.Exists(folder)) return 0;
        var imported = 0;
        foreach (var file in Directory.EnumerateFiles(folder, "JobHistory_*.csv"))
        {
            try
            {
                var modified = File.GetLastWriteTimeUtc(file);
                if (_importedFiles.TryGetValue(file, out var seen) && seen == modified) continue;
                imported += ImportJobHistoryCsv(file);
                _importedFiles[file] = modified;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (InvalidDataException) { }
        }
        return imported;
    }

    private List<JobHistoryEntry> ParseJobHistoryCsv(string path)
    {
        var configs = GetPrinters();
        if (configs.Count == 0)
            throw new InvalidDataException(AppText.Pick(
                "Նախ ավելացրեք տպիչը Կարգավորումներ էջում։",
                "Add a printer in Settings first."));
        var fileName = Path.GetFileName(path);
        var selectedPrinter = configs.FirstOrDefault(p =>
                !string.IsNullOrWhiteSpace(p.QueueMatch) && fileName.Contains(p.QueueMatch, StringComparison.OrdinalIgnoreCase))
            ?? configs.FirstOrDefault(p =>
                !string.IsNullOrWhiteSpace(p.Name) && fileName.Contains(p.Name, StringComparison.OrdinalIgnoreCase))
            ?? configs[0];
        var lines = File.ReadLines(path, Encoding.UTF8).ToList();
        var deviceLine = lines.Take(15)
            .Select(ParseCsv)
            .FirstOrDefault(f => f.Count >= 2 && f[0].Trim().Equals("Device Name", StringComparison.OrdinalIgnoreCase));
        if (deviceLine is not null)
        {
            var dev = deviceLine[1].Trim();
            var byDevice = configs.FirstOrDefault(p =>
                (!string.IsNullOrWhiteSpace(p.QueueMatch) && dev.Contains(p.QueueMatch, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(p.Name) && p.Name.Contains(dev, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(p.Name) && dev.Contains(p.Name, StringComparison.OrdinalIgnoreCase)));
            if (byDevice is not null) selectedPrinter = byDevice;
        }
        return ParseJobHistoryLines(lines, selectedPrinter);
    }

    private List<JobHistoryEntry> ParseJobHistoryLines(IEnumerable<string> lines, PrinterConfig selectedPrinter)
    {
        var records = new List<JobHistoryEntry>();
        var header = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var deviceName = "";
        var dataStarted = false;

        foreach (var line in lines)
        {
            var fields = ParseCsv(line);
            if (!dataStarted)
            {
                if (fields.Count >= 2 && fields[0].Trim().Equals("Device Name", StringComparison.OrdinalIgnoreCase)) deviceName = fields[1].Trim();
                if (fields.Count > 0 && fields[0].Trim().Equals("Receipt No.", StringComparison.OrdinalIgnoreCase))
                {
                    for (var i = 0; i < fields.Count; i++) header[fields[i].Trim()] = i;
                    dataStarted = true;
                }
                continue;
            }

            string Field(string name) => header.TryGetValue(name, out var index) && index < fields.Count ? fields[index].Trim() : "";
            var receipt = Field("Receipt No.");
            if (receipt.Length == 0) continue;
            var type = Field("Type");
            if (!type.Equals("Other Devices", StringComparison.OrdinalIgnoreCase)
                && !type.Equals("Print Stored Documents", StringComparison.OrdinalIgnoreCase)
                && !type.Equals("Copy", StringComparison.OrdinalIgnoreCase)) continue;

            var dateText = Field("Date/Time");
            if (!DateTime.TryParseExact(dateText,
                    ["yyyy.MM.dd HH:mm:ss", "yyyy.MM.dd HH:mm", "yyyy.MM.dd H:mm:ss", "yyyy.MM.dd H:mm",
                     "yyyy/MM/dd HH:mm:ss", "yyyy/MM/dd HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm"],
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeLocal, out var jobDate)) continue;
            // Ignore a printer clock/import error that would create a future report.
            if (jobDate.Date > DateTime.Now.Date) continue;
            var pagesText = Field("Pages");
            var pageMatch = Regex.Match(pagesText, @"^\s*(\d+)");
            if (!pageMatch.Success || !int.TryParse(pageMatch.Groups[1].Value, out var pages) || pages <= 0) continue;
            var source = Field("From");
            var user = source.Contains('\\') ? source[(source.LastIndexOf('\\') + 1)..].Trim() : source.Trim();
            var result = Field("Result");
            var key = CreateJobHistoryKey(selectedPrinter.Id, deviceName, receipt, jobDate, type);
            records.Add(new JobHistoryEntry
            {
                Key = key,
                PrinterId = selectedPrinter.Id,
                Printer = selectedPrinter.Name,
                DeviceName = deviceName,
                ReceiptNo = receipt,
                JobDate = jobDate,
                User = user.Length == 0 ? AppText.CanonicalUnknownUser : user,
                Type = type,
                Result = result,
                Pages = pages,
                Source = "CSV"
            });
        }
        if (!dataStarted)
            throw new InvalidDataException(AppText.Pick(
                "Ֆայլում Epson Job History-ի աղյուսակը չի գտնվել։",
                "Epson Job History table was not found in the file."));
        return records;
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var startup = true;
        while (!cancellationToken.IsCancellationRequested)
        {
            var refreshWaiters = TakeRefreshWaiters();
            var successful = 0;
            var issues = new List<Func<string>>();
            var configs = GetPrinters();
            try { ImportDownloadedJobHistoryFiles(); }
            catch (Exception ex) { issues.Add(() => AppText.Pick($"Job History ներմուծում․ {ex.Message}", $"Job History import: {ex.Message}")); }
            foreach (var config in configs)
            {
                if (cancellationToken.IsCancellationRequested) break;
                try
                {
                    var printerType = string.IsNullOrWhiteSpace(config.PrinterType) ? PrinterTypes.EpsonAmSeries : config.PrinterType;
                    PrinterCounters counters;
                    if (string.Equals(printerType, PrinterTypes.SnmpGeneric, StringComparison.OrdinalIgnoreCase))
                    {
                        var host = Uri.TryCreate(config.Address, UriKind.Absolute, out var snmpUri) ? snmpUri.Host : config.Address;
                        var snmpTotal = await SnmpLiteClient.ReadTotalPageCountAsync(host, config.SnmpCommunity, cancellationToken)
                                        ?? throw new InvalidDataException(AppText.Pick(
                                            "SNMP-ով հաշվիչը չկարդացվեց (ստուգեք UDP 161 և community տողը)։",
                                            "Could not read SNMP counter (check UDP 161 and community string)."));
                        counters = new PrinterCounters(snmpTotal, 0, 0, 0, 0, 0, 0, 0);
                    }
                    else if (string.Equals(printerType, PrinterTypes.IppOnly, StringComparison.OrdinalIgnoreCase)
                             || string.Equals(printerType, PrinterTypes.WindowsQueueOnly, StringComparison.OrdinalIgnoreCase))
                    {
                        counters = new PrinterCounters(0, 0, 0, 0, 0, 0, 0, 0);
                    }
                    else
                    {
                        counters = await ReadPrinterCountersAsync(config, cancellationToken);
                    }
                    var currentTotalPrinted = counters.PrintBw + counters.PrintColor + counters.CopyBw + counters.CopyColor
                                              + counters.OtherPrintBw + counters.OtherPrintColor;
                    // Always read user names (Web Config Job History + IPP) BEFORE calculating and saving reports.
                    if (IsEpsonSeries(printerType)
                        && config.HasWebConfigPassword)
                    {
                        var manualRefresh = refreshWaiters.Count > 0;
                        var syncIssue = await TryAutoSyncWebConfigAsync(config, configs, currentTotalPrinted, startup || manualRefresh, cancellationToken);
                        if (syncIssue is not null)
                        {
                            var msg = syncIssue;
                            issues.Add(() => $"{config.Name}: {msg}");
                        }
                    }
                    if (!string.Equals(printerType, PrinterTypes.WindowsQueueOnly, StringComparison.OrdinalIgnoreCase))
                    {
                        try { await ImportIppJobsAsync(config, configs, cancellationToken); }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                        catch { }
                    }
                    var today = DateTime.Now.ToString("yyyy-MM-dd");
                    var currentMonth = DateTime.Now.ToString("yyyy-MM");
                    bool needsBaseline;
                    bool eventLogInitialized = false;
                    long eventCursor = 0;
                    lock (_stateLock)
                    {
                        needsBaseline = !_states.TryGetValue(config.Id, out var existing) || !existing.HasBaseline;
                        if (!needsBaseline && existing is not null)
                        {
                            eventLogInitialized = existing.EventLogInitialized;
                            eventCursor = existing.EventCursor;
                        }
                    }

                    if (needsBaseline)
                    {
                        var (cursor, ready) = TryGetLatestPrintEventId();
                        lock (_stateLock)
                        {
                            var preservedScans = _states.TryGetValue(config.Id, out var previous) && previous.ScannedPagesByMonth is not null
                                ? new Dictionary<string, int>(previous.ScannedPagesByMonth, StringComparer.OrdinalIgnoreCase)
                                : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                            _states[config.Id] = new PrinterState
                            {
                                Date = today, Baseline = counters, Current = counters,
                                Month = currentMonth,
                                ScannedPagesByMonth = preservedScans,
                                EventCursor = cursor, EventLogInitialized = ready, HasBaseline = true,
                                HasExtendedCounterBaseline = true
                            };
                        }
                    }
                    else
                    {
                        (long Cursor, List<PrintJob> Jobs)? eventRead = null;
                        (long Cursor, bool Ready)? eventInit = null;
                        string? eventReadError = null;
                        if (!eventLogInitialized)
                        {
                            eventInit = TryGetLatestPrintEventId();
                        }
                        else
                        {
                            try { eventRead = ReadPrintEvents(eventCursor, config.QueueMatch); }
                            catch (Exception ex) { eventReadError = ex.Message; }
                        }

                        lock (_stateLock)
                        {
                            if (_states.TryGetValue(config.Id, out var state) && state.HasBaseline)
                            {
                                if (!state.HasExtendedCounterBaseline)
                                {
                                    state.Baseline = ExtendCountersFromLiveValue(state.Baseline, counters);
                                    state.Current = ExtendCountersFromLiveValue(state.Current, counters);
                                    state.HasExtendedCounterBaseline = true;
                                }
                                if (string.IsNullOrWhiteSpace(state.Month)) state.Month = currentMonth;
                                state.ScannedPagesByMonth ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                                if (state.ScannedPagesByMonth.Count == 0 && state.Month == currentMonth)
                                {
                                    var scanSinceDailyBaseline = Delta(state.Current.ScanBw, state.Baseline.ScanBw)
                                                                 + Delta(state.Current.ScanColor, state.Baseline.ScanColor);
                                    if (scanSinceDailyBaseline > 0) state.ScannedPagesByMonth[currentMonth] = scanSinceDailyBaseline;
                                }
                                var scannedDelta = Delta(counters.ScanBw, state.Current.ScanBw) + Delta(counters.ScanColor, state.Current.ScanColor);
                                if (scannedDelta > 0)
                                    state.ScannedPagesByMonth[currentMonth] = state.ScannedPagesByMonth.GetValueOrDefault(currentMonth) + scannedDelta;
                                state.Month = currentMonth;
                                if (state.Date != today)
                                {
                                    var previousDay = state.Date;
                                    state.Current = counters;
                                    if (DateTime.TryParseExact(previousDay, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                                            System.Globalization.DateTimeStyles.None, out var parsedPreviousDay)
                                        && parsedPreviousDay.Date < DateTime.Today)
                                        WriteDailyReport(previousDay, configs);
                                    state.Date = today;
                                    state.Baseline = counters;
                                    state.PrintByUser.Clear();
                                }
                                if (eventInit is { } init)
                                {
                                    state.EventCursor = init.Cursor;
                                    state.EventLogInitialized = init.Ready;
                                    if (!state.EventLogInitialized)
                                        issues.Add(() => AppText.Pick(
                                            $"{config.Name}՝ Windows-ի տպման մատյանը հասանելի չէ",
                                            $"{config.Name}: Windows print log is unavailable"));
                                }
                                else if (eventReadError is not null)
                                {
                                    state.EventLogInitialized = false;
                                    var err = eventReadError;
                                    issues.Add(() => $"{config.Name}: {err}");
                                }
                                else if (eventRead is { } read)
                                {
                                    foreach (var job in read.Jobs)
                                    {
                                        var user = string.IsNullOrWhiteSpace(job.User) ? AppText.CanonicalUnknownUser : job.User.Trim();
                                        state.PrintByUser[user] = state.PrintByUser.GetValueOrDefault(user) + job.Pages;
                                    }
                                    state.EventCursor = Math.Max(state.EventCursor, read.Cursor);
                                }
                                state.Current = counters;
                            }
                        }
                    }
                    successful++;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    issues.Add(() => $"{config.Name}: {ex.Message}");
                }
            }

            bool hasAnyBaseline;
            lock (_stateLock) hasAnyBaseline = _states.Values.Any(s => s.HasBaseline);
            if (hasAnyBaseline)
            {
                var reportDay = DateTime.Now.ToString("yyyy-MM-dd");
                WriteDailyReport(reportDay, configs);
                SaveStates();
                PublishReport(BuildCurrentRows(reportDay, configs));
                GenerateMonthlyReports();

                var recentUnknownPrinters = GetPrintersWithRecentUnknownPages(configs);
                foreach (var printerName in recentUnknownPrinters)
                {
                    var p = configs.FirstOrDefault(c => c.Name.Equals(printerName, StringComparison.OrdinalIgnoreCase));
                    if (p is not null && !p.HasWebConfigPassword)
                    {
                        var name = p.Name;
                        issues.Add(() => AppText.Pick(
                            $"{name}՝ օգտվողների անունները կարդալու համար Կարգավորումներում մուտքագրեք Web Config ադմինի գաղտնաբառը",
                            $"{name}: enter Web Config admin password in Settings to read all user names"));
                    }
                }
            }
            var checkedAt = DateTime.Now;
            var total = configs.Count;
            var issueMessages = issues.Select(i => i()).ToList();
            Func<string> statusBuilder = startup && successful == 0 && issues.Count == 0
                ? AppText.FormatStatusChecking
                : () => AppText.FormatStatusSummary(successful, total, checkedAt, issueMessages);
            PublishStatus(statusBuilder);
            CompleteRefreshWaiters(refreshWaiters, new RefreshResult(successful, total, checkedAt, issueMessages));
            startup = false;

            try { await _refreshSignal.WaitAsync(TimeSpan.FromSeconds(PollSeconds), cancellationToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task<PrinterCounters> ReadPrinterCountersAsync(PrinterConfig printer, CancellationToken token)
    {
        var isEcoTank = string.Equals(printer.PrinterType, PrinterTypes.EpsonEcoTank, StringComparison.OrdinalIgnoreCase);
        Exception? lastError = null;
        if (Uri.TryCreate(printer.Address, UriKind.Absolute, out var baseUri)
            && (baseUri.Scheme == Uri.UriSchemeHttp || baseUri.Scheme == Uri.UriSchemeHttps))
        {
            var altScheme = baseUri.Scheme == Uri.UriSchemeHttps ? Uri.UriSchemeHttp : Uri.UriSchemeHttps;
            var schemes = new[] { baseUri.Scheme, altScheme };
            foreach (var scheme in schemes)
            {
                try
                {
                    var hostBase = new UriBuilder(baseUri) { Scheme = scheme, Port = scheme == baseUri.Scheme ? baseUri.Port : -1 }.Uri;
                    var url = new Uri(hostBase, "/PRESENTATION/ADVANCED/INFO_MENTINFO/TOP");
                    var html = await _http.GetStringAsync(url, token);
                    var labels = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    var matches = Regex.Matches(html,
                        @"<dt\b[^>]*class\s*=\s*['""][^'""]*\bkey\b[^'""]*['""][^>]*>(.*?)</dt>\s*<dd\b[^>]*class\s*=\s*['""][^'""]*\bvalue\b[^'""]*['""][^>]*>(.*?)</dd>",
                        RegexOptions.IgnoreCase | RegexOptions.Singleline);
                    foreach (Match match in matches)
                    {
                        var label = WebUtility.HtmlDecode(Regex.Replace(match.Groups[1].Value, "<[^>]+>", ""))
                            .Replace('\u00a0', ' ').Trim().TrimEnd(':').Trim();
                        var value = WebUtility.HtmlDecode(Regex.Replace(match.Groups[2].Value, "<[^>]+>", "")).Replace(" ", "").Trim();
                        if (int.TryParse(value, System.Globalization.NumberStyles.Integer | System.Globalization.NumberStyles.AllowThousands,
                                System.Globalization.CultureInfo.InvariantCulture, out var number)) labels[label] = number;
                    }

                    int? TryAny(params string[] keys)
                    {
                        foreach (var k in keys)
                            if (labels.TryGetValue(k, out var val)) return val;
                        return null;
                    }

                    if (!isEcoTank)
                    {
                        int Need(string label) => labels.TryGetValue(label, out var value)
                            ? value : throw new InvalidDataException(AppText.Pick($"Չգտնվեց հաշվիչը՝ {label}", $"Counter not found: {label}"));
                        return new PrinterCounters(
                            Need("B&W Print from Computer or Mobile Device"),
                            Need("Color Print from Computer or Mobile Device"),
                            Need("B&W Copy"),
                            Need("Color Copy"),
                            Need("B&W Print from Memory Device or Other Functions"),
                            Need("Color Print from Memory Device or Other Functions"),
                            Need("B&W Scan"), Need("Color Scan"));
                    }

                    var bwPrint = TryAny("B&W Print from Computer or Mobile Device", "B&W Print", "Monochrome Pages", "B&W Pages");
                    var colPrint = TryAny("Color Print from Computer or Mobile Device", "Color Print", "Color Pages");
                    var totalPages = TryAny("Total Number of Pages", "Total Pages", "Total Print");
                    if (bwPrint is not null || colPrint is not null || totalPages is not null)
                    {
                        return new PrinterCounters(
                            bwPrint ?? totalPages ?? 0,
                            colPrint ?? 0,
                            TryAny("B&W Copy") ?? 0,
                            TryAny("Color Copy") ?? 0,
                            TryAny("B&W Print from Memory Device or Other Functions") ?? 0,
                            TryAny("Color Print from Memory Device or Other Functions") ?? 0,
                            TryAny("B&W Scan") ?? 0,
                            TryAny("Color Scan") ?? 0);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }
            }
        }

        // EcoTank (L6580) fallback: read universal SNMPv2c Printer-MIB total page counter when Web Config lacks AM-C keys.
        if (isEcoTank)
        {
            var host = Uri.TryCreate(printer.Address, UriKind.Absolute, out var uri) ? uri.Host : printer.Address;
            var snmpTotal = await SnmpLiteClient.ReadTotalPageCountAsync(host, printer.SnmpCommunity, token);
            if (snmpTotal is not null)
                return new PrinterCounters(snmpTotal.Value, 0, 0, 0, 0, 0, 0, 0);
        }

        throw lastError ?? new InvalidDataException(AppText.Pick(
            "Տպիչից հաշվիչը չկարդացվեց։ Ստուգեք IP հասցեն կամ SNMP կարգավորումները։",
            "Could not read counters from the printer. Check the IP address or SNMP settings."));
    }

    private static (long Cursor, bool Ready) TryGetLatestPrintEventId()
    {
        try
        {
            using var reader = new EventLogReader(new EventLogQuery(PrintLogName, PathType.LogName) { ReverseDirection = true });
            using var record = reader.ReadEvent();
            return (record?.RecordId ?? 0, true);
        }
        catch { return (0, false); }
    }

    private static (long Cursor, List<PrintJob> Jobs) ReadPrintEvents(long cursor, string queueMatch)
    {
        var xpath = $"*[System[(EventID=307) and (EventRecordID > {cursor})]]";
        using var reader = new EventLogReader(new EventLogQuery(PrintLogName, PathType.LogName, xpath));
        var jobs = new List<PrintJob>();
        var newest = cursor;
        EventRecord? record;
        while ((record = reader.ReadEvent()) is not null)
        {
            using (record)
            {
                if (record.RecordId is long id) newest = Math.Max(newest, id);
                try
                {
                    string printerName = "";
                    string user = "";
                    int pages = 0;

                    if (record.Properties is { Count: >= 8 })
                    {
                        user = Convert.ToString(record.Properties[2]?.Value)?.Trim() ?? "";
                        printerName = Convert.ToString(record.Properties[4]?.Value)?.Trim() ?? "";
                        int.TryParse(Convert.ToString(record.Properties[7]?.Value), out pages);
                    }
                    else
                    {
                        var xml = XDocument.Parse(record.ToXml());
                        var userData = xml.Descendants().Where(e => e.Name.LocalName.StartsWith("Param", StringComparison.OrdinalIgnoreCase))
                            .GroupBy(e => e.Name.LocalName, StringComparer.OrdinalIgnoreCase)
                            .ToDictionary(g => g.Key, g => g.First().Value, StringComparer.OrdinalIgnoreCase);
                        if (userData.Count == 0)
                        {
                            userData = xml.Descendants().Where(e => e.Name.LocalName == "Data")
                                .GroupBy(e => (string?)e.Attribute("Name") ?? "", StringComparer.OrdinalIgnoreCase)
                                .ToDictionary(g => g.Key, g => g.First().Value, StringComparer.OrdinalIgnoreCase);
                        }
                        printerName = userData.GetValueOrDefault("Param5", "").Trim();
                        user = userData.GetValueOrDefault("Param3", "").Trim();
                        int.TryParse(userData.GetValueOrDefault("Param8", ""), out pages);
                    }

                    if (!printerName.Contains(queueMatch, StringComparison.OrdinalIgnoreCase)) continue;
                    if (pages > 0) jobs.Add(new PrintJob(user, pages));
                }
                catch { }
            }
        }
        return (newest, jobs);
    }

    private void WriteDailyReport(string day, IReadOnlyList<PrinterConfig> printers)
    {
        lock (_dailyReportLock)
        {
            var existingAll = ReadReportRows();
            var localPrinterNames = printers.Select(p => p.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);

            // Preserve ALL rows from other days AND rows for remote printers synced from other PCs/Google Sheets.
            var history = existingAll
                .Where(row => row.Date != day || !localPrinterNames.Contains(row.Printer.Trim()))
                .ToList();
            var existingLocalRows = existingAll
                .Where(row => row.Date == day && localPrinterNames.Contains(row.Printer.Trim()))
                .ToList();

            var freshLocalRows = BuildCurrentRows(day, printers);
            history.AddRange(MergeDayPrinterGroups(existingLocalRows, freshLocalRows));
            WriteReportRowsAtomic(history);
        }
    }

    public int MergeSyncedDailyRows(IReadOnlyList<DailyReportEntry> remoteEntries)
    {
        if (remoteEntries.Count == 0) return 0;
        var validRemote = remoteEntries
            .Where(e => Regex.IsMatch(e.Date?.Trim() ?? "", @"^\d{4}-\d{2}-\d{2}$")
                        && !string.IsNullOrWhiteSpace(e.Printer)
                        && !string.IsNullOrWhiteSpace(e.User))
            .Select(e => new ReportRow(
                e.Date.Trim(),
                e.Printer.Trim(),
                e.User.Trim(),
                Math.Max(0, e.PrintedPages),
                Math.Max(0, e.ScannedPages)))
            .ToList();
        if (validRemote.Count == 0) return 0;

        int changedCount;
        lock (_dailyReportLock)
        {
            var localRows = ReadReportRows();
            var merged = MergeDayPrinterGroups(localRows, validRemote);
            var localMap = localRows
                .GroupBy(r => (r.Date.Trim(), r.Printer.Trim().ToUpperInvariant(), r.User.Trim().ToUpperInvariant()))
                .ToDictionary(g => g.Key, g => (Printed: g.Sum(x => x.Printed), Scanned: g.Sum(x => x.Scanned)));
            var mergedMap = merged
                .GroupBy(r => (r.Date.Trim(), r.Printer.Trim().ToUpperInvariant(), r.User.Trim().ToUpperInvariant()))
                .ToDictionary(g => g.Key, g => (Printed: g.Sum(x => x.Printed), Scanned: g.Sum(x => x.Scanned)));

            changedCount = 0;
            foreach (var (key, val) in mergedMap)
            {
                if (!localMap.TryGetValue(key, out var oldVal) || oldVal.Printed != val.Printed || oldVal.Scanned != val.Scanned)
                    changedCount++;
            }
            if (mergedMap.Count != localMap.Count && changedCount == 0)
                changedCount = Math.Abs(mergedMap.Count - localMap.Count);

            if (changedCount > 0)
                WriteReportRowsAtomic(merged);
        }

        if (changedCount > 0)
        {
            GenerateMonthlyReports();
            PublishSavedCurrentReport();
        }
        return changedCount;
    }

    private void WriteReportRowsAtomic(IEnumerable<ReportRow> rows)
    {
        var temp = _reportPath + ".tmp";
        using (var writer = new StreamWriter(temp, false, new UTF8Encoding(true)))
        {
            writer.WriteLine("Date,Printer,User,Printed pages,Scanned pages,Total pages");
            foreach (var row in rows
                         .OrderBy(r => r.Date, StringComparer.Ordinal)
                         .ThenBy(r => r.Printer, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(r => r.User, StringComparer.OrdinalIgnoreCase))
                WriteCsvRow(writer, row);
        }
        File.Move(temp, _reportPath, true);
    }

    private static bool IsScanUserLabel(string user) =>
        string.Equals(user.Trim(), AppText.CanonicalScanUser, StringComparison.OrdinalIgnoreCase)
        || string.Equals(user.Trim(), "Scan (user not listed in Job History)", StringComparison.OrdinalIgnoreCase);

    private static List<ReportRow> MergeDayPrinterGroups(IEnumerable<ReportRow> first, IEnumerable<ReportRow> second)
    {
        var firstList = first.ToList();
        var secondList = second.ToList();
        var groups = firstList.Concat(secondList)
            .Select(r => (Date: r.Date.Trim(), Printer: r.Printer.Trim()))
            .Distinct(new DatePrinterTupleComparer())
            .OrderBy(k => k.Date, StringComparer.Ordinal)
            .ThenBy(k => k.Printer, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var output = new List<ReportRow>();
        foreach (var key in groups)
        {
            var aRows = firstList.Where(r => r.Date.Trim() == key.Date && r.Printer.Trim().Equals(key.Printer, StringComparison.OrdinalIgnoreCase)).ToList();
            var bRows = secondList.Where(r => r.Date.Trim() == key.Date && r.Printer.Trim().Equals(key.Printer, StringComparison.OrdinalIgnoreCase)).ToList();

            var knownUsers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var aTotalPrinted = 0;
            var bTotalPrinted = 0;
            var aScan = 0;
            var bScan = 0;

            void Accumulate(List<ReportRow> rows, ref int totalPrinted, ref int scanTotal)
            {
                foreach (var r in rows)
                {
                    totalPrinted += Math.Max(0, r.Printed);
                    var user = r.User.Trim();
                    if (IsScanUserLabel(user))
                    {
                        scanTotal += Math.Max(0, r.Scanned);
                    }
                    else if (AppText.IsUnknownUser(user))
                    {
                        if (r.Scanned > 0) scanTotal += r.Scanned;
                    }
                    else
                    {
                        knownUsers[user] = Math.Max(knownUsers.GetValueOrDefault(user), Math.Max(0, r.Printed));
                        if (r.Scanned > 0) scanTotal += r.Scanned;
                    }
                }
            }

            Accumulate(aRows, ref aTotalPrinted, ref aScan);
            Accumulate(bRows, ref bTotalPrinted, ref bScan);

            var knownSum = knownUsers.Values.Sum();
            var targetPrinted = Math.Max(Math.Max(aTotalPrinted, bTotalPrinted), knownSum);
            var unknownPrinted = Math.Max(0, targetPrinted - knownSum);
            var mergedScan = Math.Max(aScan, bScan);

            foreach (var (user, pages) in knownUsers.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
                if (pages > 0) output.Add(new ReportRow(key.Date, key.Printer, user, pages, 0));

            if (unknownPrinted > 0)
                output.Add(new ReportRow(key.Date, key.Printer, AppText.CanonicalUnknownUser, unknownPrinted, 0));

            if (mergedScan > 0)
                output.Add(new ReportRow(key.Date, key.Printer, AppText.CanonicalScanUser, 0, mergedScan));

            if (knownUsers.Values.All(v => v == 0) && unknownPrinted == 0 && mergedScan == 0)
                output.Add(new ReportRow(key.Date, key.Printer, AppText.CanonicalUnknownUser, 0, 0));
        }

        return output;
    }

    private sealed class DatePrinterTupleComparer : IEqualityComparer<(string Date, string Printer)>
    {
        public bool Equals((string Date, string Printer) x, (string Date, string Printer) y) =>
            string.Equals(x.Date, y.Date, StringComparison.Ordinal)
            && string.Equals(x.Printer, y.Printer, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Date, string Printer) obj) =>
            HashCode.Combine(obj.Date, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Printer));
    }

    private List<ReportRow> BuildCurrentRows(string day, IReadOnlyList<PrinterConfig> printers)
    {
        var rows = new List<ReportRow>();
        foreach (var printer in printers)
        {
            List<JobHistoryEntry> imported;
            lock (_historyLock)
                imported = SelectEffectiveEntries(_jobHistory.Values.Where(j => j.PrinterId == printer.Id && j.JobDate.ToString("yyyy-MM-dd") == day));
            int printTotal;
            int scanTotal;
            List<KeyValuePair<string, int>> userPrints;
            lock (_stateLock)
            {
                if (!_states.TryGetValue(printer.Id, out var state) || !state.HasBaseline) continue;
                var sameDay = state.Date == day;
                printTotal = sameDay ? PrintedDelta(state.Current, state.Baseline) : 0;
                scanTotal = sameDay
                    ? Delta(state.Current.ScanBw, state.Baseline.ScanBw) + Delta(state.Current.ScanColor, state.Baseline.ScanColor)
                    : 0;
                userPrints = sameDay ? state.PrintByUser.ToList() : [];
            }

            var pagesByUser = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var group in imported.GroupBy(job => job.User, StringComparer.OrdinalIgnoreCase))
                pagesByUser[group.Key] = group.Sum(job => job.Pages);
            foreach (var (user, pages) in userPrints)
                pagesByUser[user] = Math.Max(pagesByUser.GetValueOrDefault(user), pages);

            var knownPages = pagesByUser.Values.Sum();
            var importedPages = imported.Sum(job => job.Pages);
            var eventPages = userPrints.Sum(job => job.Value);
            var targetPrinted = Math.Max(printTotal, Math.Max(importedPages, eventPages));
            var unknownPages = Math.Max(0, targetPrinted - knownPages);
            if (unknownPages > 0)
                pagesByUser[AppText.CanonicalUnknownUser] = pagesByUser.GetValueOrDefault(AppText.CanonicalUnknownUser) + unknownPages;
            else if (imported.Count == 0 && pagesByUser.Count == 0 && scanTotal == 0)
                pagesByUser[AppText.CanonicalUnknownUser] = 0;

            foreach (var (user, pages) in pagesByUser)
                rows.Add(new ReportRow(day, printer.Name, user, pages, 0));
            if (scanTotal > 0)
                rows.Add(new ReportRow(day, printer.Name, AppText.CanonicalScanUser, 0, scanTotal));
        }
        return rows;
    }

    private List<ReportRow> ReadReportRows()
    {
        lock (_dailyReportLock)
        {
            var rows = new List<ReportRow>();
            if (!File.Exists(_reportPath)) return rows;
            var lines = File.ReadLines(_reportPath).Skip(1);
            foreach (var line in lines)
            {
                var fields = ParseCsv(line);
                if (fields.Count >= 6 && int.TryParse(fields[3], out var printed) && int.TryParse(fields[4], out var scanned))
                    rows.Add(new ReportRow(fields[0], fields[1], fields[2], printed, scanned));
                else if (fields.Count >= 5 && int.TryParse(fields[2], out printed) && int.TryParse(fields[3], out scanned))
                    rows.Add(new ReportRow(fields[0], "Epson AM-C5000", fields[1], printed, scanned));
            }
            return rows;
        }
    }

    private static List<string> ParseCsv(string line)
    {
        var result = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"' && quoted && i + 1 < line.Length && line[i + 1] == '"') { field.Append('"'); i++; }
            else if (line[i] == '"') quoted = !quoted;
            else if (line[i] == ',' && !quoted) { result.Add(field.ToString()); field.Clear(); }
            else field.Append(line[i]);
        }
        result.Add(field.ToString());
        return result;
    }

    private static void WriteCsvRow(StreamWriter writer, ReportRow row) =>
        writer.WriteLine($"{row.Date},{Csv(row.Printer)},{Csv(row.User)},{row.Printed},{row.Scanned},{row.Printed + row.Scanned}");

    private static string Csv(string text) => $"\"{text.Replace("\"", "\"\"")}\"";
    private static int Delta(int current, int baseline) => Math.Max(0, current - baseline);
    private static int PrintedDelta(PrinterCounters current, PrinterCounters baseline) =>
        Delta(current.PrintBw, baseline.PrintBw) + Delta(current.PrintColor, baseline.PrintColor)
        + Delta(current.CopyBw, baseline.CopyBw) + Delta(current.CopyColor, baseline.CopyColor)
        + Delta(current.OtherPrintBw, baseline.OtherPrintBw) + Delta(current.OtherPrintColor, baseline.OtherPrintColor);
    private static PrinterCounters ExtendCountersFromLiveValue(PrinterCounters saved, PrinterCounters live) => saved with
    {
        CopyBw = live.CopyBw,
        CopyColor = live.CopyColor,
        OtherPrintBw = live.OtherPrintBw,
        OtherPrintColor = live.OtherPrintColor
    };
    private static string NormalizeAddress(string input)
    {
        var value = input.Contains("://", StringComparison.Ordinal) ? input : "https://" + input;
        return value.TrimEnd('/');
    }

    private static void ValidateAddress(string normalized)
    {
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            throw new ArgumentException(AppText.Pick(
                "Տպիչի IP հասցեն կամ URL-ը սխալ է։",
                "Invalid printer IP address or URL."));
        }
    }

    private List<PrinterConfig> LoadPrinters()
    {
        if (File.Exists(_settingsPath))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<List<PrinterConfig>>(File.ReadAllText(_settingsPath), JsonOptions);
                if (loaded is { Count: > 0 }) return loaded;
            }
            catch { }
        }
        var initial = new List<PrinterConfig>
        {
            new() { Id = "epson-amc5000-default", Name = "Epson AM-C5000", Address = "https://192.168.1.85", QueueMatch = "AM-C5000" }
        };
        SavePrinters(initial);
        return initial;
    }

    private void SavePrinters() => SavePrinters(_printers);
    private void SavePrinters(List<PrinterConfig> printers)
    {
        var temp = _settingsPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(printers, JsonOptions));
        File.Move(temp, _settingsPath, true);
    }

    private void LoadStates()
    {
        if (!File.Exists(_statePath)) return;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(_statePath));
            if (doc.RootElement.TryGetProperty("Printers", out _))
            {
                var root = JsonSerializer.Deserialize<PersistedState>(doc.RootElement.GetRawText(), JsonOptions);
                if (root is not null)
                    foreach (var item in root.Printers) _states[item.Key] = item.Value;
                return;
            }
            var legacy = JsonSerializer.Deserialize<LegacyState>(doc.RootElement.GetRawText(), JsonOptions);
            var defaultPrinter = _printers.FirstOrDefault();
            if (legacy is not null && defaultPrinter is not null)
                _states[defaultPrinter.Id] = new PrinterState
                {
                    Date = legacy.Date, Baseline = legacy.Baseline, Current = legacy.Current,
                    EventCursor = legacy.EventCursor, EventLogInitialized = legacy.EventLogInitialized,
                    HasBaseline = true, PrintByUser = legacy.PrintByUser ?? new(StringComparer.OrdinalIgnoreCase)
                };
        }
        catch { _states.Clear(); }
    }

    private void SaveStates()
    {
        lock (_stateLock) SaveStatesLocked();
    }

    private void SaveStatesLocked()
    {
        var temp = _statePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new PersistedState { Printers = _states }, JsonOptions));
        File.Move(temp, _statePath, true);
    }

    private void LoadJobHistory()
    {
        if (!File.Exists(_jobHistoryPath)) return;
        try
        {
            var entries = JsonSerializer.Deserialize<List<JobHistoryEntry>>(File.ReadAllText(_jobHistoryPath), JsonOptions) ?? [];
            foreach (var entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry.ReceiptNo)) continue;
                if (string.IsNullOrWhiteSpace(entry.Source))
                    entry.Source = entry.DeviceName.Equals("IPP", StringComparison.OrdinalIgnoreCase) ? "IPP" : "CSV";
                entry.Key = CreateJobHistoryKey(entry.PrinterId, entry.DeviceName, entry.ReceiptNo, entry.JobDate, entry.Type);
                _jobHistory[entry.Key] = entry;
            }
        }
        catch { _jobHistory.Clear(); }
    }

    private void SaveJobHistory()
    {
        var temp = _jobHistoryPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_jobHistory.Values.ToList(), JsonOptions));
        File.Move(temp, _jobHistoryPath, true);
    }

    private static string CreateJobHistoryKey(string printerId, string device, string receipt, DateTime jobDate, string type) =>
        $"{printerId}|{device}|{receipt}|{jobDate:yyyyMMddHHmmssfffffff}|{type}";

    private async Task<int> ImportIppJobsAsync(PrinterConfig config, IReadOnlyList<PrinterConfig> allConfigs, CancellationToken cancellationToken)
    {
        var ippJobs = await IppJobReader.ReadCompletedJobsAsync(_ippHttp, config.Address, cancellationToken);
        if (ippJobs.Count == 0) return 0;

        var addedDays = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var added = 0;
        lock (_historyLock)
        {
            foreach (var job in ippJobs)
            {
                var key = CreateJobHistoryKey(config.Id, "IPP", job.UniqueId, job.CompletedAt, "Other Devices");
                if (_jobHistory.ContainsKey(key)) continue;
                var duplicateUid = _jobHistory.Values.Any(existing =>
                    existing.PrinterId.Equals(config.Id, StringComparison.OrdinalIgnoreCase)
                    && existing.Source.Equals("IPP", StringComparison.OrdinalIgnoreCase)
                    && existing.ReceiptNo.Equals(job.UniqueId, StringComparison.OrdinalIgnoreCase));
                if (duplicateUid) continue;

                _jobHistory[key] = new JobHistoryEntry
                {
                    Key = key,
                    PrinterId = config.Id,
                    Printer = config.Name,
                    DeviceName = "IPP",
                    ReceiptNo = job.UniqueId,
                    JobDate = job.CompletedAt,
                    User = job.User,
                    Type = "Other Devices",
                    Result = job.Result,
                    Pages = job.Pages,
                    Source = "IPP"
                };
                added++;
                addedDays.Add(job.CompletedAt.ToString("yyyy-MM-dd"));
            }
            if (added > 0) SaveJobHistory();
        }

        if (added == 0) return 0;
        var today = DateTime.Now.ToString("yyyy-MM-dd");
        foreach (var day in addedDays.Where(d => d != today))
            RebuildHistoricalReportFromJobHistory(day, allConfigs);
        return added;
    }

    private async Task RunIppWatcherAsync(CancellationToken cancellationToken)
    {
        // Fast lightweight IPP poll so jobs are captured before Epson's 2-job completed buffer evicts them.
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(IppPollSeconds), cancellationToken);
                var configs = GetPrinters();
                var totalAdded = 0;
                foreach (var config in configs)
                {
                    if (cancellationToken.IsCancellationRequested) break;
                    try
                    {
                        totalAdded += await ImportIppJobsAsync(config, configs, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch { }
                }

                if (totalAdded > 0)
                {
                    bool hasAnyBaseline;
                    lock (_stateLock) hasAnyBaseline = _states.Values.Any(s => s.HasBaseline);
                    if (hasAnyBaseline)
                    {
                        var reportDay = DateTime.Now.ToString("yyyy-MM-dd");
                        WriteDailyReport(reportDay, configs);
                        PublishReport(BuildCurrentRows(reportDay, configs));
                        GenerateMonthlyReports();
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch { }
        }
    }

    private static List<JobHistoryEntry> SelectEffectiveEntries(IEnumerable<JobHistoryEntry> entries)
    {
        var result = new List<JobHistoryEntry>();
        foreach (var group in entries.GroupBy(e => (e.PrinterId, Day: e.JobDate.ToString("yyyy-MM-dd"))))
        {
            var csvEntries = group.Where(e => !e.Source.Equals("IPP", StringComparison.OrdinalIgnoreCase)).ToList();
            var ippEntries = group.Where(e => e.Source.Equals("IPP", StringComparison.OrdinalIgnoreCase)).ToList();
            if (csvEntries.Count == 0)
            {
                result.AddRange(ippEntries);
                continue;
            }
            result.AddRange(csvEntries);
            var maxCsvDate = csvEntries.Max(e => e.JobDate);
            foreach (var ipp in ippEntries)
                if (ipp.JobDate > maxCsvDate.AddMinutes(1))
                    result.Add(ipp);
        }
        return result;
    }

    private void GenerateMonthlyReports()
    {
        lock (_monthlyReportLock)
        {
            List<JobHistoryEntry> entries;
            lock (_historyLock) entries = SelectEffectiveEntries(_jobHistory.Values);
            List<(string PrinterId, Dictionary<string, int> ScansByMonth)> stateScans;
            lock (_stateLock)
            {
                stateScans = _states.Select(kv => (kv.Key, new Dictionary<string, int>(kv.Value.ScannedPagesByMonth ?? new(), StringComparer.OrdinalIgnoreCase))).ToList();
            }
            var dailyRows = ReadReportRows();
            var months = entries.Select(e => e.JobDate.ToString("yyyy-MM"))
                .Concat(dailyRows.Select(r => r.Date.Length >= 7 ? r.Date[..7] : ""))
                .Concat(stateScans.SelectMany(s => s.ScansByMonth.Keys))
                .Where(m => Regex.IsMatch(m, @"^\d{4}-\d{2}$"))
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(m => m).ToList();
            var printers = GetPrinters();
            foreach (var month in months)
            {
                var monthEntries = entries.Where(e => e.JobDate.ToString("yyyy-MM") == month).ToList();
                var path = Path.Combine(_dataDirectory, $"monthly_report_{month}.csv");
                var temp = path + ".tmp";
                using (var writer = new StreamWriter(temp, false, new UTF8Encoding(true)))
                {
                    writer.WriteLine("Month,Printer,User,Activity,Jobs,Successful jobs,Canceled jobs,Printed pages,Scanned pages");
                    var measuredDailyRows = dailyRows.Where(r => r.Date.StartsWith(month, StringComparison.Ordinal)).ToList();
                    if (monthEntries.Count > 0)
                    {
                        var summaries = monthEntries.GroupBy(e => new { e.Printer, e.User, e.Type })
                            .Select(g => new MonthlySummary(month, g.Key.Printer, g.Key.User, ActivityName(g.Key.Type), g.Count(),
                                g.Count(e => e.Result.Equals("OK", StringComparison.OrdinalIgnoreCase)),
                                g.Count(e => e.Result.Equals("Cancel", StringComparison.OrdinalIgnoreCase)), g.Sum(e => e.Pages), 0))
                            .OrderByDescending(s => s.PrintedPages);
                        foreach (var summary in summaries) WriteMonthlyRow(writer, summary);

                        foreach (var group in measuredDailyRows.Where(r => r.Scanned > 0).GroupBy(r => new { r.Printer, r.User }))
                        {
                            WriteMonthlyRow(writer, new MonthlySummary(month, group.Key.Printer, group.Key.User, "Սկան", 0, 0, 0, 0, group.Sum(r => r.Scanned)));
                        }

                        var historyPagesByPrinter = monthEntries
                            .GroupBy(entry => entry.Printer, StringComparer.OrdinalIgnoreCase)
                            .ToDictionary(group => group.Key, group => group.Sum(entry => entry.Pages), StringComparer.OrdinalIgnoreCase);
                        foreach (var printerRows in measuredDailyRows.GroupBy(row => row.Printer, StringComparer.OrdinalIgnoreCase))
                        {
                            var counterPages = printerRows.Sum(row => row.Printed);
                            var historyPages = historyPagesByPrinter.GetValueOrDefault(printerRows.Key);
                            var unassignedPages = Math.Max(0, counterPages - historyPages);
                            if (unassignedPages > 0)
                                WriteMonthlyRow(writer, new MonthlySummary(month, printerRows.Key, AppText.CanonicalUnknownUser,
                                    "Հաշվիչի տարբերություն", 0, 0, 0, unassignedPages, 0));
                        }
                    }
                    else
                    {
                        foreach (var group in measuredDailyRows.GroupBy(r => new { r.Printer, r.User }))
                        {
                            if (group.Sum(r => r.Printed) > 0)
                                WriteMonthlyRow(writer, new MonthlySummary(month, group.Key.Printer, group.Key.User, "Տպում", 0, 0, 0, group.Sum(r => r.Printed), 0));
                            if (group.Sum(r => r.Scanned) > 0)
                                WriteMonthlyRow(writer, new MonthlySummary(month, group.Key.Printer, group.Key.User, "Սկան", 0, 0, 0, 0, group.Sum(r => r.Scanned)));
                        }
                    }

                    foreach (var (id, scansByMonth) in stateScans)
                    {
                        if (!scansByMonth.TryGetValue(month, out var scanned)) continue;
                        var printerName = printers.FirstOrDefault(p => p.Id == id)?.Name ?? id;
                        var dailyScans = measuredDailyRows.Where(r => r.Printer == printerName).Sum(r => r.Scanned);
                        if (dailyScans == 0)
                            WriteMonthlyRow(writer, new MonthlySummary(month, printerName, AppText.CanonicalScanUser, "Սկան", 0, 0, 0, 0, scanned));
                    }
                }
                File.Move(temp, path, true);
            }
        }
    }

    private static string ActivityName(string type) => type.Equals("Copy", StringComparison.OrdinalIgnoreCase) ? "Պատճենում"
        : type.Equals("Print Stored Documents", StringComparison.OrdinalIgnoreCase) ? "Պահված փաստաթուղթ" : "Տպում";

    private static void WriteMonthlyRow(StreamWriter writer, MonthlySummary row) =>
        writer.WriteLine($"{row.Month},{Csv(row.Printer)},{Csv(row.User)},{Csv(row.Activity)},{row.Jobs},{row.Successful},{row.Canceled},{row.PrintedPages},{row.ScannedPages}");

    private void PublishReport(IReadOnlyList<ReportRow> rows) =>
        ReportUpdated?.Invoke(rows.Select(r => new ReportItem(r.Printer, r.User, r.Printed, r.Scanned, r.Printed + r.Scanned)).ToList());

    public void RepublishStatus()
    {
        var builder = Volatile.Read(ref _lastStatusBuilder);
        if (builder is not null) StatusChanged?.Invoke(builder());
    }

    private void PublishStatus(Func<string> builder)
    {
        Volatile.Write(ref _lastStatusBuilder, builder);
        StatusChanged?.Invoke(builder());
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0) return;
        _stop.Cancel();
        var tasks = new[] { _worker, _ippWorker }.Where(t => t is not null).Cast<Task>().ToArray();
        if (tasks.Length == 0)
        {
            _http.Dispose();
            _ippHttp.Dispose();
            _refreshSignal.Dispose();
            _webConfigSyncLock.Dispose();
            _stop.Dispose();
            return;
        }
        var allTasks = Task.WhenAll(tasks);
        try
        {
            if (allTasks.Wait(TimeSpan.FromSeconds(2)))
            {
                _http.Dispose();
                _ippHttp.Dispose();
                _refreshSignal.Dispose();
                _webConfigSyncLock.Dispose();
                _stop.Dispose();
                return;
            }
        }
        catch { }

        _ = allTasks.ContinueWith(_ =>
        {
            _http.Dispose();
            _ippHttp.Dispose();
            _refreshSignal.Dispose();
            _webConfigSyncLock.Dispose();
            _stop.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private async Task<string?> TryAutoSyncWebConfigAsync(
        PrinterConfig config,
        IReadOnlyList<PrinterConfig> allConfigs,
        int currentTotalPrinted,
        bool force,
        CancellationToken cancellationToken)
    {
        var nowUtc = DateTime.UtcNow;
        var hasRecentUnknown = HasRecentUnknownPagesForPrinter(config.Name);
        var printedChanged = !_lastWebConfigPrintedCounter.TryGetValue(config.Id, out var prevPrinted) || currentTotalPrinted != prevPrinted;
        var lastAttempt = _lastWebConfigSyncUtc.TryGetValue(config.Id, out var ts) ? ts : DateTime.MinValue;
        var minGap = printedChanged || hasRecentUnknown ? TimeSpan.FromMinutes(2) : TimeSpan.FromMinutes(10);
        if (!force && nowUtc - lastAttempt < minGap) return null;

        var password = UnprotectSecret(config.EncryptedWebConfigPassword);
        if (string.IsNullOrWhiteSpace(password)) return null;

        await _webConfigSyncLock.WaitAsync(cancellationToken);
        try
        {
            _lastWebConfigSyncUtc[config.Id] = DateTime.UtcNow;
            var fetch = await EpsonWebConfigJobHistoryClient.FetchJobHistoryCsvAsync(
                config.Address, config.WebConfigUsername, password, cancellationToken);
            if (!fetch.Success || string.IsNullOrWhiteSpace(fetch.CsvContent))
                return fetch.Message;

            var lines = fetch.CsvContent.Replace("\r\n", "\n").Split('\n');
            var parsed = ParseJobHistoryLines(lines, config);
            ApplyImportedJobHistory(parsed, allConfigs);
            _lastWebConfigPrintedCounter[config.Id] = currentTotalPrinted;
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
        finally
        {
            _webConfigSyncLock.Release();
        }
    }

    private bool HasRecentUnknownPagesForPrinter(string printerName)
    {
        var cutoff = DateTime.Today.AddDays(-2).ToString("yyyy-MM-dd");
        return ReadReportRows().Any(r =>
            r.Printer.Equals(printerName, StringComparison.OrdinalIgnoreCase)
            && string.CompareOrdinal(r.Date, cutoff) >= 0
            && r.Printed > 0
            && AppText.IsUnknownUser(r.User));
    }

    private List<string> GetPrintersWithRecentUnknownPages(IReadOnlyList<PrinterConfig> configs)
    {
        var cutoff = DateTime.Today.AddDays(-2).ToString("yyyy-MM-dd");
        var rows = ReadReportRows();
        return configs
            .Where(c => rows.Any(r =>
                r.Printer.Equals(c.Name, StringComparison.OrdinalIgnoreCase)
                && string.CompareOrdinal(r.Date, cutoff) >= 0
                && r.Printed > 0
                && AppText.IsUnknownUser(r.User)))
            .Select(c => c.Name)
            .ToList();
    }

    private static string ProtectSecret(string secret)
    {
        if (string.IsNullOrEmpty(secret)) return "";
        var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), null, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(encrypted);
    }

    private static string UnprotectSecret(string encrypted)
    {
        if (string.IsNullOrWhiteSpace(encrypted)) return "";
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(encrypted), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch { return ""; }
    }

    public sealed record SupplyLevelItem(
        string Name,
        string Type,
        string ColorHint,
        int RawLevel,
        int MaxLevel,
        int? Percent,
        string Code = "",
        string PartCode = "");

    public sealed record PaperTrayStatus(string Name, string PaperSize, string PaperType, string Level);

    public sealed record PrinterSupplySnapshot(
        string PrinterId,
        string PrinterName,
        string Address,
        string PrinterType,
        string Model,
        string Source,
        string PrinterStatus,
        string ScannerStatus,
        string OtherStatus,
        IReadOnlyList<SupplyLevelItem> Items,
        IReadOnlyList<PaperTrayStatus> PaperTrays,
        IReadOnlyList<string> StateReasons,
        string? Note);

    public async Task<List<PrinterSupplySnapshot>> ReadAllPrinterSuppliesAsync(CancellationToken cancellationToken)
    {
        var configs = GetPrinters();
        var tasks = configs.Select(async config =>
        {
            var type = string.IsNullOrWhiteSpace(config.PrinterType) ? PrinterTypes.EpsonAmSeries : config.PrinterType;
            if (string.Equals(type, PrinterTypes.WindowsQueueOnly, StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(config.Address))
            {
                return new PrinterSupplySnapshot(
                    config.Id, config.Name, config.Address, type, "", "—",
                    AppText.Pick("Տեղական / USB", "Local / USB"), "—", "", [], [], [],
                    AppText.Pick(
                        "USB / Windows հերթի տպիչներից թանաքի մակարդակը ցանցով չի կարդացվում։",
                        "Ink/toner levels cannot be read over the network for USB / Windows-queue printers."));
            }

            try
            {
                // 1. Epson Product Status (exact Printer Status, Scanner Status, BK/Y/M/C/Maintenance Box, paper cassettes)
                if (IsEpsonSeries(type))
                {
                    var epson = await EpsonProductStatusClient.FetchAsync(_http, config.Address, cancellationToken);
                    if (epson is not null)
                    {
                        var items = epson.Tanks.Select(t =>
                            new SupplyLevelItem(t.Label, t.Type, t.ColorHex, t.Percent, 100, t.Percent, t.Code, t.PartCode)).ToList();
                        var trays = epson.PaperTrays.Select(tr =>
                            new PaperTrayStatus(tr.Name, tr.PaperSize, tr.PaperType, tr.Level)).ToList();
                        return new PrinterSupplySnapshot(
                            config.Id, config.Name, config.Address, type, epson.Model, "Epson Web Config",
                            epson.PrinterStatus, epson.ScannerStatus, epson.OtherStatus,
                            items, trays, [], null);
                    }
                }

                // 2. IPP Get-Printer-Attributes (works across HP, Canon, Brother, Epson, Kyocera, Ricoh, Xerox...)
                var ipp = await IppJobReader.ReadPrinterSuppliesAsync(_ippHttp, config.Address, cancellationToken);
                if (ipp is not null && ipp.Markers.Count > 0)
                {
                    var items = ipp.Markers.Select(m =>
                        new SupplyLevelItem(m.Name, m.Type, m.ColorHex, m.Level, m.MaxLevel, m.Percent)).ToList();
                    var prStatus = ipp.StateReasons.Count > 0 ? string.Join(", ", ipp.StateReasons) : "Available.";
                    return new PrinterSupplySnapshot(
                        config.Id, config.Name, config.Address, type, ipp.Model, "IPP",
                        prStatus, "—", "", items, [], ipp.StateReasons, null);
                }

                // 3. Universal SNMPv2c Printer-MIB fallback
                var host = Uri.TryCreate(config.Address, UriKind.Absolute, out var uri) ? uri.Host : config.Address;
                var snmpItems = await SnmpLiteClient.ReadSuppliesAsync(host, config.SnmpCommunity, cancellationToken);
                if (snmpItems.Count > 0)
                {
                    var items = snmpItems.Select(s =>
                        new SupplyLevelItem(s.Name, s.Type, s.ColorName, s.Level, s.MaxCapacity, s.Percent)).ToList();
                    var prStatus = ipp?.StateReasons.Count > 0 ? string.Join(", ", ipp.StateReasons) : "Available.";
                    return new PrinterSupplySnapshot(
                        config.Id, config.Name, config.Address, type, ipp?.Model ?? "", "SNMP",
                        prStatus, "—", "", items, [], ipp?.StateReasons ?? [], null);
                }

                // 4. Last fallback: try Epson Product Status even if printer type was set to generic
                if (!IsEpsonSeries(type))
                {
                    var epsonFallback = await EpsonProductStatusClient.FetchAsync(_http, config.Address, cancellationToken);
                    if (epsonFallback is not null)
                    {
                        var items = epsonFallback.Tanks.Select(t =>
                            new SupplyLevelItem(t.Label, t.Type, t.ColorHex, t.Percent, 100, t.Percent, t.Code, t.PartCode)).ToList();
                        var trays = epsonFallback.PaperTrays.Select(tr =>
                            new PaperTrayStatus(tr.Name, tr.PaperSize, tr.PaperType, tr.Level)).ToList();
                        return new PrinterSupplySnapshot(
                            config.Id, config.Name, config.Address, type, epsonFallback.Model, "Epson Web Config",
                            epsonFallback.PrinterStatus, epsonFallback.ScannerStatus, epsonFallback.OtherStatus,
                            items, trays, [], null);
                    }
                }

                return new PrinterSupplySnapshot(
                    config.Id, config.Name, config.Address, type, ipp?.Model ?? "", "IPP/SNMP",
                    "Unavailable.", "—", "", [], [], ipp?.StateReasons ?? [],
                    AppText.Pick(
                        "Տպիչը չի փոխանցում թանաքի/տոների տոկոսը։ Ստուգեք կապը կամ SNMP/Web Config կարգավորումները։",
                        "The printer did not report ink/toner levels. Check connectivity or SNMP/Web Config settings."));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new PrinterSupplySnapshot(
                    config.Id, config.Name, config.Address, type, "", "Error",
                    "Offline", "—", "", [], [], [], ex.Message);
            }
        });

        return (await Task.WhenAll(tasks)).ToList();
    }

    public sealed class PrinterConfig
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "";
        public string Address { get; set; } = "";
        public string QueueMatch { get; set; } = "";
        public string PrinterType { get; set; } = PrinterTypes.EpsonAmSeries;
        public string SnmpCommunity { get; set; } = "public";
        public string WebConfigUsername { get; set; } = "";
        public string EncryptedWebConfigPassword { get; set; } = "";
        [System.Text.Json.Serialization.JsonIgnore]
        public bool HasWebConfigPassword => !string.IsNullOrWhiteSpace(EncryptedWebConfigPassword);
        public PrinterConfig Clone() => new()
        {
            Id = Id,
            Name = Name,
            Address = Address,
            QueueMatch = QueueMatch,
            PrinterType = string.IsNullOrWhiteSpace(PrinterType) ? PrinterTypes.EpsonAmSeries : PrinterType,
            SnmpCommunity = string.IsNullOrWhiteSpace(SnmpCommunity) ? "public" : SnmpCommunity,
            WebConfigUsername = WebConfigUsername,
            EncryptedWebConfigPassword = EncryptedWebConfigPassword
        };
        public override string ToString() => $"{Name} — {Address}";
    }

    public sealed record WebConfigSyncResult(bool Success, int AddedCount, IReadOnlyList<string> Dates, string Message);

    public sealed record RefreshResult(int Successful, int Total, DateTime CheckedAt, IReadOnlyList<string> Issues);

    public sealed record DailyReportEntry(string Date, string Printer, string User, int PrintedPages, int ScannedPages, int TotalPages);
    public sealed record ReportItem(string Printer, string User, int PrintedPages, int ScannedPages, int TotalPages);
    public sealed record MonthlyReportItem(string Month, string Printer, string User, string Activity, int Jobs, int Successful, int Canceled, int PrintedPages, int ScannedPages);
    private sealed record MonthlySummary(string Month, string Printer, string User, string Activity, int Jobs, int Successful, int Canceled, int PrintedPages, int ScannedPages);
    private sealed record PrintJob(string User, int Pages);
    private sealed record ReportRow(string Date, string Printer, string User, int Printed, int Scanned);
    private sealed class JobHistoryEntry
    {
        public string Key { get; set; } = "";
        public string PrinterId { get; set; } = "";
        public string Printer { get; set; } = "";
        public string DeviceName { get; set; } = "";
        public string ReceiptNo { get; set; } = "";
        public DateTime JobDate { get; set; }
        public string User { get; set; } = "";
        public string Type { get; set; } = "";
        public string Result { get; set; } = "";
        public int Pages { get; set; }
        public string Source { get; set; } = "CSV";
    }
    private sealed record PrinterCounters(int PrintBw, int PrintColor, int CopyBw, int CopyColor,
        int OtherPrintBw, int OtherPrintColor, int ScanBw, int ScanColor);

    private sealed class PrinterState
    {
        public string Date { get; set; } = "";
        public string Month { get; set; } = "";
        public Dictionary<string, int> ScannedPagesByMonth { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public PrinterCounters Baseline { get; set; } = new(0, 0, 0, 0, 0, 0, 0, 0);
        public PrinterCounters Current { get; set; } = new(0, 0, 0, 0, 0, 0, 0, 0);
        public long EventCursor { get; set; }
        public bool EventLogInitialized { get; set; }
        public bool HasBaseline { get; set; }
        public bool HasExtendedCounterBaseline { get; set; }
        public Dictionary<string, int> PrintByUser { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }
    private sealed class PersistedState
    {
        public PersistedState() { }
        public Dictionary<string, PrinterState> Printers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }
    private sealed class LegacyState
    {
        public string Date { get; set; } = "";
        public PrinterCounters Baseline { get; set; } = new(0, 0, 0, 0, 0, 0, 0, 0);
        public PrinterCounters Current { get; set; } = new(0, 0, 0, 0, 0, 0, 0, 0);
        public long EventCursor { get; set; }
        public bool EventLogInitialized { get; set; }
        public Dictionary<string, int>? PrintByUser { get; set; }
    }
}
