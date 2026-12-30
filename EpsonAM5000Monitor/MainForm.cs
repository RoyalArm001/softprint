using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace EpsonAM5000Monitor;

internal sealed class MainForm : Form
{
    private const string DefaultUpdateUrl = "https://github.com/RoyalArm001/softprint";
    private static readonly TimeSpan AutoUpdateInterval = TimeSpan.FromHours(3);
    private static readonly TimeSpan AutoUpdateRetryInterval = TimeSpan.FromMinutes(30);
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "EpsonAM5000Monitor";
    private static readonly object _preferencesLock = new();
    private readonly MonitorService _monitor;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly List<Action> _languageBindings = [];
    private readonly Label _status = new();
    private readonly DataGridView _reportGrid = new();
    private readonly DataGridView _dailyGrid = new();
    private readonly DateAvailabilityPicker _dailyDate = new();
    private readonly Label _dailyTotals = new();
    private readonly Button _refreshDailyButton = new();
    private readonly Button _refreshMonthlyButton = new();
    private readonly Button _sendMonthlyEmailButton = new();
    private readonly Button _exportMonthlyButton = new();
    private readonly ComboBox _reportYear = new();
    private readonly ComboBox _reportMonth = new();
    private readonly Label _monthlyTotals = new();
    private readonly DataGridView _printerGrid = new();
    private readonly TextBox _printerName = new();
    private readonly TextBox _printerAddress = new();
    private readonly TextBox _queueMatch = new();
    private readonly TextBox _printerWebUser = new();
    private readonly TextBox _printerWebPassword = new();
    private readonly Button _savePrinter = new();
    private readonly Button _editPrinter = new();
    private readonly Button _syncJobHistoryButton = new();
    private readonly Button _cancelEdit = new();
    private readonly DateTimePicker _dateFrom = new();
    private readonly DateTimePicker _dateTo = new();
    private readonly CheckBox _startup = new();
    private readonly NumericUpDown _pollMinutes = new();
    private readonly DateTimePicker _reportTimePicker = new();
    private readonly ListBox _reportTimesList = new();
    private readonly Button _saveSettings = new();
    private readonly ComboBox _language = new();
    private readonly CheckBox _emailEnabled = new();
    private readonly TextBox _smtpHost = new();
    private readonly NumericUpDown _smtpPort = new();
    private readonly TextBox _smtpUser = new();
    private readonly TextBox _smtpPassword = new();
    private readonly TextBox _emailRecipient = new();
    private readonly TextBox _updateUrl = new();
    private readonly TextBox _updateToken = new();
    private readonly Button _checkUpdateButton = new();
    private readonly CheckBox _sheetsSyncEnabled = new();
    private readonly TextBox _sheetsWebAppUrl = new();
    private readonly TextBox _sheetsSecret = new();
    private readonly Button _syncSheetsButton = new();
    private readonly Button _copySheetsScriptButton = new();
    private readonly Label _sheetsSyncStatus = new();
    private readonly Button _stopExitButton = new();
    private readonly Button _selfDeleteButton = new();
    private readonly Label _emailLoginStatus = new();
    private readonly DateTimePicker _emailSendTime = new();
    private readonly NotifyIcon _tray = new();
    private readonly Icon _appIcon = AppLogo.CreateAppIcon();
    private readonly System.Windows.Forms.Timer _showReportTimer = new();
    private readonly System.Windows.Forms.Timer _printerConnectionTimer = new() { Interval = 3000 };
    private readonly Dictionary<string, PrinterConnectionState> _printerConnectionStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _startHidden;
    private RegisteredWaitHandle? _showWindowWait;
    private RegisteredWaitHandle? _stopAppWait;
    private CancellationTokenSource? _printerProbeCts;
    private string? _editingPrinterId;
    private bool _allowExit;
    private bool _monitorStarted;
    private bool _checkingPrintLog;
    private bool _refreshingMonthly;
    private bool _manualRefreshPending;
    private bool _emailSending;
    private bool _emailLoginVerified;
    private bool _emailLoginChecking;
    private string _emailLoginState = "unchecked";
    private int _emailLoginGeneration;
    private string _lastEmailReportDate = "";
    private string _lastEmailMonthlyReport = "";
    private DateTime _lastEmailAttemptAt = DateTime.MinValue;
    private DateTime _lastMonthlyEmailAttemptAt = DateTime.MinValue;
    private List<string> _reportTimes = ["09:00", "12:00", "15:00", "18:00"];
    private string _lastReportShownMinute = "";
    private string _lastMonthlyOpened = "";
    private string _lastUpdateCheckDate = "";
    private string _lastUpdateCheckUtc = "";
    private DateTime _nextAutoUpdateCheckUtc = DateTime.MinValue;
    private bool _updateInProgress;
    private bool _sheetsSyncInProgress;
    private bool _sheetsDirty = true;
    private string _lastSheetsFingerprint = "";
    private DateTime _nextSheetsSyncUtc = DateTime.MinValue;
    private bool _scheduleTickRunning;
    private bool _printerProbeRunning;

    public MainForm(bool startHidden = false, EventWaitHandle? showEvent = null, EventWaitHandle? stopEvent = null)
    {
        _startHidden = startHidden;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);
        if (showEvent is not null)
        {
            _showWindowWait = ThreadPool.RegisterWaitForSingleObject(showEvent, (_, _) =>
            {
                if (IsDisposed || Disposing || !IsHandleCreated) return;
                try { BeginInvoke(new Action(ShowWindow)); }
                catch (InvalidOperationException) { }
            }, null, Timeout.Infinite, executeOnlyOnce: false);
        }
        if (stopEvent is not null)
        {
            _stopAppWait = ThreadPool.RegisterWaitForSingleObject(stopEvent, (_, _) =>
            {
                if (IsDisposed || Disposing || !IsHandleCreated) return;
                try { BeginInvoke(new Action(ExitApplication)); }
                catch (InvalidOperationException) { }
            }, null, Timeout.Infinite, executeOnlyOnce: true);
        }
        AppStorage.Ensure();
        var savedSettings = LoadPreferences();
        AppText.SetLanguage(savedSettings.Language);
        _monitor = new MonitorService();
        _reportTimes = NormalizeReportTimes(savedSettings.ReportTimes);
        _savedPollMinutes = savedSettings.PollMinutes;

        _languageBindings.Add(() => Text = AppText.Pick("Epson տպիչների մոնիտոր", "Epson Printer Monitor"));
        Icon = _appIcon;
        Width = 1200;
        Height = 900;
        MinimumSize = new Size(900, 620);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = true;
        if (_startHidden)
        {
            ShowInTaskbar = false;
            WindowState = FormWindowState.Minimized;
        }
        else
        {
            var workArea = Screen.FromPoint(Cursor.Position).WorkingArea;
            if (workArea.Width >= 1600 && workArea.Height >= 850)
                WindowState = FormWindowState.Maximized;
        }
        BackColor = Color.FromArgb(246, 248, 251);
        Font = new Font("Segoe UI", 9);

        var logo = new Panel { Location = new Point(20, 10), Size = new Size(46, 46), BackColor = Color.Transparent };
        logo.Paint += (_, e) => AppLogo.Draw(e.Graphics, logo.ClientRectangle);
        var heading = BindText(new Label
        {
            Location = new Point(82, 10),
            Size = new Size(1000, 44),
            Font = new Font("Segoe UI", 16, FontStyle.Bold), ForeColor = Color.FromArgb(35, 84, 135)
        }, "Տպիչների հաշվետվության ծրագիր", "Printer Report Monitor");
        _status.SetBounds(22, 58, 1120, 26);
        _status.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _status.Font = new Font("Segoe UI", 9);
        _status.AutoEllipsis = true;
        _languageBindings.Add(() =>
        {
            if (!_monitorStarted && !_checkingPrintLog)
                _status.Text = AppText.Pick("Միացնում եմ մոնիտորը…", "Starting monitor…");
        });

        var tabs = new TabControl { Location = new Point(16, 94), Size = new Size(1145, 690), Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right, Font = new Font("Segoe UI", 10) };
        tabs.TabPages.Add(BuildDailyReportPage());
        tabs.TabPages.Add(BuildReportPage());
        var settingsPage = BuildSettingsPage(savedSettings.Language);
        tabs.TabPages.Add(settingsPage);
        tabs.SelectedIndexChanged += async (_, _) =>
        {
            if (ReferenceEquals(tabs.SelectedTab, settingsPage))
            {
                _printerConnectionTimer.Start();
                await RefreshPrinterConnectionStatusesAsync();
            }
            else
                StopPrinterConnectionChecks();
        };
        _emailEnabled.Checked = savedSettings.EmailEnabled;
        _smtpHost.Text = savedSettings.SmtpHost;
        _smtpPort.Value = Math.Clamp(savedSettings.SmtpPort, 1, 65535);
        _smtpUser.Text = savedSettings.SmtpUser;
        _smtpPassword.Text = UnprotectPassword(savedSettings.ProtectedPassword);
        _emailRecipient.Text = savedSettings.EmailRecipient;
        var savedUpdateUrl = savedSettings.UpdateUrl?.Trim() ?? "";
        _updateUrl.Text = string.IsNullOrWhiteSpace(savedUpdateUrl) || IsGoogleDriveUrl(savedUpdateUrl)
            ? DefaultUpdateUrl
            : savedUpdateUrl;
        _updateToken.Text = UnprotectPassword(savedSettings.ProtectedUpdateToken);
        _sheetsSyncEnabled.Checked = savedSettings.SheetsSyncEnabled;
        _sheetsWebAppUrl.Text = savedSettings.SheetsWebAppUrl?.Trim() ?? "";
        _sheetsSecret.Text = UnprotectPassword(savedSettings.ProtectedSheetsSecret);
        _emailSendTime.Value = DateTime.Today.Add(ParseClock(savedSettings.EmailSendTime, "09:00"));
        _lastEmailReportDate = savedSettings.LastEmailReportDate;
        _lastEmailMonthlyReport = savedSettings.LastEmailMonthlyReport;
        _lastUpdateCheckDate = savedSettings.LastUpdateCheckDate;
        _lastUpdateCheckUtc = savedSettings.LastUpdateCheckUtc;
        if (DateTime.TryParse(_lastUpdateCheckUtc, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                out var lastCheckUtc)
            && DateTime.UtcNow - lastCheckUtc < AutoUpdateRetryInterval)
            _nextAutoUpdateCheckUtc = lastCheckUtc + AutoUpdateInterval;

        var footer = BindText(new Label
        {
            Location = new Point(22, 800),
            Size = new Size(720, 28),
            ForeColor = Color.DimGray,
            Anchor = AnchorStyles.Left | AnchorStyles.Bottom
        }, "Հաշվետվության և էլ․ փոստի ժամերը փոխեք 3-րդ էջի կարգավորումներում։",
           "Change report and email schedules in Settings (tab 3).");
        Controls.AddRange([logo, heading, _status, tabs, footer]);
        ApplyVisualTheme(this);
        _selfDeleteButton.ForeColor = Color.Firebrick;
        _selfDeleteButton.BackColor = Color.FromArgb(255, 245, 245);
        _selfDeleteButton.FlatAppearance.BorderColor = Color.FromArgb(220, 130, 130);

        var menu = new ContextMenuStrip();
        var showMenuItem = new ToolStripMenuItem(string.Empty, null, (_, _) => ShowWindow());
        BindMenuItem(showMenuItem, "Ցույց տալ հաշվետվությունը", "Show report");
        menu.Items.Add(showMenuItem);
        _tray.Icon = _appIcon;
        _languageBindings.Add(() =>
        {
            if (!_monitorStarted)
                _tray.Text = AppText.Pick("Տպիչների մոնիտոր", "Printer Monitor");
        });
        _tray.ContextMenuStrip = menu;
        _tray.Visible = true;
        _tray.DoubleClick += (_, _) => ShowWindow();

        _showReportTimer.Interval = 30000;
        _showReportTimer.Tick += (_, _) => CheckReportSchedule();
        _printerConnectionTimer.Tick += async (_, _) => await RefreshPrinterConnectionStatusesAsync();

        _monitor.StatusChanged += text =>
        {
            if (IsDisposed || Disposing || !IsHandleCreated) return;
            try { BeginInvoke(new Action(() =>
            {
                if (IsDisposed || Disposing) return;
                _status.Text = text;
                _tray.Text = text.Length > 63 ? text[..63] : text;
            })); }
            catch (InvalidOperationException) { }
        };
        _monitor.ReportUpdated += rows =>
        {
            if (IsDisposed || Disposing || !IsHandleCreated) return;
            try { BeginInvoke(new Action(() =>
            {
                if (IsDisposed || Disposing) return;
                RefreshMonthlyReport();
                RefreshDailyReport();
                _sheetsDirty = true;
            })); }
            catch (InvalidOperationException) { }
        };
        _monitor.PrintersUpdated += printers =>
        {
            if (IsDisposed || Disposing || !IsHandleCreated) return;
            try { BeginInvoke(new Action(() =>
            {
                if (IsDisposed || Disposing) return;
                DisplayPrinters(printers);
                _sheetsDirty = true;
            })); }
            catch (InvalidOperationException) { }
        };

        ApplyLanguage(persist: false);

        Shown += async (_, _) =>
        {
            RefreshMonthlyReport();
            RefreshDailyReport();
            _startup.Checked = true;
            if (!SetStartup(true))
                _status.Text = AppText.Pick(
                    "Ավտոմատ մեկնարկը սահմանափակված է Windows-ի կամ կազմակերպության քաղաքականությամբ։",
                    "Automatic startup is restricted by Windows or organization policy.");
            _monitor.SetPollSeconds((int)_pollMinutes.Value * 60);
            DisplayPrinters(_monitor.GetPrinters());
            _monitor.Start();
            _monitorStarted = true;
            _showReportTimer.Start();

            if (!AppInstaller.DesktopShortcutCreated)
                _status.Text = AppText.Pick(
                    "Desktop-ի shortcut-ը ստեղծել չհաջողվեց։ Ծրագիրը շարունակում է աշխատել։",
                    "Could not create the desktop shortcut. The app will continue running.");

            _checkingPrintLog = true;
            _status.Text = AppText.Pick(
                "Ստուգում եմ Windows-ի տպման մատյանը՝ առանց ադմին հաստատում պահանջելու…",
                "Checking Windows print logging without requesting administrator approval…");
            var logMessage = await Task.Run(PrintLogSetup.CheckAvailability);
            _checkingPrintLog = false;
            if (IsDisposed || Disposing) return;
            if (!string.IsNullOrWhiteSpace(logMessage)) _status.Text = logMessage;
            if (_startHidden)
            {
                ShowInTaskbar = false;
                WindowState = FormWindowState.Minimized;
                Hide();
            }

            // Verify the saved SMTP login automatically on every launch.
            // SMTP authenticates per connection, so it is checked again before each message.
            if (_emailEnabled.Checked)
                await VerifyEmailLoginAsync(showResult: false);
        };

        FormClosed += (_, _) =>
        {
            _showWindowWait?.Unregister(null);
            _stopAppWait?.Unregister(null);
        };
    }

    private TabPage BuildDailyReportPage()
    {
        var page = BindText(new TabPage { BackColor = Color.FromArgb(246, 248, 251), Padding = new Padding(8) },
            "1. Օրական հաշվետվություն", "1. Daily report");
        page.Controls.Add(BindText(new Label { Location = new Point(20, 18), Size = new Size(920, 34), Font = new Font("Segoe UI", 13, FontStyle.Bold), ForeColor = Color.FromArgb(35, 84, 135) },
            "Օրվա տպումների և սկանների հաշվետվություն", "Daily print and scan report"));
        page.Controls.Add(BindText(new Label { Location = new Point(22, 65), Size = new Size(55, 25) }, "Օր", "Date"));
        _dailyDate.SetBounds(78, 59, 170, 34);
        _dailyDate.Value = DateTime.Today;
        _dailyDate.ValueChanged += (_, _) => RefreshDailyReport();
        page.Controls.Add(_dailyDate);
        page.Controls.Add(CreateUsageLegend(new Point(410, 64), 400));
        BindText(_refreshDailyButton, "Թարմացնել", "Refresh");
        _refreshDailyButton.SetBounds(262, 59, 140, 34);
        _refreshDailyButton.Click += async (_, _) => await RefreshNowFromUiAsync();
        page.Controls.Add(_refreshDailyButton);
        _dailyTotals.SetBounds(22, 104, 960, 30);
        _dailyTotals.Font = new Font("Segoe UI", 10, FontStyle.Bold);
        page.Controls.Add(_dailyTotals);
        ConfigureGrid(_dailyGrid);
        _dailyGrid.SetBounds(20, 145, 1080, 490);
        page.Resize += (_, _) => _dailyGrid.SetBounds(20, 145, Math.Max(200, page.ClientSize.Width - 40), Math.Max(200, page.ClientSize.Height - 165));
        foreach (var (name, hy, en) in new[] { ("printer", "Տպիչ", "Printer"), ("user", "Աշխատակից / օգտվող", "Employee / User"), ("printed", "Տպած էջեր", "Printed pages"), ("scanned", "Սկանավորված էջեր", "Scanned pages"), ("total", "Ընդամենը էջեր", "Total pages") })
        {
            _dailyGrid.Columns.Add(name, "");
            BindColumn(_dailyGrid.Columns[^1], hy, en);
        }
        page.Controls.Add(_dailyGrid);
        return page;
    }

    private TabPage BuildReportPage()
    {
        var page = BindText(new TabPage { BackColor = Color.FromArgb(246, 248, 251), Padding = new Padding(8) },
            "2. Ամսական հաշվետվություն", "2. Monthly report");
        var title = BindText(new Label
        {
            Location = new Point(20, 18), Size = new Size(920, 34),
            Font = new Font("Segoe UI", 13, FontStyle.Bold), ForeColor = Color.FromArgb(35, 84, 135)
        }, "Տպումների և սկանավորումների ամփոփում ըստ տարվա և ամսվա", "Print and scan summary by year and month");
        var yearLabel = BindText(new Label { Location = new Point(22, 65), Size = new Size(55, 25) }, "Տարի", "Year");
        _reportYear.DropDownStyle = ComboBoxStyle.DropDownList;
        _reportYear.SetBounds(78, 61, 130, 30);
        _reportYear.SelectedIndexChanged += (_, _) => RefreshMonthlyReport();
        var monthLabel = BindText(new Label { Location = new Point(230, 65), Size = new Size(60, 25) }, "Ամիս", "Month");
        _reportMonth.DropDownStyle = ComboBoxStyle.DropDownList;
        _reportMonth.SetBounds(294, 61, 180, 30);
        _reportMonth.SelectedIndexChanged += (_, _) => RefreshMonthlyReport();
        page.Controls.Add(CreateUsageLegend(new Point(640, 64), 400));
        BindText(_refreshMonthlyButton, "Թարմացնել", "Refresh");
        _refreshMonthlyButton.SetBounds(488, 59, 140, 34);
        _refreshMonthlyButton.Click += async (_, _) => await RefreshNowFromUiAsync();
        _monthlyTotals.SetBounds(22, 104, 960, 30);
        _monthlyTotals.Font = new Font("Segoe UI", 10, FontStyle.Bold);
        _monthlyTotals.ForeColor = Color.FromArgb(65, 76, 91);

        ConfigureGrid(_reportGrid);
        _reportGrid.SetBounds(20, 145, 1080, 365);
        _reportGrid.Columns.Add("printer", "");
        _reportGrid.Columns.Add("user", "");
        _reportGrid.Columns.Add("activity", "");
        _reportGrid.Columns.Add("jobs", "");
        _reportGrid.Columns.Add("printed", "");
        _reportGrid.Columns.Add("scanned", "");
        _reportGrid.Columns.Add("total", "");
        BindColumn(_reportGrid.Columns[0], "Տպիչ", "Printer");
        BindColumn(_reportGrid.Columns[1], "Աշխատակից / օգտվող", "Employee / User");
        BindColumn(_reportGrid.Columns[2], "Գործողություն", "Activity");
        BindColumn(_reportGrid.Columns[3], "Աշխատանքներ", "Jobs");
        BindColumn(_reportGrid.Columns[4], "Տպած էջեր", "Printed pages");
        BindColumn(_reportGrid.Columns[5], "Սկանավորված էջեր", "Scanned pages");
        BindColumn(_reportGrid.Columns[6], "Ընդամենը էջեր", "Total pages");
        _reportGrid.Columns[0].FillWeight = 125;
        _reportGrid.Columns[1].FillWeight = 150;
        _reportGrid.ColumnHeadersHeight = 42;
        _reportGrid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(35, 84, 135);
        _reportGrid.ColumnHeadersDefaultCellStyle.ForeColor = Color.White;
        _reportGrid.ColumnHeadersDefaultCellStyle.Font = new Font("Segoe UI", 10, FontStyle.Bold);
        _reportGrid.EnableHeadersVisualStyles = false;
        _reportGrid.DefaultCellStyle.Font = new Font("Segoe UI", 10);
        _reportGrid.DefaultCellStyle.Padding = new Padding(5, 3, 5, 3);
        _reportGrid.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(239, 244, 249);
        _reportGrid.RowTemplate.Height = 34;
        _reportGrid.BorderStyle = BorderStyle.None;
        _reportGrid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        _reportGrid.GridColor = Color.FromArgb(224, 230, 237);
        _reportGrid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells;

        page.Controls.AddRange([title, yearLabel, _reportYear, monthLabel, _reportMonth, _refreshMonthlyButton, _monthlyTotals, _reportGrid]);
        var reportActions = new Panel
        {
            Height = 132,
            BackColor = Color.FromArgb(246, 248, 251),
            Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom
        };
        var monthActions = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 44,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.Transparent,
            Padding = new Padding(12, 4, 0, 0),
            Margin = Padding.Empty
        };
        BindText(_sendMonthlyEmailButton, "Ուղարկել ընտրված ամիսը email-ով", "Email selected month");
        _sendMonthlyEmailButton.Size = new Size(230, 34);
        _sendMonthlyEmailButton.Margin = new Padding(0, 0, 10, 0);
        _sendMonthlyEmailButton.Click += async (_, _) => await SendSelectedMonthEmailAsync();
        BindText(_exportMonthlyButton, "Արտահանել ընտրված ամիսը CSV", "Export selected month CSV");
        _exportMonthlyButton.Size = new Size(230, 34);
        _exportMonthlyButton.Margin = new Padding(0, 0, 10, 0);
        _exportMonthlyButton.Click += (_, _) => ExportSelectedMonth();
        monthActions.Controls.AddRange([_sendMonthlyEmailButton, _exportMonthlyButton]);

        var rangeActions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            BackColor = Color.Transparent,
            Padding = new Padding(12, 10, 8, 4),
            Margin = Padding.Empty
        };
        rangeActions.Controls.Add(BindText(new Label { TextAlign = ContentAlignment.MiddleLeft, Size = new Size(44, 26), Margin = new Padding(0, 4, 4, 0) }, "Սկսած", "From"));
        _dateFrom.Size = new Size(145, 30);
        _dateFrom.Format = DateTimePickerFormat.Short;
        _dateFrom.Value = DateTime.Today;
        _dateFrom.Margin = new Padding(0, 2, 12, 0);
        rangeActions.Controls.Add(_dateFrom);
        rangeActions.Controls.Add(BindText(new Label { TextAlign = ContentAlignment.MiddleLeft, Size = new Size(38, 26), Margin = new Padding(0, 4, 4, 0) }, "Մինչև", "To"));
        _dateTo.Size = new Size(145, 30);
        _dateTo.Format = DateTimePickerFormat.Short;
        _dateTo.Value = DateTime.Today;
        _dateTo.Margin = new Padding(0, 2, 12, 0);
        rangeActions.Controls.Add(_dateTo);
        var export = BindText(new Button { Size = new Size(175, 34), Margin = new Padding(0, 0, 10, 0) }, "Արտահանել CSV", "Export date range CSV");
        export.Click += (_, _) => ExportReport();
        rangeActions.Controls.Add(export);
        var openFolder = BindText(new Button { Size = new Size(220, 34), Margin = new Padding(0, 0, 8, 0) }, "Բացել հաշվետվությունների պանակը", "Open reports folder");
        openFolder.Click += (_, _) => OpenMonthlyFolder();
        rangeActions.Controls.Add(openFolder);
        reportActions.Controls.Add(rangeActions);
        reportActions.Controls.Add(monthActions);
        page.Controls.Add(reportActions);
        void LayoutReportPage()
        {
            reportActions.SetBounds(0, page.ClientSize.Height - reportActions.Height, page.ClientSize.Width, reportActions.Height);
            _reportGrid.SetBounds(20, 145, Math.Max(200, page.ClientSize.Width - 40), Math.Max(120, reportActions.Top - 155));
        }
        page.Resize += (_, _) => LayoutReportPage();
        LayoutReportPage();
        return page;
    }

    private int _savedPollMinutes = 1;

    private TabPage BuildSettingsPage(string savedLanguage)
    {
        var page = BindText(new TabPage { BackColor = Color.FromArgb(246, 248, 251), Padding = new Padding(8), AutoScroll = true },
            "3. Կարգավորումներ", "3. Settings");
        page.Controls.Add(new Label { Text = "Լեզու / Language", Location = new Point(810, 14), Size = new Size(125, 24) });
        _language.DropDownStyle = ComboBoxStyle.DropDownList;
        _language.Items.AddRange(["Հայերեն", "English"]);
        _language.SelectedIndex = string.Equals(savedLanguage, "English", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        _language.SetBounds(940, 10, 115, 28);
        _language.SelectedIndexChanged += (_, _) => ApplyLanguage(persist: true);
        page.Controls.Add(_language);
        page.Controls.Add(BindText(new Label
        {
            Location = new Point(20, 14), Size = new Size(250, 24), Font = new Font("Segoe UI", 10, FontStyle.Bold)
        }, "Ծրագրի աշխատանք", "Application"));

        page.Controls.Add(BindText(new Label { Location = new Point(22, 43), Size = new Size(235, 22) },
            "Ստուգման պարբերականությունը (րոպե)", "Check interval (minutes)"));
        _pollMinutes.SetBounds(22, 67, 100, 30);
        _pollMinutes.Minimum = 1;
        _pollMinutes.Maximum = 60;
        _pollMinutes.Value = Math.Clamp(_savedPollMinutes, 1, 60);
        page.Controls.Add(_pollMinutes);
        page.Controls.Add(BindText(new Label { Location = new Point(268, 43), Size = new Size(150, 22) }, "Հաշվետվության ժամը", "Report time"));
        _reportTimePicker.SetBounds(268, 67, 105, 30);
        _reportTimePicker.Format = DateTimePickerFormat.Custom;
        _reportTimePicker.CustomFormat = "HH:mm";
        _reportTimePicker.ShowUpDown = true;
        page.Controls.Add(_reportTimePicker);
        var addReportTime = BindText(new Button { Location = new Point(385, 66), Size = new Size(135, 32) }, "Ավելացնել ժամ", "Add time");
        addReportTime.Click += (_, _) => AddReportTime();
        page.Controls.Add(addReportTime);
        _reportTimesList.SetBounds(534, 43, 145, 72);
        page.Controls.Add(_reportTimesList);
        var removeReportTime = BindText(new Button { Location = new Point(690, 66), Size = new Size(110, 32) }, "Հեռացնել", "Remove");
        removeReportTime.Click += (_, _) => RemoveReportTime();
        page.Controls.Add(removeReportTime);
        RefreshReportTimesList();
        BindText(_saveSettings, "Պահպանել կարգավորումները", "Save settings");
        _saveSettings.SetBounds(22, 112, 235, 32);
        _saveSettings.Click += async (_, _) => await SaveSettingsAsync();
        page.Controls.Add(_saveSettings);

        BindText(_startup, "Գործարկել Windows-ի մուտքից հետո", "Start with Windows");
        _startup.AutoSize = true;
        _startup.Location = new Point(270, 119);
        _startup.Checked = IsStartupEnabled();
        _startup.CheckedChanged += (_, _) =>
        {
            if (!SetStartup(_startup.Checked))
                _status.Text = AppText.Pick(
                    "Ավտոմատ մեկնարկը սահմանափակված է Windows-ի կամ կազմակերպության քաղաքականությամբ։ Ծրագիրն այժմ շարունակում է աշխատել։",
                    "Automatic startup is restricted by Windows or organization policy. The app will continue running now.");
        };
        page.Controls.Add(_startup);

        page.Controls.Add(BindText(new Label
        {
            Location = new Point(20, 151), Size = new Size(250, 24), Font = new Font("Segoe UI", 10, FontStyle.Bold)
        }, "Տպիչներ", "Printers"));
        page.Controls.Add(BindText(new Label
        {
            Location = new Point(20, 176), Size = new Size(900, 26), Font = new Font("Segoe UI", 9)
        }, "Ավելացրեք կամ խմբագրեք տպիչը։ Տպիչի անվան մասը վերցրեք Windows-ում տեղադրված տպիչի անունից։",
           "Add or edit a printer. Enter part of the printer name as installed in Windows."));

        page.Controls.Add(BindText(new Label { Location = new Point(22, 205), Size = new Size(180, 22) }, "Ցուցադրվող անուն", "Display name"));
        _printerName.SetBounds(22, 228, 235, 30);
        BindPlaceholder(_printerName, "օր.՝ Epson AM-C5000", "e.g. Epson AM-C5000");
        page.Controls.Add(BindText(new Label { Location = new Point(275, 205), Size = new Size(210, 22) }, "IP հասցե", "IP address"));
        _printerAddress.SetBounds(275, 228, 260, 30);
        BindPlaceholder(_printerAddress, "օր.՝ 192.168.1.85", "e.g. 192.168.1.85");
        page.Controls.Add(BindText(new Label { Location = new Point(553, 205), Size = new Size(300, 22) },
            "Տպիչի անվան մասը Windows-ում", "Windows printer queue match"));
        _queueMatch.SetBounds(553, 228, 300, 30);
        BindPlaceholder(_queueMatch, "օր.՝ AM-C5000", "e.g. AM-C5000");
        page.Controls.Add(BindText(new Label { Location = new Point(22, 264), Size = new Size(235, 22) },
            "Web Config մուտքանուն (ոչ պարտադիր)", "Web Config username (optional)"));
        _printerWebUser.SetBounds(22, 287, 235, 30);
        BindPlaceholder(_printerWebUser, "սովորաբար դատարկ", "usually blank");
        page.Controls.Add(BindText(new Label { Location = new Point(275, 264), Size = new Size(260, 22) },
            "Web Config ադմինի գաղտնաբառ", "Web Config admin password"));
        _printerWebPassword.SetBounds(275, 287, 260, 30);
        _printerWebPassword.UseSystemPasswordChar = true;
        BindPlaceholder(_printerWebPassword, "անունները ավտոմատ կարդալու համար", "to auto-read all user names");
        page.Controls.Add(BindText(new Label
        {
            Location = new Point(553, 287), Size = new Size(460, 32), ForeColor = Color.DimGray
        }, "Գաղտնաբառով ծրագիրն ավտոմատ կկարդա անցած և ներկա օրերի օգտվողների անունները։",
           "With admin password, the app auto-reads user names for past and current days."));
        _languageBindings.Add(UpdateSavePrinterButtonText);
        _savePrinter.SetBounds(22, 326, 220, 34);
        _savePrinter.Click += async (_, _) => await SavePrinterAsync();
        BindText(_editPrinter, "Խմբագրել ընտրվածը", "Edit selected");
        _editPrinter.SetBounds(254, 326, 185, 34);
        _editPrinter.Click += (_, _) => BeginEditPrinter();
        BindText(_syncJobHistoryButton, "Կարդալ անունները հիմա (Web Config)", "Read user names now (Web Config)");
        _syncJobHistoryButton.SetBounds(451, 326, 275, 34);
        _syncJobHistoryButton.Click += async (_, _) => await SyncSelectedPrinterJobHistoryAsync(null);
        BindText(_cancelEdit, "Չեղարկել", "Cancel");
        _cancelEdit.SetBounds(738, 326, 130, 34);
        _cancelEdit.Visible = false;
        _cancelEdit.Click += (_, _) => CancelPrinterEdit();
        page.Controls.AddRange([_printerWebUser, _printerWebPassword, _savePrinter, _editPrinter, _syncJobHistoryButton, _cancelEdit]);

        ConfigureGrid(_printerGrid);
        _printerGrid.SetBounds(22, 370, 1070, 110);
        page.Resize += (_, _) => _printerGrid.Width = Math.Max(600, page.ClientSize.Width - 44);
        _printerGrid.Columns.Add("id", "ID");
        _printerGrid.Columns[0].Visible = false;
        _printerGrid.Columns.Add("name", "");
        _printerGrid.Columns.Add("address", "");
        _printerGrid.Columns.Add("queue", "");
        _printerGrid.Columns.Add("webconfig", "");
        _printerGrid.Columns.Add("connection", "");
        BindColumn(_printerGrid.Columns[1], "Անուն", "Name");
        BindColumn(_printerGrid.Columns[2], "Հասցե", "Address");
        BindColumn(_printerGrid.Columns[3], "Windows հերթի համընկնում", "Windows queue match");
        BindColumn(_printerGrid.Columns[4], "Web Config մուտք", "Web Config login");
        BindColumn(_printerGrid.Columns[5], "Կապ / ms", "Connection / ms");
        _printerGrid.SelectionChanged += (_, _) =>
        {
            var hasSelection = _printerGrid.SelectedRows.Count > 0;
            _editPrinter.Enabled = hasSelection;
            _syncJobHistoryButton.Enabled = hasSelection;
        };
        page.Controls.Add(_printerGrid);

        page.Controls.Add(BindText(new Label
        {
            Location = new Point(20, 496), Size = new Size(400, 24), Font = new Font("Segoe UI", 10, FontStyle.Bold)
        }, "Օրական հաշվետվություն էլ․ փոստով", "Daily email report"));
        BindText(_emailEnabled, "Ուղարկել ամեն օր և ամսվա ավարտին", "Send daily and after month-end");
        _emailEnabled.AutoSize = true;
        _emailEnabled.Location = new Point(22, 524);
        page.Controls.Add(_emailEnabled);

        page.Controls.Add(BindText(new Label { Location = new Point(22, 553), Size = new Size(210, 22) }, "SMTP սերվեր", "SMTP server"));
        _smtpHost.SetBounds(22, 576, 230, 30);
        _smtpHost.PlaceholderText = "smtp.gmail.com";
        page.Controls.Add(_smtpHost);
        page.Controls.Add(BindText(new Label { Location = new Point(270, 553), Size = new Size(90, 22) }, "Պորտ", "Port"));
        _smtpPort.SetBounds(270, 576, 90, 30);
        _smtpPort.Minimum = 1;
        _smtpPort.Maximum = 65535;
        _smtpPort.Value = 587;
        page.Controls.Add(_smtpPort);
        page.Controls.Add(BindText(new Label { Location = new Point(380, 553), Size = new Size(230, 22) }, "Էլ․ փոստ / մուտքանուն", "Email / SMTP login"));
        _smtpUser.SetBounds(380, 576, 230, 30);
        _smtpUser.PlaceholderText = "name@example.com";
        page.Controls.Add(_smtpUser);
        page.Controls.Add(BindText(new Label { Location = new Point(630, 553), Size = new Size(260, 22) },
            "Գաղտնաբառ / App Password", "Password / App Password"));
        _smtpPassword.SetBounds(630, 576, 260, 30);
        _smtpPassword.UseSystemPasswordChar = true;
        page.Controls.Add(_smtpPassword);

        page.Controls.Add(BindText(new Label { Location = new Point(22, 615), Size = new Size(250, 22) }, "Ստացողի էլ․ փոստ", "Recipient email"));
        _emailRecipient.SetBounds(22, 638, 300, 30);
        _emailRecipient.PlaceholderText = "report-recipient@example.com";
        page.Controls.Add(_emailRecipient);
        page.Controls.Add(BindText(new Label { Location = new Point(345, 615), Size = new Size(160, 22) }, "Ուղարկման ժամ", "Send time"));
        _emailSendTime.SetBounds(345, 638, 110, 30);
        _emailSendTime.Format = DateTimePickerFormat.Custom;
        _emailSendTime.CustomFormat = "HH:mm";
        _emailSendTime.ShowUpDown = true;
        page.Controls.Add(_emailSendTime);
        page.Controls.Add(BindText(new Label
        {
            Location = new Point(475, 640), Size = new Size(480, 26), ForeColor = Color.DimGray
        }, "Գաղտնաբառը պահվում է կոդավորված՝ տվյալ Windows հաշվի համար։",
           "Password is stored encrypted for the current Windows user."));
        var testEmail = BindText(new Button { Location = new Point(22, 673), Size = new Size(230, 36) }, "Ուղարկել փորձնական նամակ", "Send test email");
        testEmail.Click += async (_, _) => await SendTestEmailAsync();
        page.Controls.Add(testEmail);
        var checkEmailLogin = BindText(new Button { Location = new Point(266, 673), Size = new Size(215, 36) }, "Ստուգել email մուտքը", "Check email login");
        checkEmailLogin.Click += async (_, _) => await VerifyEmailLoginAsync(showResult: true);
        page.Controls.Add(checkEmailLogin);
        _emailLoginStatus.SetBounds(495, 678, 440, 26);
        _emailLoginStatus.ForeColor = Color.DarkGoldenrod;
        _emailLoginStatus.AutoEllipsis = true;
        _languageBindings.Add(UpdateEmailLoginStatusLabel);
        page.Controls.Add(_emailLoginStatus);
        foreach (var field in new[] { _smtpHost, _smtpUser, _smtpPassword })
            field.TextChanged += (_, _) => ResetEmailLoginVerification();
        _smtpPort.ValueChanged += (_, _) => ResetEmailLoginVerification();
        page.Controls.Add(BindText(new Label { Location = new Point(22, 722), Size = new Size(560, 24), Font = new Font("Segoe UI", 10, FontStyle.Bold) },
            "Ինքնաշխատ թարմացում (GitHub)՝ մեկնարկին և 3 ժամը մեկ", "Automatic update check (GitHub): at startup and every 3 hours"));
        _updateUrl.SetBounds(22, 748, 640, 30);
        _updateUrl.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        _updateUrl.PlaceholderText = DefaultUpdateUrl;
        page.Controls.Add(_updateUrl);
        BindText(_checkUpdateButton, "Ստուգել թարմացումը հիմա", "Check for updates now");
        _checkUpdateButton.SetBounds(678, 746, 200, 34);
        _checkUpdateButton.Click += async (_, _) => await CheckForUpdatesNowAsync();
        page.Controls.Add(_checkUpdateButton);
        page.Controls.Add(BindText(new Label { Location = new Point(22, 786), Size = new Size(640, 22) },
            "GitHub Token (ըստ ցանկության՝ միայն private ռեպոյի համար)",
            "GitHub Token (optional, for private repositories only)"));
        _updateToken.SetBounds(22, 809, 640, 30);
        _updateToken.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        _updateToken.UseSystemPasswordChar = true;
        _updateToken.PlaceholderText = "github_pat_... (Contents: Read)";
        page.Controls.Add(_updateToken);
        page.Controls.Add(BindText(new Label { Location = new Point(22, 845), Size = new Size(860, 38), ForeColor = Color.DimGray },
            "Թարմացումները ներբեռնվում են GitHub Release-ից (version.json և EpsonAM5000Monitor.exe)։ Token-ը պահվում է կոդավորված։ Տվյալները մնում են C:\\Mota-Printer պանակում։",
            "Updates are downloaded from GitHub Releases (version.json and EpsonAM5000Monitor.exe). Token is stored encrypted. App data remains in C:\\Mota-Printer."));

        page.Controls.Add(BindText(new Label
        {
            Location = new Point(22, 893), Size = new Size(560, 24), Font = new Font("Segoe UI", 10, FontStyle.Bold)
        }, "Google Sheets առցանց սինխրոնացում (live)", "Google Sheets live sync"));
        BindText(_sheetsSyncEnabled, "Ավտոմատ ուղարկել թարմացումները Google Sheets (live)", "Automatically sync updates to Google Sheets (live)");
        _sheetsSyncEnabled.AutoSize = true;
        _sheetsSyncEnabled.Location = new Point(22, 921);
        _sheetsSyncEnabled.CheckedChanged += (_, _) => { _sheetsDirty = true; _nextSheetsSyncUtc = DateTime.MinValue; };
        page.Controls.Add(_sheetsSyncEnabled);
        page.Controls.Add(BindText(new Label { Location = new Point(22, 950), Size = new Size(640, 22) },
            "Google Apps Script Web App հղում", "Google Apps Script Web App URL"));
        _sheetsWebAppUrl.SetBounds(22, 972, 640, 30);
        _sheetsWebAppUrl.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        _sheetsWebAppUrl.PlaceholderText = "https://script.google.com/macros/s/.../exec";
        page.Controls.Add(_sheetsWebAppUrl);
        BindText(_syncSheetsButton, "Սինխրոնացնել հիմա", "Sync now");
        _syncSheetsButton.SetBounds(678, 970, 200, 34);
        _syncSheetsButton.Click += async (_, _) => await SyncGoogleSheetsNowAsync();
        page.Controls.Add(_syncSheetsButton);
        page.Controls.Add(BindText(new Label { Location = new Point(22, 1009), Size = new Size(640, 22) },
            "Sync գաղտնաբառ (SYNC_SECRET)", "Sync secret (SYNC_SECRET)"));
        _sheetsSecret.SetBounds(22, 1031, 640, 30);
        _sheetsSecret.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        _sheetsSecret.UseSystemPasswordChar = true;
        BindPlaceholder(_sheetsSecret, "նույն SYNC_SECRET-ը՝ Apps Script-ից", "same SYNC_SECRET set in Apps Script");
        page.Controls.Add(_sheetsSecret);
        BindText(_copySheetsScriptButton, "Պատճենել Apps Script-ը", "Copy Apps Script");
        _copySheetsScriptButton.SetBounds(678, 1029, 200, 34);
        _copySheetsScriptButton.Click += (_, _) => CopyGoogleSheetsScript();
        page.Controls.Add(_copySheetsScriptButton);
        BindText(_sheetsSyncStatus,
            "Ավտոմատ կառուցում է Overview, Daily Report, Monthly Report, Printers և ամսվա էջերը (YYYY-MM)։ Սկզբում Excel ֆայլը պահեք որպես Google Sheets։",
            "Automatically builds Overview, Daily Report, Monthly Report, Printers, and YYYY-MM tabs. Convert Excel files to Google Sheets first.");
        _sheetsSyncStatus.SetBounds(22, 1067, 860, 40);
        _sheetsSyncStatus.ForeColor = Color.DimGray;
        page.Controls.Add(_sheetsSyncStatus);

        page.Controls.Add(BindText(new Label
        {
            Location = new Point(22, 1118), Size = new Size(460, 24), Font = new Font("Segoe UI", 10, FontStyle.Bold), ForeColor = Color.FromArgb(140, 35, 35)
        }, "Ծրագրի կառավարում և ինքնաջնջում", "Service control & uninstall"));
        BindText(_stopExitButton, "Կանգնեցնել և փակել ծրագիրը", "Stop & Exit");
        _stopExitButton.SetBounds(22, 1148, 250, 38);
        _stopExitButton.Click += (_, _) => ConfirmStopAndExit();
        page.Controls.Add(_stopExitButton);
        BindText(_selfDeleteButton, "Կանգնեցնել և ինքնաջնջել ծրագիրը", "Stop & Self-delete");
        _selfDeleteButton.SetBounds(286, 1148, 290, 38);
        _selfDeleteButton.Click += (_, _) => ConfirmStopAndSelfDelete();
        page.Controls.Add(_selfDeleteButton);
        page.Controls.Add(BindText(new Label
        {
            Location = new Point(22, 1192), Size = new Size(880, 42), ForeColor = Color.DimGray
        }, "Ծրագիրը կարելի է փակել միայն Կարգավորումներ էջից։ «Ինքնաջնջել» կոճակը կանգնեցնում է սերվիսը, հեռացնում ավտոմատ մեկնարկը, shortcut-ները և ջնջում ծրագրի ֆայլերը։",
           "The application can only be closed from Settings. Self-delete stops the service, removes startup and shortcuts, and deletes the application files."));
        return page;
    }

    private async Task SaveSettingsAsync()
    {
        _monitor.SetPollSeconds((int)_pollMinutes.Value * 60);
        _lastEmailAttemptAt = DateTime.MinValue;
        _showReportTimer.Stop();
        _showReportTimer.Interval = 30000;
        if (_monitorStarted) _showReportTimer.Start();
        try
        {
            PersistPreferences();
            if (_emailEnabled.Checked
                && !string.IsNullOrWhiteSpace(_smtpHost.Text)
                && !string.IsNullOrWhiteSpace(_smtpUser.Text)
                && !string.IsNullOrWhiteSpace(_smtpPassword.Text))
                await VerifyEmailLoginAsync(showResult: false);
            MessageBox.Show(this,
                AppText.Pick("Կարգավորումները պահպանված են։", "Settings have been saved."),
                AppText.Pick("Պատրաստ է", "Saved"),
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                AppText.Pick($"Կարգավորումները պահպանել չհաջողվեց։\n{ex.Message}", $"Failed to save settings.\n{ex.Message}"),
                AppText.Pick("Սխալ", "Error"),
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ResetEmailLoginVerification()
    {
        _emailLoginGeneration++;
        _emailLoginVerified = false;
        _emailLoginState = "changed";
        UpdateEmailLoginStatusLabel();
    }

    private void UpdateEmailLoginStatusLabel()
    {
        switch (_emailLoginState)
        {
            case "missing":
                _emailLoginStatus.Text = AppText.Pick("Լրացրեք SMTP սերվերը, email մուտքանունը և App Password-ը։", "Enter the SMTP server, email login, and App Password.");
                _emailLoginStatus.ForeColor = Color.Firebrick;
                break;
            case "checking":
                _emailLoginStatus.Text = AppText.Pick("Ստուգում եմ SMTP մուտքը…", "Checking SMTP login…");
                _emailLoginStatus.ForeColor = Color.DarkGoldenrod;
                break;
            case "ok":
                _emailLoginStatus.Text = AppText.Pick("Email մուտքը OK է։ Նամակները կարող են ուղարկվել։", "Email login OK. Reports can now be sent.");
                _emailLoginStatus.ForeColor = Color.ForestGreen;
                break;
            case "failed":
                _emailLoginStatus.Text = AppText.Pick("Email մուտքը չհաստատվեց։", "Email login failed.");
                _emailLoginStatus.ForeColor = Color.Firebrick;
                break;
            case "changed":
                _emailLoginStatus.Text = AppText.Pick("SMTP տվյալները փոխվել են․ կրկին ստուգեք մուտքը։", "SMTP settings changed. Click Check email login again.");
                _emailLoginStatus.ForeColor = Color.DarkGoldenrod;
                break;
            default:
                _emailLoginStatus.Text = AppText.Pick("SMTP մուտքը դեռ ստուգված չէ։ Սեղմեք «Ստուգել email մուտքը»։", "SMTP login has not been checked. Click Check email login.");
                _emailLoginStatus.ForeColor = Color.DarkGoldenrod;
                break;
        }
    }

    private async Task<bool> VerifyEmailLoginAsync(bool showResult)
    {
        if (_emailLoginChecking) return false;
        if (string.IsNullOrWhiteSpace(_smtpHost.Text) || string.IsNullOrWhiteSpace(_smtpUser.Text)
            || string.IsNullOrWhiteSpace(_smtpPassword.Text))
        {
            _emailLoginState = "missing";
            UpdateEmailLoginStatusLabel();
            if (showResult) MessageBox.Show(this, _emailLoginStatus.Text, AppText.Pick("Մուտքի ստուգում", "Email login check"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        _emailLoginChecking = true;
        var generation = _emailLoginGeneration;
        var host = _smtpHost.Text.Trim();
        var port = (int)_smtpPort.Value;
        var username = _smtpUser.Text.Trim();
        var password = NormalizeAppPassword(_smtpPassword.Text);
        _emailLoginState = "checking";
        UpdateEmailLoginStatusLabel();
        try
        {
            await SmtpLoginVerifier.VerifyAsync(host, port, username, password, _lifetimeCts.Token);
            if (IsDisposed || Disposing) return false;
            if (generation != _emailLoginGeneration) return false;
            _emailLoginVerified = true;
            _emailLoginState = "ok";
            UpdateEmailLoginStatusLabel();
            if (showResult) MessageBox.Show(this, _emailLoginStatus.Text, AppText.Pick("Մուտքը հաստատվեց", "Login verified"), MessageBoxButtons.OK, MessageBoxIcon.Information);
            return true;
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            if (IsDisposed || Disposing) return false;
            if (generation != _emailLoginGeneration) return false;
            _emailLoginVerified = false;
            var error = DescribeEmailError(ex);
            _emailLoginState = "failed";
            UpdateEmailLoginStatusLabel();
            _status.Text = error;
            if (showResult) MessageBox.Show(this,
                AppText.Pick($"Մուտքը չհաստատվեց։\n{error}", $"Email login failed.\n{error}"),
                AppText.Pick("Էլ․ փոստի մուտքի սխալ", "Email login error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
        finally { _emailLoginChecking = false; }
    }

    private async Task SendTestEmailAsync()
    {
        if (_emailSending)
        {
            MessageBox.Show(this, AppText.Pick("Նամակ արդեն ուղարկվում է։ Սպասեք ավարտին։", "An email is already being sent. Please wait."),
                AppText.Pick("Սպասեք", "Please wait"), MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        try
        {
            if (string.IsNullOrWhiteSpace(_smtpHost.Text) || string.IsNullOrWhiteSpace(_smtpUser.Text)
                || string.IsNullOrWhiteSpace(_smtpPassword.Text) || string.IsNullOrWhiteSpace(_emailRecipient.Text))
                throw new InvalidOperationException(AppText.Pick("Լրացրեք SMTP սերվերը, մուտքանունը, App Password-ը և ստացողի հասցեն։", "Fill in the SMTP server, login, App Password, and recipient."));
            PersistPreferences();
            if (!await VerifyEmailLoginAsync(showResult: false))
                throw new InvalidOperationException(AppText.Pick(
                    "SMTP մուտքը չհաստատվեց։ Ստուգեք կարգավորումներն ու ինտերնետ կապը։",
                    "SMTP login could not be verified. Check the SMTP settings and connection."));

            _emailSending = true;
            var address = _emailRecipient.Text.Trim();
            var appPassword = NormalizeAppPassword(_smtpPassword.Text);
            using var message = new MailMessage
            {
                From = new MailAddress(_smtpUser.Text.Trim()),
                Subject = AppText.Pick("Տպիչների մոնիտոր — փորձնական նամակ", "Printer monitor — test email"),
                Body = AppText.Pick("Փորձնական նամակ․ SMTP կապը հաջողությամբ աշխատում է։", "Test email: SMTP connection is working.")
            };
            message.To.Add(new MailAddress(address));
            using var client = new SmtpClient(_smtpHost.Text.Trim(), (int)_smtpPort.Value)
            {
                EnableSsl = true,
                Credentials = new NetworkCredential(_smtpUser.Text.Trim(), appPassword),
                DeliveryMethod = SmtpDeliveryMethod.Network,
                Timeout = 30000
            };
            await client.SendMailAsync(message, _lifetimeCts.Token);
            if (IsDisposed || Disposing) return;
            MessageBox.Show(this,
                AppText.Pick($"Փորձնական նամակն ուղարկվեց {address} հասցեին։ Ստուգեք նաև Spam պանակը։", $"Test email sent to {address}. Check the Spam folder too."),
                AppText.Pick("Ուղարկվեց", "Sent"), MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (IsDisposed || Disposing) return;
            MessageBox.Show(this,
                AppText.Pick($"Փորձնական նամակը չուղարկվեց։\n{DescribeEmailError(ex)}", $"Test email failed.\n{DescribeEmailError(ex)}"),
                AppText.Pick("Email-ի սխալ", "Email error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { _emailSending = false; }
    }

    private static string NormalizeAppPassword(string password) => new(password.Where(c => !char.IsWhiteSpace(c)).ToArray());

    private static string DescribeEmailError(Exception error)
    {
        var details = new List<string>();
        for (var current = error; current is not null; current = current.InnerException!)
        {
            var line = current.Message;
            if (current is SmtpException smtp) line = $"SMTP {smtp.StatusCode}: {line}";
            if (!details.Contains(line, StringComparer.OrdinalIgnoreCase)) details.Add(line);
        }
        return string.Join(Environment.NewLine, details);
    }

    private static AppPreferences LoadPreferences()
    {
        lock (_preferencesLock)
        {
            try
            {
                var path = PreferencesPath;
                if (File.Exists(path))
                {
                    var loaded = JsonSerializer.Deserialize<AppPreferences>(File.ReadAllText(path));
                    if (loaded is not null) return loaded;
                }
            }
            catch { }
            return new AppPreferences();
        }
    }

    private void PersistPreferences()
    {
        var settings = new AppPreferences
        {
            Language = _language.SelectedItem?.ToString() == "English" ? "English" : "Հայերեն",
            PollMinutes = (int)_pollMinutes.Value,
            ReportTimes = _reportTimes.OrderBy(t => t).ToList(),
            EmailEnabled = _emailEnabled.Checked,
            SmtpHost = _smtpHost.Text.Trim(),
            SmtpPort = (int)_smtpPort.Value,
            SmtpUser = _smtpUser.Text.Trim(),
            ProtectedPassword = ProtectPassword(_smtpPassword.Text),
            EmailRecipient = _emailRecipient.Text.Trim(),
            EmailSendTime = _emailSendTime.Value.ToString("HH:mm"),
            LastEmailReportDate = _lastEmailReportDate,
            LastEmailMonthlyReport = _lastEmailMonthlyReport,
            UpdateUrl = _updateUrl.Text.Trim(),
            ProtectedUpdateToken = ProtectPassword(_updateToken.Text.Trim()),
            SheetsSyncEnabled = _sheetsSyncEnabled.Checked,
            SheetsWebAppUrl = _sheetsWebAppUrl.Text.Trim(),
            ProtectedSheetsSecret = ProtectPassword(_sheetsSecret.Text.Trim()),
            LastUpdateCheckDate = _lastUpdateCheckDate,
            LastUpdateCheckUtc = _lastUpdateCheckUtc
        };
        WritePreferencesAtomic(settings);
    }

    private static void WritePreferencesAtomic(AppPreferences settings)
    {
        lock (_preferencesLock)
        {
            var path = PreferencesPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(settings));
            File.Move(temp, path, overwrite: true);
        }
    }

    private static string PreferencesPath => Path.Combine(AppStorage.DirectoryPath, "preferences.json");

    private static string ProtectPassword(string password)
    {
        if (string.IsNullOrEmpty(password)) return "";
        var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(password), null, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(encrypted);
    }

    private static string UnprotectPassword(string protectedPassword)
    {
        if (string.IsNullOrWhiteSpace(protectedPassword)) return "";
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(protectedPassword), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch { return ""; }
    }

    private static TimeSpan ParseClock(string value, string fallback) =>
        TimeSpan.TryParseExact(value, "hh\\:mm", System.Globalization.CultureInfo.InvariantCulture, out var time)
            ? time : TimeSpan.ParseExact(fallback, "hh\\:mm", System.Globalization.CultureInfo.InvariantCulture);

    private static List<string> NormalizeReportTimes(IEnumerable<string>? times)
    {
        var valid = (times ?? new[] { "09:00", "12:00", "15:00", "18:00" }).Where(t => TimeSpan.TryParseExact(t, "hh\\:mm", null, out _))
            .Distinct(StringComparer.Ordinal).OrderBy(t => t).ToList();
        return valid;
    }

    private void RefreshReportTimesList()
    {
        _reportTimesList.Items.Clear();
        foreach (var time in _reportTimes.OrderBy(t => t)) _reportTimesList.Items.Add(time);
    }

    private void AddReportTime()
    {
        var time = _reportTimePicker.Value.ToString("HH:mm");
        if (!_reportTimes.Contains(time, StringComparer.Ordinal)) _reportTimes.Add(time);
        RefreshReportTimesList();
    }

    private void RemoveReportTime()
    {
        if (_reportTimesList.SelectedItem is not string time) return;
        _reportTimes.Remove(time);
        RefreshReportTimesList();
    }

    private async void CheckReportSchedule()
    {
        if (_scheduleTickRunning || IsDisposed || Disposing) return;
        _scheduleTickRunning = true;
        try
        {
            var now = DateTime.Now;
            await CheckNightlyUpdateAsync(now);
            if (_updateInProgress || IsDisposed || Disposing) return;
            await TrySendDailyEmailAsync(now);
            if (IsDisposed || Disposing) return;
            await TrySendMonthlyEmailAsync(now);
            if (IsDisposed || Disposing) return;
            await TrySyncGoogleSheetsAsync();
            if (IsDisposed || Disposing) return;
            var monthKey = now.ToString("yyyy-MM");
            if (now.Day == DateTime.DaysInMonth(now.Year, now.Month)
                && now.TimeOfDay >= new TimeSpan(23, 55, 0)
                && _lastMonthlyOpened != monthKey)
            {
                var monthlyPath = _monitor.GetMonthlyReportPath(now);
                if (File.Exists(monthlyPath))
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo(monthlyPath) { UseShellExecute = true });
                        _lastMonthlyOpened = monthKey;
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(this, ex.Message,
                            AppText.Pick("Ամսական հաշվետվությունը բացել չհաջողվեց", "Failed to open monthly report"),
                            MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                }
                else
                {
                    _lastMonthlyOpened = monthKey;
                    ShowWindow();
                    MessageBox.Show(this,
                        AppText.Pick(
                            "Այս ամսվա Job History CSV-ն դեռ չի ներմուծվել, ուստի ամսական հաշվետվությունը դատարկ է։",
                            "No Job History CSV has been imported for this month yet, so the monthly report is empty."),
                        AppText.Pick("Ամսական հաշվետվություն", "Monthly report"),
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                return;
            }
            var minuteKey = now.ToString("yyyy-MM-dd HH:mm");
            if (_lastReportShownMinute == minuteKey || !_reportTimes.Contains(now.ToString("HH:mm"), StringComparer.Ordinal)) return;
            _lastReportShownMinute = minuteKey;
            ShowWindow();
        }
        finally
        {
            _scheduleTickRunning = false;
        }
    }

    private void CopyGoogleSheetsScript()
    {
        try
        {
            var script = GoogleSheetsSyncClient.LoadEmbeddedScript();
            Clipboard.SetText(script);
            MessageBox.Show(this,
                AppText.Pick(
                    "Apps Script կոդը պատճենվեց clipboard-ում։\n\n1. Google Sheets-ում բացեք Extensions → Apps Script\n2. Տեղադրեք կոդը Code.gs-ում և պահպանեք\n3. Project Settings → Script properties-ում ավելացրեք SYNC_SECRET\n4. Deploy → New deployment → Web app (Execute as: Me, Access: Anyone)\n5. Հղումն ու SYNC_SECRET-ը տեղադրեք այստեղ և սեղմեք «Սինխրոնացնել հիմա»։",
                    "Apps Script code copied to clipboard.\n\n1. In Google Sheets, open Extensions -> Apps Script\n2. Paste into Code.gs and Save\n3. In Project Settings -> Script properties, add SYNC_SECRET\n4. Deploy -> New deployment -> Web app (Execute as: Me, Access: Anyone)\n5. Paste the Web app URL and SYNC_SECRET here and click Sync now."),
                AppText.Pick("Apps Script պատճենվեց", "Apps Script copied"),
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, AppText.Pick("Սխալ", "Error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task SyncGoogleSheetsNowAsync()
    {
        try { PersistPreferences(); }
        catch (Exception ex)
        {
            _status.Text = AppText.Pick($"Կարգավորումները չպահպանվեցին՝ {ex.Message}", $"Settings could not be saved: {ex.Message}");
            return;
        }
        await RunGoogleSheetsSyncAsync(force: true, showDialogs: true);
    }

    private async Task TrySyncGoogleSheetsAsync()
    {
        if (!_sheetsSyncEnabled.Checked || _sheetsSyncInProgress || !_sheetsDirty) return;
        if (DateTime.UtcNow < _nextSheetsSyncUtc) return;
        if (string.IsNullOrWhiteSpace(_sheetsWebAppUrl.Text) || string.IsNullOrWhiteSpace(_sheetsSecret.Text)) return;
        await RunGoogleSheetsSyncAsync(force: false, showDialogs: false);
    }

    private async Task RunGoogleSheetsSyncAsync(bool force, bool showDialogs)
    {
        if (_sheetsSyncInProgress) return;
        _sheetsSyncInProgress = true;
        _syncSheetsButton.Enabled = false;
        try
        {
            var daily = _monitor.GetAllDailyReportEntries();
            var monthly = _monitor.GetMonthlyReportItems();
            var printers = _monitor.GetPrinters()
                .Select(p =>
                {
                    _printerConnectionStates.TryGetValue(p.Id, out var conn);
                    return new GoogleSheetsSyncClient.PrinterPayload(
                        p.Name,
                        p.Address,
                        p.QueueMatch,
                        p.HasWebConfigPassword,
                        conn?.IsOnline,
                        conn?.Format() ?? AppText.Pick("Չի ստուգվել", "Not checked"));
                })
                .ToList();

            var fingerprint = GoogleSheetsSyncClient.ComputeFingerprint(daily, monthly, printers);
            if (!force && string.Equals(fingerprint, _lastSheetsFingerprint, StringComparison.Ordinal))
            {
                _sheetsDirty = false;
                _nextSheetsSyncUtc = DateTime.UtcNow + TimeSpan.FromSeconds(60);
                return;
            }

            _sheetsSyncStatus.Text = AppText.Pick("Սինխրոնացնում եմ Google Sheets-ի հետ…", "Syncing with Google Sheets…");
            _sheetsSyncStatus.ForeColor = Color.DarkGoldenrod;

            var appVersion = FileVersionInfo.GetVersionInfo(Application.ExecutablePath).FileVersion ?? "1.0";
            var result = await GoogleSheetsSyncClient.PushAsync(
                _sheetsWebAppUrl.Text.Trim(),
                _sheetsSecret.Text.Trim(),
                appVersion,
                daily,
                monthly,
                printers,
                _lifetimeCts.Token);
            if (IsDisposed || Disposing) return;

            if (result.Success)
            {
                _lastSheetsFingerprint = fingerprint;
                _sheetsDirty = false;
                _nextSheetsSyncUtc = DateTime.UtcNow + TimeSpan.FromSeconds(60);
                _sheetsSyncStatus.Text = $"{result.Message} ({DateTime.Now:HH:mm:ss})";
                _sheetsSyncStatus.ForeColor = Color.ForestGreen;
                _status.Text = result.Message;
                if (showDialogs)
                    MessageBox.Show(this, result.Message, AppText.Pick("Google Sheets թարմացվեց", "Google Sheets synced"),
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else
            {
                _nextSheetsSyncUtc = DateTime.UtcNow + TimeSpan.FromMinutes(5);
                _sheetsSyncStatus.Text = result.Message;
                _sheetsSyncStatus.ForeColor = Color.Firebrick;
                if (showDialogs)
                    MessageBox.Show(this, result.Message, AppText.Pick("Google Sheets սխալ", "Google Sheets error"),
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing)
            {
                _nextSheetsSyncUtc = DateTime.UtcNow + TimeSpan.FromMinutes(5);
                var message = AppText.Pick($"Google Sheets կապի սխալ՝ {ex.Message}", $"Google Sheets sync error: {ex.Message}");
                _sheetsSyncStatus.Text = message;
                _sheetsSyncStatus.ForeColor = Color.Firebrick;
                if (showDialogs)
                    MessageBox.Show(this, message, AppText.Pick("Google Sheets սխալ", "Google Sheets error"),
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        finally
        {
            _sheetsSyncInProgress = false;
            if (!IsDisposed && !Disposing) _syncSheetsButton.Enabled = true;
        }
    }

    private async Task CheckNightlyUpdateAsync(DateTime now)
    {
        await CheckForUpdatesAsync(now, manual: false);
    }

    private async Task CheckForUpdatesNowAsync()
    {
        if (string.IsNullOrWhiteSpace(_updateUrl.Text))
        {
            _status.Text = AppText.Pick("Մուտքագրեք GitHub ռեպոյի հղումը։", "Enter the GitHub repository URL first.");
            return;
        }

        try { PersistPreferences(); }
        catch (Exception ex)
        {
            _status.Text = AppText.Pick($"Կարգավորումները չպահպանվեցին՝ {ex.Message}", $"Settings could not be saved: {ex.Message}");
            return;
        }

        await CheckForUpdatesAsync(DateTime.Now, manual: true);
    }

    private async Task CheckForUpdatesAsync(DateTime now, bool manual)
    {
        var day = now.ToString("yyyy-MM-dd");
        var utcNow = DateTime.UtcNow;
        var updateUrl = _updateUrl.Text.Trim();
        var updateToken = _updateToken.Text.Trim();
        if (_updateInProgress || string.IsNullOrWhiteSpace(updateUrl)
            || (!manual && utcNow < _nextAutoUpdateCheckUtc)) return;

        _updateInProgress = true;
        _checkUpdateButton.Enabled = false;
        var stagedFile = Path.Combine(AppStorage.DirectoryPath, "printer-monitor-update.exe");
        var partFile = stagedFile + ".part";
        try
        {
            _status.Text = AppText.Pick("Ստուգում եմ ծրագրի թարմացումը…", "Checking for application updates…");
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true }) { Timeout = TimeSpan.FromMinutes(3) };
            var agentVersion = FileVersionInfo.GetVersionInfo(Application.ExecutablePath).FileVersion ?? "1.0";
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"EpsonAM5000Monitor/{agentVersion}");

            if (!TryParseGitHubRepository(updateUrl, out var owner, out var repo))
                throw new InvalidDataException(AppText.Pick(
                    "Մուտքագրեք վավեր HTTPS GitHub ռեպոյի հղում (օր.՝ https://github.com/RoyalArm001/softprint)։",
                    "Enter a valid HTTPS GitHub repository URL (e.g. https://github.com/RoyalArm001/softprint)."));
            var update = await GetGitHubUpdateAsync(client, owner, repo, updateToken, _lifetimeCts.Token);

            var utcCompleted = DateTime.UtcNow;
            if (!update.IsNewer)
            {
                _lastUpdateCheckDate = day;
                _lastUpdateCheckUtc = utcCompleted.ToString("O");
                _nextAutoUpdateCheckUtc = utcCompleted + AutoUpdateInterval;
                SaveUpdateCheckState(day, _lastUpdateCheckUtc);
                _status.Text = update.PublishedVersion.Equals(update.InstalledVersion)
                    ? AppText.Pick(
                        $"Նոր տարբերակ չկա։ Ընթացիկ տարբերակ՝ {update.InstalledVersion}։",
                        $"No newer release found. Current version: {update.InstalledVersion}.")
                    : AppText.Pick(
                        $"Թարմացումը բաց թողնվեց․ հասանելի է ավելի հին տարբերակ ({update.PublishedVersion}), տեղադրված է՝ {update.InstalledVersion}։",
                        $"Update skipped: remote has older version {update.PublishedVersion}; installed version is {update.InstalledVersion}.");
                try { if (File.Exists(partFile)) File.Delete(partFile); } catch { }
                try { if (File.Exists(stagedFile)) File.Delete(stagedFile); } catch { }
                return;
            }

            using var response = await GetGitHubDownloadResponseAsync(
                client, update.DownloadUrl, updateToken, update.UseGitHubAssetAuth, _lifetimeCts.Token);
            response.EnsureSuccessStatusCode();
            if (response.RequestMessage?.RequestUri is { } finalUri && !string.Equals(finalUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(AppText.Pick("Թարմացման հղումը պետք է օգտագործի HTTPS։", "Update URL must use HTTPS."));

            await using (var target = File.Create(partFile))
                await response.Content.CopyToAsync(target, _lifetimeCts.Token);
            if (!await IsValidPeExecutableAsync(partFile, _lifetimeCts.Token))
                throw new InvalidDataException(AppText.Pick(
                    "Ներբեռնված ֆայլը վավեր EXE չէ կամ վնասված է։ Ստուգեք թարմացման աղբյուրը։",
                    "The downloaded file is not a valid EXE or is corrupted. Check the update source."));
            File.Move(partFile, stagedFile, overwrite: true);

            var runningFile = Application.ExecutablePath;
            byte[] downloadedHash;
            await using (var downloadedStream = File.OpenRead(stagedFile))
                downloadedHash = await SHA256.HashDataAsync(downloadedStream, _lifetimeCts.Token);
            if (!CryptographicOperations.FixedTimeEquals(downloadedHash, update.ExpectedHash))
                throw new InvalidDataException(AppText.Pick(
                    "Ներբեռնված EXE ֆայլը չի համընկնում version.json-ի SHA-256 հեշի հետ։",
                    "The downloaded EXE does not match the SHA-256 value in version.json."));
            byte[] runningHash;
            await using (var runningStream = new FileStream(runningFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                runningHash = await SHA256.HashDataAsync(runningStream, _lifetimeCts.Token);

            if (IsDisposed || Disposing) return;
            _lastUpdateCheckDate = day;
            _lastUpdateCheckUtc = DateTime.UtcNow.ToString("O");
            _nextAutoUpdateCheckUtc = DateTime.UtcNow + AutoUpdateInterval;
            SaveUpdateCheckState(day, _lastUpdateCheckUtc);
            if (CryptographicOperations.FixedTimeEquals(downloadedHash, runningHash))
            {
                _status.Text = AppText.Pick("Նոր տարբերակ չկա․ տեղադրված ծրագիրն արդեն նույնն է։", "No new version found; the installed app already matches the download.");
                File.Delete(stagedFile);
                return;
            }

            var installedVersionText = FileVersionInfo.GetVersionInfo(runningFile).FileVersion;
            var downloadedVersionText = FileVersionInfo.GetVersionInfo(stagedFile).FileVersion;
            if (!Version.TryParse(installedVersionText, out var rawInstalledVersion)
                || !Version.TryParse(downloadedVersionText, out var rawDownloadedVersion))
            {
                _status.Text = AppText.Pick(
                    "Թարմացումը մերժվեց․ EXE ֆայլի տարբերակի տվյալները կարդալ չհաջողվեց։",
                    "Update rejected: could not read the EXE version metadata.");
                File.Delete(stagedFile);
                return;
            }

            var installedVersion = NormalizeVersion(rawInstalledVersion);
            var downloadedVersion = NormalizeVersion(rawDownloadedVersion);
            if (!downloadedVersion.Equals(update.PublishedVersion))
                throw new InvalidDataException(AppText.Pick(
                    "EXE ֆայլի File Version-ը չի համընկնում version.json-ի հետ։",
                    "The EXE's File Version does not match version.json."));

            var versionOrder = downloadedVersion.CompareTo(installedVersion);
            if (versionOrder <= 0)
            {
                _status.Text = versionOrder == 0
                    ? AppText.Pick(
                        $"Տարբեր ֆայլ է գտնվել, բայց տարբերակը նույնն է ({downloadedVersion})։ Թարմացնելուց առաջ բարձրացրեք File Version-ը։",
                        $"A different file was found, but its version is still {downloadedVersion}. Increase File Version before updating.")
                    : AppText.Pick(
                        $"Թարմացումը մերժվեց․ ներբեռնված տարբերակը ({downloadedVersion}) ավելի հին է, քան տեղադրվածը ({installedVersion})։",
                        $"Update rejected: downloaded version {downloadedVersion} is older than installed version {installedVersion}.");
                File.Delete(stagedFile);
                return;
            }

            static string PsQuote(string path) => "'" + path.Replace("'", "''") + "'";
            var script = $"$target={PsQuote(runningFile)};$download={PsQuote(stagedFile)};$waitId={Environment.ProcessId}; try {{ $p=Get-Process -Id $waitId -ErrorAction SilentlyContinue; if($p){{$p.WaitForExit()}} }} catch {{}}; $temp=$target+'.new'; $bak=$target+'.bak'; for($i=0;$i -lt 40;$i++){{ try {{ Copy-Item -LiteralPath $download -Destination $temp -Force -ErrorAction Stop; if(Test-Path -LiteralPath $target){{ Copy-Item -LiteralPath $target -Destination $bak -Force -ErrorAction Stop }}; Move-Item -LiteralPath $temp -Destination $target -Force -ErrorAction Stop; $started=Start-Process -FilePath $target -PassThru -ErrorAction Stop; Remove-Item -LiteralPath $download,$bak -Force -ErrorAction SilentlyContinue; exit 0 }} catch {{ if((Test-Path -LiteralPath $bak) -and -not (Test-Path -LiteralPath $target)){{ Move-Item -LiteralPath $bak -Destination $target -Force -ErrorAction SilentlyContinue }}; Start-Sleep -Milliseconds 750 }} }}";
            if (_startHidden)
                script = script.Replace("$started=Start-Process -FilePath $target -PassThru -ErrorAction Stop;",
                    "$started=Start-Process -FilePath $target -ArgumentList '--background' -PassThru -ErrorAction Stop;",
                    StringComparison.Ordinal);
            var encodedScript = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -WindowStyle Hidden -EncodedCommand {encodedScript}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
            _status.Text = AppText.Pick("Թարմացումը ներբեռնված է․ վերագործարկում եմ ծրագիրը…", "Update downloaded; restarting the application…");
            ExitApplication();
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            try { if (File.Exists(partFile)) File.Delete(partFile); } catch { }
            try { if (File.Exists(stagedFile)) File.Delete(stagedFile); } catch { }
        }
        catch (Exception ex)
        {
            if (!manual)
                _nextAutoUpdateCheckUtc = DateTime.UtcNow + AutoUpdateRetryInterval;
            if (!IsDisposed && !Disposing)
                _status.Text = AppText.Pick($"Թարմացումը չհաջողվեց․ {ex.Message}", $"Update failed: {ex.Message}");
            try { if (File.Exists(partFile)) File.Delete(partFile); } catch { }
            try { if (File.Exists(stagedFile)) File.Delete(stagedFile); } catch { }
        }
        finally
        {
            _updateInProgress = false;
            if (!IsDisposed && !Disposing) _checkUpdateButton.Enabled = true;
        }
    }

    private static async Task<bool> IsValidPeExecutableAsync(string path, CancellationToken token)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length < 65536) return false;
        await using var stream = File.OpenRead(path);
        var dosHeader = new byte[64];
        if (await stream.ReadAsync(dosHeader, token) != 64) return false;
        if (dosHeader[0] != (byte)'M' || dosHeader[1] != (byte)'Z') return false;
        var peOffset = BitConverter.ToInt32(dosHeader, 60);
        if (peOffset < 64 || peOffset + 4 > info.Length) return false;
        stream.Seek(peOffset, SeekOrigin.Begin);
        var peSig = new byte[4];
        if (await stream.ReadAsync(peSig, token) != 4) return false;
        return peSig[0] == (byte)'P' && peSig[1] == (byte)'E' && peSig[2] == 0 && peSig[3] == 0;
    }

    private static bool IsGoogleDriveUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Host.EndsWith("drive.google.com", StringComparison.OrdinalIgnoreCase);

    private static bool TryParseGitHubRepository(string value, out string owner, out string repo)
    {
        owner = "";
        repo = "";
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
            return false;

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2) return false;
        var candidateOwner = segments[0];
        var candidateRepo = segments[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase)
            ? segments[1][..^4]
            : segments[1];
        if (!IsSafeGitHubSegment(candidateOwner) || !IsSafeGitHubSegment(candidateRepo))
            return false;

        owner = candidateOwner;
        repo = candidateRepo;
        return true;
    }

    private static bool IsSafeGitHubSegment(string value) =>
        !string.IsNullOrWhiteSpace(value)
        && value is not "." and not ".."
        && System.Text.RegularExpressions.Regex.IsMatch(value, "\\A[A-Za-z0-9._-]+\\z");

    private static Version NormalizeVersion(Version version) =>
        new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));

    private static async Task<UpdateInfo> GetGitHubUpdateAsync(
        HttpClient client, string owner, string repo, string token, CancellationToken cancellationToken)
    {
        var installedVersion = GetInstalledVersion();
        string manifestText;
        string exeUrl;
        bool useAssetAuth;

        if (string.IsNullOrWhiteSpace(token))
        {
            var baseDownload = $"https://github.com/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/releases/latest/download";
            using var manifestResponse = await client.GetAsync($"{baseDownload}/version.json", HttpCompletionOption.ResponseContentRead, cancellationToken);
            EnsureTrustedGitHubResponse(manifestResponse);
            if (manifestResponse.StatusCode == HttpStatusCode.NotFound)
                throw new InvalidDataException(AppText.Pick(
                    "GitHub Release-ը կամ version.json-ը չգտնվեց։ Եթե ռեպոն private է, մուտքագրեք read-only GitHub Token։",
                    "GitHub Release or version.json was not found. If the repository is private, enter a read-only GitHub Token."));
            manifestResponse.EnsureSuccessStatusCode();
            manifestText = await manifestResponse.Content.ReadAsStringAsync(cancellationToken);
            exeUrl = $"{baseDownload}/EpsonAM5000Monitor.exe";
            useAssetAuth = false;
        }
        else
        {
            var releaseApiUrl = $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/releases/latest";
            using var releaseRequest = new HttpRequestMessage(HttpMethod.Get, releaseApiUrl);
            releaseRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            releaseRequest.Headers.Accept.ParseAdd("application/vnd.github+json");
            releaseRequest.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
            using var releaseResponse = await client.SendAsync(releaseRequest, HttpCompletionOption.ResponseContentRead, cancellationToken);
            EnsureTrustedGitHubResponse(releaseResponse);
            if (releaseResponse.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new InvalidDataException(AppText.Pick(
                    "GitHub Token-ը մերժվեց կամ չունի Contents: Read իրավունք։",
                    "GitHub Token was rejected or lacks Contents: Read access."));
            if (releaseResponse.StatusCode == HttpStatusCode.NotFound)
                throw new InvalidDataException(AppText.Pick(
                    "Հրապարակված GitHub Release չգտնվեց կամ token-ը հասանելիություն չունի այս ռեպոյին։",
                    "No published GitHub Release was found, or the token cannot access this repository."));
            releaseResponse.EnsureSuccessStatusCode();

            var releaseJson = await releaseResponse.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(releaseJson);
            if (!doc.RootElement.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException(AppText.Pick(
                    "GitHub Release-ը չի պարունակում ֆայլեր (assets)։",
                    "GitHub Release does not contain any assets."));

            var manifestAssetUrl = FindGitHubAssetUrl(assets, "version.json")
                ?? throw new InvalidDataException(AppText.Pick(
                    "Վերջին GitHub Release-ում բեռնեք version.json ֆայլը։",
                    "Upload version.json to the latest GitHub Release."));
            exeUrl = FindGitHubAssetUrl(assets, "EpsonAM5000Monitor.exe")
                ?? throw new InvalidDataException(AppText.Pick(
                    "Վերջին GitHub Release-ում բեռնեք EpsonAM5000Monitor.exe ֆայլը։",
                    "Upload EpsonAM5000Monitor.exe to the latest GitHub Release."));

            using var manifestResponse = await GetGitHubDownloadResponseAsync(client, manifestAssetUrl, token, useAssetAuth: true, cancellationToken);
            manifestResponse.EnsureSuccessStatusCode();
            manifestText = await manifestResponse.Content.ReadAsStringAsync(cancellationToken);
            useAssetAuth = true;
        }

        var (expectedHash, publishedVersion) = ParseAndValidateManifest(manifestText);
        return new UpdateInfo(
            publishedVersion.CompareTo(installedVersion) > 0 ? exeUrl : "",
            expectedHash,
            publishedVersion,
            installedVersion,
            UseGitHubAssetAuth: useAssetAuth);
    }

    private static string? FindGitHubAssetUrl(JsonElement assets, string fileName)
    {
        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.TryGetProperty("name", out var nameProp)
                && string.Equals(nameProp.GetString(), fileName, StringComparison.OrdinalIgnoreCase)
                && asset.TryGetProperty("url", out var urlProp))
            {
                var rawUrl = urlProp.GetString();
                if (Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)
                    && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                    && IsTrustedGitHubHost(uri.Host))
                    return uri.AbsoluteUri;
            }
        }
        return null;
    }

    private static async Task<HttpResponseMessage> GetGitHubDownloadResponseAsync(
        HttpClient client, string downloadUrl, string token, bool useAssetAuth, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !IsTrustedGitHubHost(uri.Host))
            throw new InvalidDataException(AppText.Pick(
                "GitHub ներբեռնման հղումը HTTPS չէ կամ վստահելի GitHub դոմենից չէ։",
                "GitHub download link did not use HTTPS from GitHub."));

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.ParseAdd("application/octet-stream");
        if (useAssetAuth && !string.IsNullOrWhiteSpace(token))
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        try
        {
            EnsureTrustedGitHubResponse(response);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static void EnsureTrustedGitHubResponse(HttpResponseMessage response)
    {
        if (response.RequestMessage?.RequestUri is not { } finalUri
            || !string.Equals(finalUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !IsTrustedGitHubHost(finalUri.Host))
            throw new InvalidDataException(AppText.Pick(
                "GitHub պատասխանը HTTPS չէ կամ վստահելի GitHub դոմենից չէ։",
                "The GitHub response did not use HTTPS from GitHub."));
    }

    private static bool IsTrustedGitHubHost(string host) =>
        string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase)
        || string.Equals(host, "api.github.com", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase)
        || string.Equals(host, "githubusercontent.com", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);

    private static Version GetInstalledVersion()
    {
        var installedVersionText = FileVersionInfo.GetVersionInfo(Application.ExecutablePath).FileVersion;
        if (!Version.TryParse(installedVersionText, out var installedVersion))
            throw new InvalidDataException(AppText.Pick(
                "Տեղադրված ծրագրի տարբերակի տվյալները կարդալ չհաջողվեց։",
                "Could not read the installed application's version metadata."));
        return NormalizeVersion(installedVersion);
    }

    private static (byte[] ExpectedHash, Version PublishedVersion) ParseAndValidateManifest(string manifestText)
    {
        var manifest = JsonSerializer.Deserialize<UpdateManifest>(manifestText.TrimStart('\uFEFF'),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException(AppText.Pick(
                "Թարմացման version.json ֆայլը դատարկ է կամ վնասված։",
                "The update manifest is empty or invalid."));

        if (manifest.SchemaVersion != 1
            || !string.Equals(manifest.Product, "EpsonAM5000Monitor", StringComparison.Ordinal)
            || !string.Equals(manifest.FileName, "EpsonAM5000Monitor.exe", StringComparison.OrdinalIgnoreCase)
            || !System.Text.RegularExpressions.Regex.IsMatch(manifest.Sha256 ?? "", "\\A[0-9a-fA-F]{64}\\z"))
            throw new InvalidDataException(AppText.Pick(
                "version.json-ը պետք է պարունակի schemaVersion 1, product EpsonAM5000Monitor, fileName EpsonAM5000Monitor.exe և SHA-256 հեշ։",
                "version.json must contain schemaVersion 1, product EpsonAM5000Monitor, fileName EpsonAM5000Monitor.exe, and a SHA-256 hash."));
        if (!Version.TryParse(manifest.Version, out var publishedVersion))
            throw new InvalidDataException(AppText.Pick(
                "version.json-ում տարբերակի համարը սխալ է։",
                "version.json contains an invalid version number."));

        return (Convert.FromHexString(manifest.Sha256!), NormalizeVersion(publishedVersion));
    }

    private async Task TrySendDailyEmailAsync(DateTime now)
    {
        if (!_emailEnabled.Checked || _emailSending) return;
        DateTime reportDate;
        if (DateTime.TryParseExact(_lastEmailReportDate, "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var lastSentDate))
        {
            var latestDueDate = now.Date.AddDays(now.TimeOfDay < _emailSendTime.Value.TimeOfDay ? -2 : -1);
            reportDate = lastSentDate.Date.AddDays(1);
            if (reportDate > latestDueDate) return;
        }
        else
        {
            if (now.TimeOfDay < _emailSendTime.Value.TimeOfDay) return;
            reportDate = now.Date.AddDays(-1);
        }

        var reportKey = reportDate.ToString("yyyy-MM-dd");
        if (now - _lastEmailAttemptAt < TimeSpan.FromMinutes(10)) return;
        _lastEmailAttemptAt = now;

        if (string.IsNullOrWhiteSpace(_smtpHost.Text) || string.IsNullOrWhiteSpace(_smtpUser.Text)
            || string.IsNullOrWhiteSpace(_smtpPassword.Text) || string.IsNullOrWhiteSpace(_emailRecipient.Text))
        {
            _status.Text = AppText.Pick(
                "Օրական էլ․ փոստը միացված է, բայց SMTP մուտքի կամ ստացողի տվյալները լրացված չեն։",
                "Daily email is enabled, but SMTP login or recipient details are incomplete.");
            return;
        }

        if (!await VerifyEmailLoginAsync(showResult: false))
        {
            _lastEmailAttemptAt = DateTime.Now;
            return;
        }

        _emailSending = true;
        var attachmentPath = Path.Combine(Path.GetTempPath(), $"printer-report-{reportKey}.csv");
        try
        {
            _monitor.ExportReport(reportDate, reportDate, attachmentPath);
            var appPassword = NormalizeAppPassword(_smtpPassword.Text);
            using var message = new MailMessage
            {
                From = new MailAddress(_smtpUser.Text.Trim()),
                Subject = AppText.Pick($"Տպիչների օրական հաշվետվություն — {reportKey}", $"Printer daily report — {reportKey}"),
                Body = AppText.Pick(
                    $"Ամսաթիվ՝ {reportKey}\nՕրվա տպումների և սկանավորումների հաշվետվությունը կցված է CSV ֆայլով։",
                    $"Date: {reportKey}\nThe daily print and scan report is attached as a CSV file.")
            };
            message.To.Add(new MailAddress(_emailRecipient.Text.Trim()));
            message.Attachments.Add(new Attachment(attachmentPath));
            using var client = new SmtpClient(_smtpHost.Text.Trim(), (int)_smtpPort.Value)
            {
                EnableSsl = true,
                Credentials = new NetworkCredential(_smtpUser.Text.Trim(), appPassword),
                DeliveryMethod = SmtpDeliveryMethod.Network,
                Timeout = 30000
            };
            await client.SendMailAsync(message, _lifetimeCts.Token);
            if (IsDisposed || Disposing) return;
            _lastEmailReportDate = reportKey;
            SaveEmailSentDate(reportKey);
            try
            {
                var archivePath = AppStorage.ArchiveSentReport(attachmentPath, reportDate);
                _status.Text = AppText.Pick(
                    $"Օրվա հաշվետվությունն ուղարկվել և պահպանվել է՝ {archivePath}",
                    $"Daily report sent and archived to: {archivePath}");
            }
            catch (Exception archiveError)
            {
                _status.Text = AppText.Pick(
                    $"Հաշվետվությունն ուղարկվել է, բայց ֆայլում պահել չհաջողվեց՝ {archiveError.Message}",
                    $"Daily report was sent, but could not be archived: {archiveError.Message}");
            }
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing)
                _status.Text = AppText.Pick(
                    $"Օրական նամակը չուղարկվեց․ {ex.Message}։ Կրկին կփորձեմ 10 րոպեից։",
                    $"Daily email failed: {ex.Message}. Will retry in 10 minutes.");
        }
        finally
        {
            _emailSending = false;
            try { if (File.Exists(attachmentPath)) File.Delete(attachmentPath); } catch { }
        }
    }

    private sealed record PrinterConnectionState(bool IsOnline, string Kind, long LatencyMs = 0)
    {
        public string Format() => Kind switch
        {
            "online" => AppText.Pick($"Օնլայն · {LatencyMs} մվ", $"Online · {LatencyMs} ms"),
            "invalid" => AppText.Pick("Օֆլայն · սխալ հասցե", "Offline · invalid address"),
            "timeout" => AppText.Pick("Օֆլայն · ժամանակը լրացավ", "Offline · timeout"),
            "refused" => AppText.Pick("Օֆլայն · կապը մերժվեց", "Offline · refused"),
            _ => AppText.Pick("Օֆլայն", "Offline")
        };
    }

    private sealed record UpdateInfo(
        string DownloadUrl,
        byte[] ExpectedHash,
        Version PublishedVersion,
        Version InstalledVersion,
        bool UseGitHubAssetAuth)
    {
        public bool IsNewer => PublishedVersion.CompareTo(InstalledVersion) > 0;
    }

    private sealed class UpdateManifest
    {
        public int SchemaVersion { get; set; }
        public string Product { get; set; } = "";
        public string Version { get; set; } = "";
        public string FileName { get; set; } = "";
        public string? Sha256 { get; set; }
    }

    private sealed class AppPreferences
    {
        public string Language { get; set; } = "Հայերեն";
        public int PollMinutes { get; set; } = 1;
        public List<string> ReportTimes { get; set; } = ["09:00", "12:00", "15:00", "18:00"];
        public bool EmailEnabled { get; set; }
        public string SmtpHost { get; set; } = "smtp.gmail.com";
        public int SmtpPort { get; set; } = 587;
        public string SmtpUser { get; set; } = "";
        public string ProtectedPassword { get; set; } = "";
        public string EmailRecipient { get; set; } = "";
        public string EmailSendTime { get; set; } = "09:00";
        public string LastEmailReportDate { get; set; } = "";
        public string LastEmailMonthlyReport { get; set; } = "";
        public string UpdateUrl { get; set; } = "";
        public string ProtectedUpdateToken { get; set; } = "";
        public bool SheetsSyncEnabled { get; set; }
        public string SheetsWebAppUrl { get; set; } = "";
        public string ProtectedSheetsSecret { get; set; } = "";
        public string LastUpdateCheckDate { get; set; } = "";
        public string LastUpdateCheckUtc { get; set; } = "";
    }

    private T BindText<T>(T control, string armenian, string english) where T : Control
    {
        _languageBindings.Add(() => control.Text = AppText.Pick(armenian, english));
        return control;
    }

    private void BindPlaceholder(TextBox box, string armenian, string english) =>
        _languageBindings.Add(() => box.PlaceholderText = AppText.Pick(armenian, english));

    private void BindColumn(DataGridViewColumn column, string armenian, string english) =>
        _languageBindings.Add(() => column.HeaderText = AppText.Pick(armenian, english));

    private void BindMenuItem(ToolStripItem item, string armenian, string english) =>
        _languageBindings.Add(() => item.Text = AppText.Pick(armenian, english));

    private void UpdateSavePrinterButtonText() =>
        _savePrinter.Text = _editingPrinterId is null
            ? AppText.Pick("Ավելացնել տպիչը", "Add printer")
            : AppText.Pick("Պահպանել փոփոխությունները", "Save changes");

    private void ApplyLanguage(bool persist = true)
    {
        var en = _language.SelectedIndex == 1;
        AppText.SetLanguage(en);
        foreach (var apply in _languageBindings) apply();
        RefreshDailyReport();
        RefreshMonthlyReport();
        if (_printerGrid.Columns.Count > 0) DisplayPrinters(_monitor.GetPrinters());
        if (_monitorStarted) _monitor.RepublishStatus();
        if (persist) SaveLanguagePreference(en ? "English" : "Հայերեն");
    }

    private static void SaveLanguagePreference(string language)
    {
        try
        {
            lock (_preferencesLock)
            {
                var settings = LoadPreferences();
                settings.Language = language;
                WritePreferencesAtomic(settings);
            }
        }
        catch { }
    }

    private static void SaveEmailSentDate(string reportKey)
    {
        try
        {
            lock (_preferencesLock)
            {
                var settings = LoadPreferences();
                settings.LastEmailReportDate = reportKey;
                WritePreferencesAtomic(settings);
            }
        }
        catch { }
    }

    private static void SaveMonthlyEmailSent(string monthKey)
    {
        try
        {
            lock (_preferencesLock)
            {
                var settings = LoadPreferences();
                settings.LastEmailMonthlyReport = monthKey;
                WritePreferencesAtomic(settings);
            }
        }
        catch { }
    }

    private static void SaveUpdateCheckState(string day, string utcTimestamp)
    {
        try
        {
            lock (_preferencesLock)
            {
                var settings = LoadPreferences();
                settings.LastUpdateCheckDate = day;
                settings.LastUpdateCheckUtc = utcTimestamp;
                WritePreferencesAtomic(settings);
            }
        }
        catch { }
    }

    private static void ConfigureGrid(DataGridView grid)
    {
        grid.ReadOnly = true;
        grid.AllowUserToAddRows = false;
        grid.AllowUserToDeleteRows = false;
        grid.AllowUserToResizeRows = false;
        grid.RowHeadersVisible = false;
        grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        grid.BackgroundColor = SystemColors.Window;
        grid.BorderStyle = BorderStyle.None;
        grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        grid.GridColor = Color.FromArgb(224, 230, 237);
        grid.ColumnHeadersHeight = 38;
        grid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(35, 84, 135);
        grid.ColumnHeadersDefaultCellStyle.ForeColor = Color.White;
        grid.ColumnHeadersDefaultCellStyle.Font = new Font("Segoe UI", 9, FontStyle.Bold);
        grid.EnableHeadersVisualStyles = false;
        grid.DefaultCellStyle.Font = new Font("Segoe UI", 9);
        grid.DefaultCellStyle.Padding = new Padding(4, 2, 4, 2);
        grid.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(239, 244, 249);
        grid.RowTemplate.Height = 32;
    }

    private static Control CreateUsageLegend(Point location, int width)
    {
        var legend = new FlowLayoutPanel
        {
            Location = location,
            Size = new Size(width, 28),
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.Transparent,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        foreach (var (text, threshold) in new[] { ("0–50", 0), ("51–99", 51), ("100–149", 100), ("150+", 150) })
        {
            var color = UsageColor(threshold);
            legend.Controls.Add(new Label
            {
                Text = text,
                Size = new Size(88, 24),
                TextAlign = ContentAlignment.MiddleCenter,
                BackColor = color,
                ForeColor = Color.FromArgb(55, 55, 55),
                BorderStyle = BorderStyle.FixedSingle,
                Margin = new Padding(2, 0, 4, 0)
            });
        }
        return legend;
    }

    private static Color UsageColor(int pages) => pages switch
    {
        < 51 => Color.FromArgb(220, 242, 223),
        < 100 => Color.FromArgb(255, 244, 204),
        < 150 => Color.FromArgb(252, 228, 214),
        _ => Color.FromArgb(244, 204, 204)
    };

    private static void ApplyUsageColor(DataGridViewCell cell, int pages)
    {
        var color = UsageColor(Math.Max(0, pages));
        cell.Style.BackColor = color;
        cell.Style.SelectionBackColor = color;
        cell.Style.ForeColor = Color.FromArgb(55, 55, 55);
        cell.Style.SelectionForeColor = Color.FromArgb(55, 55, 55);
    }

    private static void ApplyVisualTheme(Control root)
    {
        foreach (Control control in root.Controls)
        {
            if (control is Button button)
            {
                button.FlatStyle = FlatStyle.Flat;
                button.FlatAppearance.BorderColor = Color.FromArgb(198, 210, 224);
                button.BackColor = Color.White;
                button.ForeColor = Color.FromArgb(35, 60, 86);
                button.Cursor = Cursors.Hand;
                button.Height = Math.Max(button.Height, 34);
            }
            else if (control is TextBox || control is NumericUpDown || control is DateTimePicker || control is ComboBox)
            {
                control.Font = new Font("Segoe UI", 9);
                control.BackColor = Color.White;
            }
            ApplyVisualTheme(control);
        }
    }

    private void RefreshMonthlyReport()
    {
        if (_refreshingMonthly || _reportGrid.Columns.Count == 0) return;
        _refreshingMonthly = true;
        try
        {
        var items = _monitor.GetMonthlyReportItems();
        var previousYear = _reportYear.SelectedItem?.ToString();
        var previousMonth = _reportMonth.SelectedItem?.ToString();
        var years = items.Select(i => i.Month[..4]).Distinct().OrderByDescending(y => y).ToList();
        if (years.Count == 0) years.Add(DateTime.Today.ToString("yyyy"));
        _reportYear.Items.Clear();
        _reportYear.Items.AddRange(years.Cast<object>().ToArray());
        _reportYear.SelectedItem = previousYear is not null && years.Contains(previousYear) ? previousYear : years[0];
        var year = _reportYear.SelectedItem?.ToString() ?? DateTime.Today.ToString("yyyy");
        var months = items.Where(i => i.Month.StartsWith(year, StringComparison.Ordinal)).Select(i => i.Month).Distinct().OrderBy(m => m).ToList();
        if (months.Count == 0) months.Add(DateTime.Today.ToString("yyyy-MM"));
        var monthLabels = months.Select(m => $"{m} — {AppText.MonthName(int.Parse(m[5..]))}").ToList();
        _reportMonth.Items.Clear();
        _reportMonth.Items.AddRange(monthLabels.Cast<object>().ToArray());
        var previousPrefix = previousMonth?.Split(' ')[0];
        var selectedMonth = string.IsNullOrEmpty(previousPrefix)
            ? null
            : monthLabels.FirstOrDefault(m => m.StartsWith(previousPrefix, StringComparison.Ordinal));
        _reportMonth.SelectedItem = selectedMonth ?? monthLabels[^1];
        var monthKey = _reportMonth.SelectedItem?.ToString()?[..7] ?? DateTime.Today.ToString("yyyy-MM");
        var selectedRows = items.Where(i => i.Month == monthKey)
            .OrderByDescending(i => i.PrintedPages)
            .ThenByDescending(i => i.ScannedPages)
            .ThenBy(i => i.User, StringComparer.OrdinalIgnoreCase)
            .ToList();
        _reportGrid.Rows.Clear();
        foreach (var row in selectedRows)
        {
            var index = _reportGrid.Rows.Add(row.Printer, AppText.DisplayUser(row.User), AppText.DisplayActivity(row.Activity), row.Jobs, row.PrintedPages, row.ScannedPages, row.PrintedPages + row.ScannedPages);
            ApplyUsageColor(_reportGrid.Rows[index].Cells[4], row.PrintedPages);
            ApplyUsageColor(_reportGrid.Rows[index].Cells[5], row.ScannedPages);
            ApplyUsageColor(_reportGrid.Rows[index].Cells[6], row.PrintedPages + row.ScannedPages);
        }
        var printed = selectedRows.Sum(r => r.PrintedPages);
        var scanned = selectedRows.Sum(r => r.ScannedPages);
        _monthlyTotals.Text = AppText.MonthlyTotals(int.Parse(monthKey[..4]), int.Parse(monthKey[5..]), printed, scanned);
        }
        finally { _refreshingMonthly = false; }
    }

    private async Task RefreshNowFromUiAsync()
    {
        if (IsDisposed || Disposing || _manualRefreshPending) return;
        _manualRefreshPending = true;
        _refreshDailyButton.Enabled = false;
        _refreshMonthlyButton.Enabled = false;
        _status.Text = AppText.Pick("Կապվում եմ տպիչի հետ և ստուգում հաշվիչները…", "Connecting to the printer and reading counters…");
        try
        {
            var result = await _monitor.RefreshNowAsync(_lifetimeCts.Token);
            if (IsDisposed || Disposing) return;
            RefreshDailyReport();
            RefreshMonthlyReport();
            _status.Text = AppText.FormatStatusSummary(result.Successful, result.Total, result.CheckedAt, result.Issues);
        }
        catch (TimeoutException)
        {
            if (!IsDisposed && !Disposing)
                _status.Text = AppText.Pick("Տպիչի ստուգումը չավարտվեց 3 րոպեում։ Ստուգեք կապը և կրկին փորձեք։", "The printer check did not finish within 3 minutes. Check the connection and try again.");
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing)
                _status.Text = AppText.Pick($"Թարմացումը չհաջողվեց․ {ex.Message}", $"Refresh failed: {ex.Message}");
        }
        finally
        {
            _manualRefreshPending = false;
            if (!IsDisposed && !Disposing)
            {
                _refreshDailyButton.Enabled = true;
                _refreshMonthlyButton.Enabled = true;
            }
        }
    }

    private void RefreshDailyReport()
    {
        if (_dailyGrid.Columns.Count == 0) return;
        var rows = _monitor.GetDailyReportItems(_dailyDate.Value.Date);
        var availableDates = _monitor.GetReportDatesWithData().ToHashSet(StringComparer.Ordinal);
        if (rows.Count > 0)
            availableDates.Add(_dailyDate.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        _dailyDate.SetAvailableDates(availableDates);
        _dailyGrid.Rows.Clear();
        foreach (var row in rows)
        {
            var index = _dailyGrid.Rows.Add(row.Printer, AppText.DisplayUser(row.User), row.PrintedPages, row.ScannedPages, row.TotalPages);
            ApplyUsageColor(_dailyGrid.Rows[index].Cells[2], row.PrintedPages);
            ApplyUsageColor(_dailyGrid.Rows[index].Cells[3], row.ScannedPages);
            ApplyUsageColor(_dailyGrid.Rows[index].Cells[4], row.TotalPages);
        }
        if (rows.Count == 0)
            _dailyGrid.Rows.Add("", AppText.Pick("Այս օրվա հաշվետվություն դեռ չկա", "No report data for this day yet"), "", "", "");
        var printed = rows.Sum(r => r.PrintedPages);
        var scanned = rows.Sum(r => r.ScannedPages);
        _dailyTotals.Text = AppText.DailyTotals(_dailyDate.Value, printed, scanned);
    }

    private void DisplayPrinters(IReadOnlyList<MonitorService.PrinterConfig> printers)
    {
        _printerGrid.Rows.Clear();
        foreach (var printer in printers)
        {
            var state = _printerConnectionStates.TryGetValue(printer.Id, out var currentState)
                ? currentState
                : null;
            var status = state?.Format() ?? AppText.Pick("Ստուգում եմ…", "Checking…");
            var webLoginText = printer.HasWebConfigPassword
                ? AppText.Pick("Միացված է", "Configured")
                : AppText.Pick("Չկա", "Not set");
            var index = _printerGrid.Rows.Add(printer.Id, printer.Name, printer.Address, printer.QueueMatch, webLoginText, status);
            ApplyPrinterConnectionStyle(_printerGrid.Rows[index].Cells["connection"], state);
        }
        if (_editingPrinterId is not null)
            foreach (DataGridViewRow row in _printerGrid.Rows)
                if (Equals(row.Cells["id"].Value, _editingPrinterId)) row.Selected = true;
    }

    private async Task RefreshPrinterConnectionStatusesAsync()
    {
        if (_printerProbeRunning || IsDisposed || Disposing) return;

        IReadOnlyList<MonitorService.PrinterConfig> printers;
        try { printers = _monitor.GetPrinters(); }
        catch { return; }
        if (printers.Count == 0) return;

        _printerProbeRunning = true;
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _printerProbeCts = probeCts;
        try
        {
            var results = await Task.WhenAll(printers.Select(async printer =>
                (printer.Id, State: await ProbePrinterConnectionAsync(printer.Address, probeCts.Token))));
            if (probeCts.IsCancellationRequested || IsDisposed || Disposing) return;

            foreach (var (id, state) in results)
            {
                _printerConnectionStates[id] = state;
                foreach (DataGridViewRow row in _printerGrid.Rows)
                {
                    if (!string.Equals(Convert.ToString(row.Cells["id"].Value), id, StringComparison.OrdinalIgnoreCase)) continue;
                    row.Cells["connection"].Value = state.Format();
                    ApplyPrinterConnectionStyle(row.Cells["connection"], state);
                    break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Debug.WriteLine($"Printer connection monitor failed: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_printerProbeCts, probeCts)) _printerProbeCts = null;
            _printerProbeRunning = false;
        }
    }

    private static async Task<PrinterConnectionState> ProbePrinterConnectionAsync(string address, CancellationToken cancellationToken)
    {
        var normalized = address.Contains("://", StringComparison.Ordinal) ? address : "https://" + address;
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
            return new PrinterConnectionState(false, "invalid");

        var port = uri.IsDefaultPort
            ? (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ? 80 : 443)
            : uri.Port;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));
        using var client = new TcpClient();
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await client.ConnectAsync(uri.Host, port, timeoutCts.Token);
            stopwatch.Stop();
            return new PrinterConnectionState(true, "online", stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new PrinterConnectionState(false, "timeout");
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
        {
            return new PrinterConnectionState(false, "refused");
        }
        catch (SocketException)
        {
            return new PrinterConnectionState(false, "offline");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return new PrinterConnectionState(false, "offline");
        }
    }

    private static void ApplyPrinterConnectionStyle(DataGridViewCell cell, PrinterConnectionState? state)
    {
        cell.Style.ForeColor = state is null
            ? Color.DimGray
            : state.IsOnline
                ? Color.FromArgb(27, 125, 74)
                : Color.Firebrick;
    }

    private void StopPrinterConnectionChecks()
    {
        _printerConnectionTimer.Stop();
        try { _printerProbeCts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private async Task SavePrinterAsync()
    {
        try
        {
            string? targetPrinterId;
            var hasNewPassword = !string.IsNullOrWhiteSpace(_printerWebPassword.Text);
            if (_editingPrinterId is null)
            {
                _monitor.AddPrinter(_printerName.Text, _printerAddress.Text, _queueMatch.Text,
                    _printerWebUser.Text, _printerWebPassword.Text);
                targetPrinterId = _monitor.GetPrinters().LastOrDefault()?.Id;
                MessageBox.Show(this,
                    AppText.Pick("Տպիչն ավելացված է։ Կապի և հաշվիչների ստուգումը սկսվում է անմիջապես։", "Printer added. Connection and counter checks are starting now."),
                    AppText.Pick("Պատրաստ է", "Done"),
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else
            {
                targetPrinterId = _editingPrinterId;
                _monitor.UpdatePrinter(_editingPrinterId, _printerName.Text, _printerAddress.Text, _queueMatch.Text,
                    _printerWebUser.Text, _printerWebPassword.Text);
                MessageBox.Show(this,
                    AppText.Pick("Տպիչի տվյալները պահպանված են։", "Printer details have been saved."),
                    AppText.Pick("Պատրաստ է", "Done"),
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            CancelPrinterEdit();
            if (hasNewPassword && !string.IsNullOrWhiteSpace(targetPrinterId))
                await SyncSelectedPrinterJobHistoryAsync(targetPrinterId);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message,
                _editingPrinterId is null
                    ? AppText.Pick("Տպիչը չավելացվեց", "Printer was not added")
                    : AppText.Pick("Տպիչը չպահպանվեց", "Printer was not saved"),
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private async Task SyncSelectedPrinterJobHistoryAsync(string? explicitPrinterId)
    {
        var printerId = explicitPrinterId;
        if (string.IsNullOrWhiteSpace(printerId))
        {
            if (_printerGrid.SelectedRows.Count > 0)
                printerId = Convert.ToString(_printerGrid.SelectedRows[0].Cells["id"].Value);
            else
                printerId = _monitor.GetPrinters().FirstOrDefault()?.Id;
        }
        if (string.IsNullOrWhiteSpace(printerId)) return;

        _syncJobHistoryButton.Enabled = false;
        _status.Text = AppText.Pick("Կարդում եմ օգտվողների անունները տպիչի Web Config-ից…", "Reading user names from printer Web Config…");
        try
        {
            var result = await _monitor.SyncWebConfigJobHistoryNowAsync(printerId, _lifetimeCts.Token);
            if (IsDisposed || Disposing) return;
            RefreshDailyReport();
            RefreshMonthlyReport();
            MessageBox.Show(this, result.Message,
                result.Success ? AppText.Pick("Անունները կարդացվեցին", "User names loaded") : AppText.Pick("Web Config սինխրոնացում", "Web Config sync"),
                MessageBoxButtons.OK, result.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing)
                MessageBox.Show(this, ex.Message, AppText.Pick("Սխալ", "Error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            if (!IsDisposed && !Disposing)
                _syncJobHistoryButton.Enabled = _printerGrid.SelectedRows.Count > 0 || _monitor.GetPrinters().Count > 0;
        }
    }

    private void BeginEditPrinter()
    {
        if (_printerGrid.SelectedRows.Count == 0) return;
        var id = Convert.ToString(_printerGrid.SelectedRows[0].Cells["id"].Value);
        var printer = _monitor.GetPrinters().FirstOrDefault(p => p.Id == id);
        if (printer is null) return;
        _editingPrinterId = printer.Id;
        _printerName.Text = printer.Name;
        _printerAddress.Text = printer.Address;
        _queueMatch.Text = printer.QueueMatch;
        _printerWebUser.Text = printer.WebConfigUsername;
        _printerWebPassword.Clear();
        UpdateSavePrinterButtonText();
        _cancelEdit.Visible = true;
        _printerName.Focus();
    }

    private void CancelPrinterEdit()
    {
        _editingPrinterId = null;
        _printerName.Clear();
        _printerAddress.Clear();
        _queueMatch.Clear();
        _printerWebUser.Clear();
        _printerWebPassword.Clear();
        UpdateSavePrinterButtonText();
        _cancelEdit.Visible = false;
    }

    private void ExportReport()
    {
        if (_dateFrom.Value.Date > _dateTo.Value.Date)
        {
            MessageBox.Show(this,
                AppText.Pick("Սկզբի ամսաթիվը չի կարող ուշ լինել ավարտի ամսաթվից։", "The start date cannot be later than the end date."),
                AppText.Pick("Ստուգեք ամսաթվերը", "Check dates"),
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        using var dialog = new SaveFileDialog
        {
            Filter = AppText.Pick("CSV ֆայլ (*.csv)|*.csv", "CSV file (*.csv)|*.csv"),
            FileName = $"printer-report-{_dateFrom.Value:yyyyMMdd}-{_dateTo.Value:yyyyMMdd}.csv",
            DefaultExt = "csv",
            AddExtension = true
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            _monitor.ExportReport(_dateFrom.Value, _dateTo.Value, dialog.FileName);
            MessageBox.Show(this,
                AppText.Pick("Հաշվետվությունն արտահանված է։", "The report has been exported."),
                AppText.Pick("Արտահանումն ավարտվեց", "Export complete"),
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                AppText.Pick($"Չհաջողվեց արտահանել հաշվետվությունը։\n{ex.Message}", $"Failed to export report.\n{ex.Message}"),
                AppText.Pick("Սխալ", "Error"),
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private bool TryGetSelectedReportMonth(out DateTime month)
    {
        month = default;
        var selectedYear = _reportYear.SelectedItem?.ToString();
        var selectedMonth = _reportMonth.SelectedItem?.ToString();
        if (selectedYear is null || selectedMonth is null || selectedMonth.Length < 7
            || !System.DateTime.TryParseExact(selectedMonth[..7], "yyyy-MM",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out month)
            || !selectedMonth.StartsWith(selectedYear, StringComparison.Ordinal))
        {
            MessageBox.Show(this,
                AppText.Pick("Ընտրեք տարին և ամիսը։", "Select a year and month first."),
                AppText.Pick("Հաշվետվության ժամանակահատված", "Report period"),
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return false;
        }
        return true;
    }

    private void ExportSelectedMonth()
    {
        if (!TryGetSelectedReportMonth(out var month)) return;
        try
        {
            var monthKey = month.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
            var rows = _monitor.GetMonthlyReportItems().Where(item => item.Month == monthKey).ToList();
            if (rows.Count == 0)
            {
                MessageBox.Show(this,
                    AppText.Pick("Ընտրված ամսվա համար հաշվետվության տվյալներ չկան։", "There is no report data for the selected month."),
                    AppText.Pick("Տվյալներ չկան", "No data"),
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var sourcePath = _monitor.GetMonthlyReportPath(month);
            using var dialog = new SaveFileDialog
            {
                Filter = AppText.Pick("CSV ֆայլ (*.csv)|*.csv", "CSV file (*.csv)|*.csv"),
                FileName = $"printer-monthly-report-{monthKey}.csv",
                DefaultExt = "csv",
                AddExtension = true
            };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            File.Copy(sourcePath, dialog.FileName, overwrite: true);
            MessageBox.Show(this,
                AppText.Pick($"{monthKey} ամսվա հաշվետվությունն արտահանվեց։", $"The {monthKey} monthly report was exported."),
                AppText.Pick("Արտահանումը ավարտվեց", "Export complete"),
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                AppText.Pick($"Չհաջողվեց արտահանել հաշվետվությունը։\n{ex.Message}", $"Failed to export the report.\n{ex.Message}"),
                AppText.Pick("Սխալ", "Error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task TrySendMonthlyEmailAsync(DateTime now)
    {
        if (!_emailEnabled.Checked || _emailSending) return;
        var currentMonthStart = new DateTime(now.Year, now.Month, 1);
        var previousMonth = currentMonthStart.AddMonths(-1);
        var previousMonthKey = previousMonth.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);

        if (now.Day == 1 && now.TimeOfDay < _emailSendTime.Value.TimeOfDay) return;
        if (string.Equals(_lastEmailMonthlyReport, previousMonthKey, StringComparison.Ordinal)) return;

        // Avoid resending a completed month that was already archived before this feature was added.
        if (string.IsNullOrWhiteSpace(_lastEmailMonthlyReport))
        {
            var archivedPath = Path.Combine(
                AppStorage.DirectoryPath,
                "SentReports",
                previousMonth.ToString("yyyy"),
                previousMonth.ToString("MM"),
                $"printer-monthly-report-{previousMonthKey}.csv");
            if (File.Exists(archivedPath))
            {
                _lastEmailMonthlyReport = previousMonthKey;
                SaveMonthlyEmailSent(previousMonthKey);
                return;
            }
        }

        if (now - _lastMonthlyEmailAttemptAt < TimeSpan.FromMinutes(10)) return;
        _lastMonthlyEmailAttemptAt = now;

        if (string.IsNullOrWhiteSpace(_smtpHost.Text) || string.IsNullOrWhiteSpace(_smtpUser.Text)
            || string.IsNullOrWhiteSpace(_smtpPassword.Text) || string.IsNullOrWhiteSpace(_emailRecipient.Text))
        {
            _status.Text = AppText.Pick(
                "Ամսական էլ․ փոստի ուղարկման համար լրացրեք SMTP մուտքի և ստացողի տվյալները։",
                "Complete SMTP login and recipient details to send the monthly report email.");
            return;
        }

        if (!await VerifyEmailLoginAsync(showResult: false))
        {
            _lastMonthlyEmailAttemptAt = DateTime.Now;
            return;
        }

        await SendMonthlyReportEmailCoreAsync(previousMonth, showDialogs: false);
    }

    private async Task SendSelectedMonthEmailAsync()
    {
        if (_emailSending)
        {
            MessageBox.Show(this,
                AppText.Pick("Նամակ արդեն ուղարկվում է։ Սպասեք ավարտին։", "An email is already being sent. Please wait."),
                AppText.Pick("Սպասեք", "Please wait"), MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (!TryGetSelectedReportMonth(out var month)) return;

        if (string.IsNullOrWhiteSpace(_smtpHost.Text) || string.IsNullOrWhiteSpace(_smtpUser.Text)
            || string.IsNullOrWhiteSpace(_smtpPassword.Text) || string.IsNullOrWhiteSpace(_emailRecipient.Text))
        {
            MessageBox.Show(this,
                AppText.Pick("Լրացրեք էլ․ փոստի SMTP տվյալները և ստացողի հասցեն Կարգավորումներ բաժնում։", "Enter the SMTP settings and recipient address in Settings first."),
                AppText.Pick("Լրացրեք էլ․ փոստի տվյալները", "Email settings required"),
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        await SendMonthlyReportEmailCoreAsync(month, showDialogs: true);
    }

    private async Task SendMonthlyReportEmailCoreAsync(DateTime month, bool showDialogs)
    {
        if (_emailSending) return;
        _emailSending = true;
        string? attachmentPath = null;
        var monthKey = month.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            if (showDialogs)
            {
                if (!_emailLoginVerified && !await VerifyEmailLoginAsync(showResult: true)) return;
                PersistPreferences();
            }

            var rows = _monitor.GetMonthlyReportItems().Where(item => item.Month == monthKey).ToList();
            if (rows.Count == 0)
            {
                if (showDialogs)
                {
                    MessageBox.Show(this,
                        AppText.Pick("Ընտրված ամսվա համար հաշվետվության տվյալներ չկան։", "There is no report data for the selected month."),
                        AppText.Pick("Տվյալներ չկան", "No data"),
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                else
                {
                    _lastEmailMonthlyReport = monthKey;
                    SaveMonthlyEmailSent(monthKey);
                }
                return;
            }

            var sourcePath = _monitor.GetMonthlyReportPath(month);
            attachmentPath = Path.Combine(Path.GetTempPath(), $"printer-monthly-report-{monthKey}-{Guid.NewGuid():N}.csv");
            File.Copy(sourcePath, attachmentPath, overwrite: true);
            var monthName = $"{AppText.MonthName(month.Month)} {month.Year}";
            var printedPages = rows.Sum(row => row.PrintedPages);
            var scannedPages = rows.Sum(row => row.ScannedPages);
            var appPassword = NormalizeAppPassword(_smtpPassword.Text);
            using var message = new MailMessage
            {
                From = new MailAddress(_smtpUser.Text.Trim()),
                Subject = AppText.Pick($"Տպիչի ամսական հաշվետվություն — {monthKey}", $"Printer monthly report — {monthKey}"),
                Body = AppText.Pick(
                    $"Ամիս՝ {monthName}\nՏպված էջեր՝ {printedPages}\nՍկանավորված էջեր՝ {scannedPages}\nԱմբողջական հաշվետվությունը կցված է CSV ֆայլով։",
                    $"Month: {monthName}\nPrinted pages: {printedPages}\nScanned pages: {scannedPages}\nThe full report is attached as a CSV file.")
            };
            message.To.Add(new MailAddress(_emailRecipient.Text.Trim()));
            message.Attachments.Add(new Attachment(attachmentPath) { Name = $"printer-monthly-report-{monthKey}.csv" });
            using var client = new SmtpClient(_smtpHost.Text.Trim(), (int)_smtpPort.Value)
            {
                EnableSsl = true,
                Credentials = new NetworkCredential(_smtpUser.Text.Trim(), appPassword),
                DeliveryMethod = SmtpDeliveryMethod.Network,
                Timeout = 30000
            };
            await client.SendMailAsync(message, _lifetimeCts.Token);
            if (IsDisposed || Disposing) return;

            var currentMonthStart = new DateTime(DateTime.Now.Year, DateTime.Now.Month, 1);
            if (new DateTime(month.Year, month.Month, 1) < currentMonthStart
                && string.CompareOrdinal(monthKey, _lastEmailMonthlyReport) >= 0)
            {
                _lastEmailMonthlyReport = monthKey;
                SaveMonthlyEmailSent(monthKey);
            }

            try
            {
                var archivePath = AppStorage.ArchiveSentMonthlyReport(attachmentPath, month);
                _status.Text = AppText.Pick($"{monthKey} ամսվա հաշվետվությունն ուղարկվեց և պահպանվեց՝ {archivePath}",
                    $"Monthly report {monthKey} sent and archived to: {archivePath}");
            }
            catch (Exception archiveError)
            {
                _status.Text = AppText.Pick($"Նամակն ուղարկվեց, բայց արխիվացնել չհաջողվեց․ {archiveError.Message}",
                    $"Email sent, but the report could not be archived: {archiveError.Message}");
            }

            if (showDialogs)
                MessageBox.Show(this,
                    AppText.Pick($"{monthKey} ամսվա հաշվետվությունն ուղարկվեց {_emailRecipient.Text.Trim()} հասցեին։",
                        $"The {monthKey} report was sent to {_emailRecipient.Text.Trim()}."),
                    AppText.Pick("Նամակն ուղարկվեց", "Email sent"), MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing)
            {
                if (showDialogs)
                    MessageBox.Show(this,
                        AppText.Pick($"Հաշվետվությունը չուղարկվեց։\n{DescribeEmailError(ex)}", $"The report could not be sent.\n{DescribeEmailError(ex)}"),
                        AppText.Pick("Էլ․ փոստի սխալ", "Email error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
                else
                    _status.Text = AppText.Pick(
                        $"Ամսական նամակը չուղարկվեց ({monthKey})․ {ex.Message}։ Կրկին կփորձեմ 10 րոպեից։",
                        $"Monthly email failed ({monthKey}): {ex.Message}. Will retry in 10 minutes.");
            }
        }
        finally
        {
            _emailSending = false;
            try { if (attachmentPath is not null && File.Exists(attachmentPath)) File.Delete(attachmentPath); } catch { }
        }
    }

    private void OpenMonthlyReports()
    {
        try
        {
            var items = _monitor.GetMonthlyReportItems();
            using var window = new Form
            {
                Text = AppText.Pick("Ամսական հաշվետվություններ", "Monthly reports"), Icon = _appIcon, StartPosition = FormStartPosition.CenterParent,
                Size = new Size(1050, 650), MinimumSize = new Size(800, 450), Font = new Font("Segoe UI", 9),
                BackColor = Color.FromArgb(246, 248, 251)
            };
            var grid = new DataGridView { Dock = DockStyle.Fill, Margin = new Padding(12) };
            ConfigureGrid(grid);
            grid.ColumnHeadersHeight = 40;
            grid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(35, 84, 135);
            grid.ColumnHeadersDefaultCellStyle.ForeColor = Color.White;
            grid.ColumnHeadersDefaultCellStyle.Font = new Font("Segoe UI", 9, FontStyle.Bold);
            grid.EnableHeadersVisualStyles = false;
            grid.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(239, 244, 249);
            grid.Columns.Add("month", AppText.Pick("Ամիս", "Month"));
            grid.Columns.Add("printer", AppText.Pick("Տպիչ", "Printer"));
            grid.Columns.Add("user", AppText.Pick("Օգտվող", "User"));
            grid.Columns.Add("activity", AppText.Pick("Գործողություն", "Activity"));
            grid.Columns.Add("jobs", AppText.Pick("Աշխատանքներ", "Jobs"));
            grid.Columns.Add("successful", AppText.Pick("Հաջողված", "Successful"));
            grid.Columns.Add("canceled", AppText.Pick("Չեղարկված", "Canceled"));
            grid.Columns.Add("printed", AppText.Pick("Տպած էջեր", "Printed pages"));
            grid.Columns.Add("scanned", AppText.Pick("Սկանավորված էջեր", "Scanned pages"));
            foreach (var item in items)
            {
                var index = grid.Rows.Add(item.Month, item.Printer, AppText.DisplayUser(item.User), AppText.DisplayActivity(item.Activity), item.Jobs, item.Successful, item.Canceled, item.PrintedPages, item.ScannedPages);
                ApplyUsageColor(grid.Rows[index].Cells[7], item.PrintedPages);
                ApplyUsageColor(grid.Rows[index].Cells[8], item.ScannedPages);
            }
            var footer = new Button { Text = AppText.Pick("Բացել CSV-ների թղթապանակը", "Open CSV folder"), Dock = DockStyle.Bottom, Height = 40 };
            footer.Click += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo(_monitor.MonthlyReportDirectory) { UseShellExecute = true }); }
                catch (Exception ex) { MessageBox.Show(window, ex.Message, AppText.Pick("Սխալ", "Error"), MessageBoxButtons.OK, MessageBoxIcon.Error); }
            };
            window.Controls.Add(grid);
            window.Controls.Add(footer);
            window.ShowDialog(this);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message,
                AppText.Pick("Ամսական հաշվետվությունը բացել չհաջողվեց", "Failed to open monthly report"),
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void OpenMonthlyFolder()
    {
        try { Process.Start(new ProcessStartInfo(_monitor.MonthlyReportDirectory) { UseShellExecute = true }); }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message,
                AppText.Pick("Հաշվետվությունների պանակը բացել չհաջողվեց", "Failed to open the reports folder"),
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static bool IsStartupEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(RunValue) is string;
    }

    private static bool SetStartup(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            if (key is null) return false;
            if (enabled) key.SetValue(RunValue, $"\"{Application.ExecutablePath}\" --background");
            else key.DeleteValue(RunValue, throwOnMissingValue: false);
            return true;
        }
        catch { return false; }
    }

    private void ShowWindow()
    {
        ShowInTaskbar = true;
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
    }

    private void ConfirmStopAndExit()
    {
        var answer = MessageBox.Show(this,
            AppText.Pick(
                "Կանգնեցնե՞լ տպիչների մոնիտորի սերվիսը և փակել ծրագիրը։",
                "Stop the printer monitor service and exit the application?"),
            AppText.Pick("Փակել ծրագիրը", "Exit application"),
            MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        if (answer == DialogResult.Yes) ExitApplication();
    }

    private void ConfirmStopAndSelfDelete()
    {
        var confirm = MessageBox.Show(this,
            AppText.Pick(
                "Վստա՞հ եք, որ ցանկանում եք կանգնեցնել սերվիսը և ամբողջությամբ ինքնաջնջել ծրագիրը համակարգչից։",
                "Are you sure you want to stop the service and completely uninstall/self-delete the application from this computer?"),
            AppText.Pick("Կանգնեցնել և ինքնաջնջել", "Stop & Self-delete"),
            MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (confirm != DialogResult.Yes) return;

        var dataChoice = MessageBox.Show(this,
            AppText.Pick(
                "Ջնջե՞լ նաև հաշվետվությունների և կարգավորումների C:\\Mota-Printer տվյալների պանակը։\n\n• Այո — ջնջել ծրագիրը և բոլոր տվյալները\n• Ոչ — ջնջել միայն ծրագիրը և պահպանել հաշվետվությունները",
                "Also delete the C:\\Mota-Printer reports and settings folder?\n\n• Yes — delete the app and all stored data\n• No — delete only the app and keep the reports"),
            AppText.Pick("Տվյալների պահպանում", "Stored data"),
            MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (dataChoice == DialogResult.Cancel) return;

        try
        {
            AppInstaller.StartUninstallAndSelfDelete(Application.ExecutablePath, deleteDataDirectory: dataChoice == DialogResult.Yes);
            ExitApplication();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                AppText.Pick($"Ինքնաջնջումը սկսել չհաջողվեց։\n{ex.Message}", $"Could not start uninstall.\n{ex.Message}"),
                AppText.Pick("Սխալ", "Error"),
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ExitApplication()
    {
        _allowExit = true;
        _showReportTimer.Stop();
        try { _lifetimeCts.Cancel(); } catch (ObjectDisposedException) { }
        _monitor.Dispose();
        _tray.Visible = false;
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_allowExit && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            _tray.ShowBalloonTip(1500,
                AppText.Pick("Տպիչների հաշվետվություն", "Printer Monitor"),
                AppText.Pick("Ծրագիրը շարունակում է աշխատել ֆոնում։ Փակելու համար բացեք Կարգավորումները։", "The application continues running in the background. Open Settings to stop or exit."),
                ToolTipIcon.Info);
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _lifetimeCts.Cancel(); } catch (ObjectDisposedException) { }
            StopPrinterConnectionChecks();
            _showWindowWait?.Unregister(null);
            _showWindowWait = null;
            _stopAppWait?.Unregister(null);
            _stopAppWait = null;
            _monitor.Dispose();
            _tray.Dispose();
            _appIcon.Dispose();
            _showReportTimer.Dispose();
            _printerConnectionTimer.Dispose();
            _lifetimeCts.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal static class PrintLogSetup
{
    private const string LogName = "Microsoft-Windows-PrintService/Operational";

    public static string CheckAvailability()
    {
        try
        {
            using (var config = new System.Diagnostics.Eventing.Reader.EventLogConfiguration(LogName))
                if (config.IsEnabled) return "";
            return AppText.Pick(
                "Windows-ի տպման մատյանն անջատված է, ուստի որոշ տպումներ կարող են ցուցադրվել որպես անհայտ։ Ծրագիրը շարունակում է աշխատել առանց ադմին հաստատման։",
                "Windows print logging is disabled, so some jobs may appear as unknown. The app continues without administrator approval.");
        }
        catch (Exception ex)
        {
            return AppText.Pick(
                $"Տպման մատյանը հասանելի չէ ({ex.Message})։",
                $"Print logging is unavailable ({ex.Message}).");
        }
    }
}
