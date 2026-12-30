namespace EpsonAM5000Monitor;

internal sealed class PrinterDiscoveryDialog : Form
{
    private readonly IReadOnlyList<MonitorService.PrinterConfig> _existingPrinters;
    private readonly TextBox _subnetsBox = new();
    private readonly TextBox _communityBox = new();
    private readonly Button _scanButton = new();
    private readonly Button _selectNewButton = new();
    private readonly Button _addSelectedButton = new();
    private readonly Label _statusLabel = new();
    private readonly DataGridView _grid = new();
    private readonly List<PrinterDiscoveryService.DiscoveredPrinter> _discovered = [];
    private CancellationTokenSource? _scanCts;

    public List<PrinterDiscoveryService.DiscoveredPrinter> SelectedPrinters { get; } = [];

    public PrinterDiscoveryDialog(IReadOnlyList<MonitorService.PrinterConfig> existingPrinters)
    {
        _existingPrinters = existingPrinters;
        SuspendLayout();
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);
        Text = AppText.Pick("Հայտնաբերել ընկերության տպիչները", "Discover company printers");
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.Sizable;
        BackColor = Color.FromArgb(246, 248, 251);
        Font = new Font("Segoe UI", 9.5f);

        var workArea = Screen.FromPoint(Cursor.Position).WorkingArea;
        ClientSize = new Size(
            Math.Min(LogicalToDeviceUnits(980), workArea.Width - LogicalToDeviceUnits(60)),
            Math.Min(LogicalToDeviceUnits(600), workArea.Height - LogicalToDeviceUnits(60)));
        MinimumSize = new Size(LogicalToDeviceUnits(700), LogicalToDeviceUnits(420));

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            Padding = new Padding(14)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var topBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 8),
            BackColor = Color.Transparent
        };
        topBar.Controls.Add(new Label { Text = AppText.Pick("Ցանց(եր) (/24)՝", "Subnet(s) (/24):"), AutoSize = true, Margin = new Padding(0, 7, 6, 4) });
        _subnetsBox.Width = 220;
        _subnetsBox.Text = string.Join(", ", PrinterDiscoveryService.GetLocalSubnets().Select(s => $"{s}.0/24"));
        _subnetsBox.Margin = new Padding(0, 3, 14, 4);
        topBar.Controls.Add(_subnetsBox);

        topBar.Controls.Add(new Label { Text = "SNMP:", AutoSize = true, Margin = new Padding(0, 7, 6, 4) });
        _communityBox.Width = 100;
        _communityBox.Text = "public";
        _communityBox.Margin = new Padding(0, 3, 14, 4);
        topBar.Controls.Add(_communityBox);

        StyleBtn(_scanButton, AppText.Pick("Սկանավորել հիմա", "Scan now"), 145);
        _scanButton.Click += async (_, _) => await RunScanAsync();
        topBar.Controls.Add(_scanButton);

        StyleBtn(_selectNewButton, AppText.Pick("Նշել բոլոր նորերը", "Select all new"), 145);
        _selectNewButton.Enabled = false;
        _selectNewButton.Click += (_, _) =>
        {
            foreach (DataGridViewRow row in _grid.Rows)
            {
                if (row.Tag is PrinterDiscoveryService.DiscoveredPrinter p && !p.AlreadyAdded)
                    row.Cells["selected"].Value = true;
            }
            UpdateAddButtonState();
        };
        topBar.Controls.Add(_selectNewButton);

        _statusLabel.AutoSize = true;
        _statusLabel.Dock = DockStyle.Fill;
        _statusLabel.Margin = new Padding(0, 0, 0, 8);
        _statusLabel.ForeColor = Color.FromArgb(65, 76, 91);
        _statusLabel.Text = AppText.Pick(
            "Գտնում է տեղական ցանցի (IPP/SNMP/9100) և Windows-ում տեղադրված բոլոր տպիչները։ Կարող եք ավելացնել մի քանի ցանց՝ ստորակետով (օր.՝ 192.168.1.0/24, 192.168.2.0/24)։",
            "Finds all network printers (IPP/SNMP/9100) and installed Windows printers. Enter multiple subnets separated by commas (e.g. 192.168.1.0/24, 192.168.2.0/24).");

        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.AllowUserToResizeRows = false;
        _grid.RowHeadersVisible = false;
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.BackgroundColor = Color.White;
        _grid.BorderStyle = BorderStyle.FixedSingle;
        _grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        _grid.GridColor = Color.FromArgb(224, 230, 237);
        _grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
        _grid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(35, 84, 135);
        _grid.ColumnHeadersDefaultCellStyle.ForeColor = Color.White;
        _grid.ColumnHeadersDefaultCellStyle.Font = new Font("Segoe UI", 9, FontStyle.Bold);
        _grid.ColumnHeadersDefaultCellStyle.Padding = new Padding(6, 7, 6, 7);
        _grid.EnableHeadersVisualStyles = false;
        _grid.DefaultCellStyle.Padding = new Padding(6, 5, 6, 5);
        _grid.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(239, 244, 249);
        _grid.Dock = DockStyle.Fill;

        var checkCol = new DataGridViewCheckBoxColumn { Name = "selected", HeaderText = "", FillWeight = 22 };
        _grid.Columns.Add(checkCol);
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "name", HeaderText = AppText.Pick("Անուն / Մոդել", "Name / Model"), ReadOnly = true, FillWeight = 110 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "address", HeaderText = AppText.Pick("Հասցե", "Address"), ReadOnly = true, FillWeight = 85 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "type", HeaderText = AppText.Pick("Տեսակ", "Type"), ReadOnly = true, FillWeight = 95 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "queue", HeaderText = AppText.Pick("Windows հերթ", "Windows queue"), ReadOnly = true, FillWeight = 85 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "details", HeaderText = AppText.Pick("Մանրամասներ", "Details"), ReadOnly = true, FillWeight = 115 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "state", HeaderText = AppText.Pick("Կարգավիճակ", "Status"), ReadOnly = true, FillWeight = 75 });

        _grid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (_grid.IsCurrentCellDirty) _grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        _grid.CellValueChanged += (_, _) => UpdateAddButtonState();

        var bottomBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            FlowDirection = FlowDirection.RightToLeft,
            Margin = new Padding(0, 10, 0, 0),
            BackColor = Color.Transparent
        };
        var cancelBtn = new Button { DialogResult = DialogResult.Cancel };
        StyleBtn(cancelBtn, AppText.Pick("Փակել", "Close"), 110);
        StyleBtn(_addSelectedButton, AppText.Pick("Ավելացնել ընտրվածները", "Add selected"), 190);
        _addSelectedButton.Enabled = false;
        _addSelectedButton.Click += (_, _) =>
        {
            SelectedPrinters.Clear();
            foreach (DataGridViewRow row in _grid.Rows)
            {
                if (row.Tag is PrinterDiscoveryService.DiscoveredPrinter p
                    && row.Cells["selected"].Value is true)
                    SelectedPrinters.Add(p);
            }
            if (SelectedPrinters.Count == 0) return;
            DialogResult = DialogResult.OK;
            Close();
        };
        bottomBar.Controls.AddRange([cancelBtn, _addSelectedButton]);

        root.Controls.Add(topBar, 0, 0);
        root.Controls.Add(_statusLabel, 0, 1);
        root.Controls.Add(_grid, 0, 2);
        root.Controls.Add(bottomBar, 0, 3);
        Controls.Add(root);
        ResumeLayout(true);

        Shown += async (_, _) => await RunScanAsync();
        FormClosing += (_, _) =>
        {
            try { _scanCts?.Cancel(); } catch { }
        };
    }

    private async Task RunScanAsync()
    {
        if (_scanCts is not null)
        {
            try { _scanCts.Cancel(); } catch { }
            _scanCts.Dispose();
        }
        _scanCts = new CancellationTokenSource();
        var token = _scanCts.Token;

        _scanButton.Enabled = false;
        _selectNewButton.Enabled = false;
        _addSelectedButton.Enabled = false;
        _grid.Rows.Clear();
        _discovered.Clear();

        var subnets = _subnetsBox.Text
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        var progress = new Progress<string>(msg =>
        {
            if (!IsDisposed && !Disposing) _statusLabel.Text = msg;
        });

        try
        {
            var found = await PrinterDiscoveryService.DiscoverAllAsync(
                subnets, _communityBox.Text.Trim(), _existingPrinters, progress, token);
            if (IsDisposed || Disposing) return;

            _discovered.AddRange(found);
            foreach (var p in found)
            {
                var idx = _grid.Rows.Add(
                    !p.AlreadyAdded,
                    p.Name,
                    string.IsNullOrWhiteSpace(p.Address) ? "USB / Local" : p.Address,
                    MonitorService.FormatPrinterType(p.PrinterType),
                    p.QueueMatch,
                    p.Details,
                    p.AlreadyAdded ? AppText.Pick("Արդեն ավելացված է", "Already added") : AppText.Pick("Նոր", "New"));
                var row = _grid.Rows[idx];
                row.Tag = p;
                if (p.AlreadyAdded)
                {
                    row.Cells["selected"].ReadOnly = true;
                    row.DefaultCellStyle.ForeColor = Color.Gray;
                }
                else
                {
                    row.Cells["state"].Style.ForeColor = Color.FromArgb(27, 125, 74);
                }
            }

            var newCount = found.Count(p => !p.AlreadyAdded);
            _statusLabel.Text = AppText.Pick(
                $"Հայտնաբերվեց {found.Count} տպիչ (նոր՝ {newCount})։ Նշեք ցանկալիները և սեղմեք «Ավելացնել ընտրվածները»։",
                $"Found {found.Count} printers ({newCount} new). Select the ones to add and click Add selected.");
            _selectNewButton.Enabled = newCount > 0;
            UpdateAddButtonState();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing)
                _statusLabel.Text = AppText.Pick($"Սկանավորման սխալ՝ {ex.Message}", $"Scan error: {ex.Message}");
        }
        finally
        {
            if (!IsDisposed && !Disposing) _scanButton.Enabled = true;
        }
    }

    private void UpdateAddButtonState()
    {
        var count = 0;
        foreach (DataGridViewRow row in _grid.Rows)
            if (row.Cells["selected"].Value is true) count++;
        _addSelectedButton.Enabled = count > 0;
        _addSelectedButton.Text = count > 0
            ? AppText.Pick($"Ավելացնել ընտրվածները ({count})", $"Add selected ({count})")
            : AppText.Pick("Ավելացնել ընտրվածները", "Add selected");
    }

    private static void StyleBtn(Button button, string text, int minWidth)
    {
        button.Text = text;
        button.AutoSize = true;
        button.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        button.MinimumSize = new Size(minWidth, 34);
        button.Padding = new Padding(12, 4, 12, 4);
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderColor = Color.FromArgb(198, 210, 224);
        button.BackColor = Color.White;
        button.ForeColor = Color.FromArgb(35, 60, 86);
        button.Cursor = Cursors.Hand;
        button.Margin = new Padding(0, 0, 10, 4);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _scanCts?.Cancel(); } catch { }
            _scanCts?.Dispose();
        }
        base.Dispose(disposing);
    }
}
