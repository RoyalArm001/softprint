using System.Drawing.Drawing2D;

namespace EpsonAM5000Monitor;

internal sealed class PrinterSuppliesPanel : UserControl
{
    private readonly Label _title = new();
    private readonly Button _refreshButton = new();
    private readonly Label _summary = new();
    private readonly Label _lastUpdated = new();
    private readonly FlowLayoutPanel _cardsPanel = new();
    private IReadOnlyList<MonitorService.PrinterSupplySnapshot> _snapshots = [];
    private DateTime? _checkedAt;
    private bool _loading;

    public event Func<Task>? RefreshRequested;

    public PrinterSuppliesPanel()
    {
        BackColor = Color.FromArgb(246, 248, 251);
        Padding = new Padding(12);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            BackColor = Color.Transparent
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        _title.AutoSize = true;
        _title.Dock = DockStyle.Fill;
        _title.Margin = new Padding(0, 2, 0, 10);
        _title.Font = new Font("Segoe UI", 13, FontStyle.Bold);
        _title.ForeColor = Color.FromArgb(35, 84, 135);

        var toolbar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 6),
            BackColor = Color.Transparent
        };
        _refreshButton.AutoSize = true;
        _refreshButton.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _refreshButton.MinimumSize = new Size(170, 34);
        _refreshButton.Padding = new Padding(12, 4, 12, 4);
        _refreshButton.FlatStyle = FlatStyle.Flat;
        _refreshButton.FlatAppearance.BorderColor = Color.FromArgb(198, 210, 224);
        _refreshButton.BackColor = Color.White;
        _refreshButton.ForeColor = Color.FromArgb(35, 60, 86);
        _refreshButton.Cursor = Cursors.Hand;
        _refreshButton.Margin = new Padding(0, 0, 14, 4);
        _refreshButton.Click += async (_, _) =>
        {
            if (RefreshRequested is not null) await RefreshRequested.Invoke();
        };
        _lastUpdated.AutoSize = true;
        _lastUpdated.Margin = new Padding(0, 9, 0, 4);
        _lastUpdated.ForeColor = Color.DimGray;
        toolbar.Controls.AddRange([_refreshButton, _lastUpdated]);

        _summary.AutoSize = true;
        _summary.Dock = DockStyle.Fill;
        _summary.Margin = new Padding(0, 2, 0, 10);
        _summary.Font = new Font("Segoe UI", 10, FontStyle.Bold);
        _summary.ForeColor = Color.FromArgb(65, 76, 91);

        _cardsPanel.Dock = DockStyle.Fill;
        _cardsPanel.AutoScroll = true;
        _cardsPanel.FlowDirection = FlowDirection.LeftToRight;
        _cardsPanel.WrapContents = true;
        _cardsPanel.BackColor = Color.Transparent;
        _cardsPanel.Padding = new Padding(0, 2, 8, 12);

        root.Controls.Add(_title, 0, 0);
        root.Controls.Add(toolbar, 0, 1);
        root.Controls.Add(_summary, 0, 2);
        root.Controls.Add(_cardsPanel, 0, 3);
        Controls.Add(root);

        ApplyLanguage();
    }

    public void SetLoading(bool loading)
    {
        _loading = loading;
        _refreshButton.Enabled = !loading;
        if (loading)
            _lastUpdated.Text = AppText.Pick("Ստուգում եմ թանաքի և տոների մակարդակները…", "Checking ink and toner levels…");
    }

    public void SetSnapshots(IReadOnlyList<MonitorService.PrinterSupplySnapshot> snapshots, DateTime checkedAt)
    {
        _snapshots = snapshots;
        _checkedAt = checkedAt;
        _loading = false;
        _refreshButton.Enabled = true;
        Render();
    }

    public void ApplyLanguage()
    {
        _title.Text = AppText.Pick("Թանաքի, տոների և սպառման նյութերի մակարդակ", "Ink, toner and supplies status");
        _refreshButton.Text = AppText.Pick("Թարմացնել մակարդակները", "Refresh levels");
        Render();
    }

    private void Render()
    {
        if (!_loading)
        {
            _lastUpdated.Text = _checkedAt is { } ts
                ? AppText.Pick($"Վերջին ստուգումը՝ {ts:HH:mm:ss} (ավտոմատ ստուգում է մեկնարկին և ամեն թարմացման ժամանակ)", $"Last checked: {ts:HH:mm:ss}")
                : AppText.Pick("Սեղմեք «Թարմացնել մակարդակները»՝ ստուգելու համար։", "Click Refresh levels to check supplies.");
        }

        var allItems = _snapshots.SelectMany(s => s.Items).ToList();
        var critical = allItems.Count(i => i.Percent is <= 10);
        var low = allItems.Count(i => i.Percent is > 10 and <= 20);
        var ok = allItems.Count(i => (i.Percent is > 20) || (i.Percent is null && i.RawLevel == -3));

        _summary.Text = _snapshots.Count == 0
            ? AppText.Pick("Տվյալները դեռ չեն ստուգվել։", "Supply levels have not been checked yet.")
            : AppText.Pick(
                $"Տպիչներ՝ {_snapshots.Count}  •  Նորմալ՝ {ok}  •  Քիչ է (≤20%)՝ {low}  •  Վերջանում է / դատարկ (≤10%)՝ {critical}",
                $"Printers: {_snapshots.Count}  •  OK: {ok}  •  Low (≤20%): {low}  •  Critical / empty (≤10%): {critical}");

        _cardsPanel.SuspendLayout();
        while (_cardsPanel.Controls.Count > 0)
        {
            var old = _cardsPanel.Controls[0];
            _cardsPanel.Controls.RemoveAt(0);
            old.Dispose();
        }

        var cardWidth = Math.Max(LogicalToDeviceUnits(380), Math.Min(LogicalToDeviceUnits(520), Math.Max(LogicalToDeviceUnits(380), _cardsPanel.ClientSize.Width - LogicalToDeviceUnits(28))));
        foreach (var snapshot in _snapshots)
            _cardsPanel.Controls.Add(BuildPrinterCard(snapshot, cardWidth));

        _cardsPanel.ResumeLayout(true);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_cardsPanel.Controls.Count == 0) return;
        var cardWidth = Math.Max(LogicalToDeviceUnits(380), Math.Min(LogicalToDeviceUnits(520), Math.Max(LogicalToDeviceUnits(380), _cardsPanel.ClientSize.Width - LogicalToDeviceUnits(28))));
        foreach (Control card in _cardsPanel.Controls)
            card.Width = cardWidth;
    }

    private Control BuildPrinterCard(MonitorService.PrinterSupplySnapshot snapshot, int cardWidth)
    {
        var card = new Panel
        {
            Width = cardWidth,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle,
            Padding = new Padding(14, 12, 14, 12),
            Margin = new Padding(0, 0, 14, 14)
        };

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            BackColor = Color.White
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));

        var header = new Label
        {
            AutoSize = true,
            Dock = DockStyle.Top,
            Font = new Font("Segoe UI", 11, FontStyle.Bold),
            ForeColor = Color.FromArgb(35, 84, 135),
            Text = string.IsNullOrWhiteSpace(snapshot.Model)
                ? snapshot.PrinterName
                : $"{snapshot.PrinterName}  ({snapshot.Model})",
            Margin = new Padding(0, 0, 0, 2)
        };
        body.Controls.Add(header);

        var meta = new Label
        {
            AutoSize = true,
            Dock = DockStyle.Top,
            ForeColor = Color.DimGray,
            Text = $"{snapshot.Address}  •  {MonitorService.FormatPrinterType(snapshot.PrinterType)}  •  {AppText.Pick("Աղբյուր՝", "Source:")} {snapshot.Source}",
            Margin = new Padding(0, 0, 0, 8)
        };
        body.Controls.Add(meta);

        if (snapshot.StateReasons.Count > 0)
        {
            var alert = new Label
            {
                AutoSize = true,
                Dock = DockStyle.Top,
                ForeColor = Color.FromArgb(160, 45, 30),
                BackColor = Color.FromArgb(255, 241, 240),
                Padding = new Padding(8, 5, 8, 5),
                Margin = new Padding(0, 0, 0, 8),
                Text = "⚠ " + string.Join(", ", snapshot.StateReasons)
            };
            body.Controls.Add(alert);
        }

        if (snapshot.Items.Count == 0)
        {
            body.Controls.Add(new Label
            {
                AutoSize = true,
                Dock = DockStyle.Top,
                ForeColor = Color.DimGray,
                Margin = new Padding(0, 4, 0, 4),
                Text = snapshot.Note ?? AppText.Pick(
                    "Այս տպիչից թանաքի/տոների մակարդակի տվյալ հասանելի չէ (ստուգեք IPP/SNMP կամ ցանցային կապը)։",
                    "No ink/toner level data was reported by this printer (check IPP/SNMP or network connectivity).")
            });
        }
        else
        {
            foreach (var item in snapshot.Items)
                body.Controls.Add(new SupplyMeterRow(item) { Dock = DockStyle.Top, Margin = new Padding(0, 0, 0, 8) });
        }

        card.Controls.Add(body);
        return card;
    }

    private sealed class SupplyMeterRow : Panel
    {
        private readonly MonitorService.SupplyLevelItem _item;

        public SupplyMeterRow(MonitorService.SupplyLevelItem item)
        {
            _item = item;
            Height = 46;
            BackColor = Color.Transparent;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            var h = LogicalToDeviceUnits(48);
            if (Height != h) Height = h;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.White);

            var scale = Math.Max(1f, DeviceDpi / 96f);
            int Px(int v) => (int)Math.Round(v * scale);

            var swatchSize = Px(12);
            var inkColor = ResolveInkColor(_item.ColorHint, _item.Name);
            using (var swatchBrush = new SolidBrush(inkColor))
                g.FillEllipse(swatchBrush, 0, Px(4), swatchSize, swatchSize);
            using (var swatchBorder = new Pen(Color.FromArgb(140, 150, 160), 1f))
                g.DrawEllipse(swatchBorder, 0, Px(4), swatchSize, swatchSize);

            var labelText = $"{_item.Name}  ({FormatSupplyType(_item.Type)})";
            var badgeText = FormatStatusBadge(_item);
            var isCritical = _item.Percent is <= 10;
            var isLow = _item.Percent is > 10 and <= 20;
            var badgeColor = isCritical ? Color.Firebrick : isLow ? Color.FromArgb(180, 105, 0) : Color.FromArgb(27, 125, 74);

            var badgeFont = new Font(Font.FontFamily, Font.Size, FontStyle.Bold);
            using (badgeFont)
            {
                var badgeSize = TextRenderer.MeasureText(badgeText, badgeFont);
                var labelRect = new Rectangle(swatchSize + Px(8), 0, Math.Max(40, Width - swatchSize - badgeSize.Width - Px(18)), Px(22));
                var badgeRect = new Rectangle(Width - badgeSize.Width - Px(2), 0, badgeSize.Width + Px(2), Px(22));
                TextRenderer.DrawText(g, labelText, Font, labelRect, Color.FromArgb(40, 50, 62),
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                TextRenderer.DrawText(g, badgeText, badgeFont, badgeRect, badgeColor,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
            }

            var barRect = new Rectangle(0, Px(24), Math.Max(20, Width - Px(2)), Px(16));
            using (var trackBrush = new SolidBrush(Color.FromArgb(232, 237, 243)))
                g.FillRectangle(trackBrush, barRect);

            var fraction = _item.Percent is { } p ? p / 100f : (_item.RawLevel == -3 ? 0.65f : 0f);
            if (fraction > 0f)
            {
                var fillWidth = Math.Max(Px(4), (int)Math.Round(barRect.Width * fraction));
                var fillColor = isCritical
                    ? Color.FromArgb(220, 60, 60)
                    : isLow
                        ? Color.FromArgb(235, 160, 40)
                        : inkColor == Color.FromArgb(250, 204, 21) ? Color.FromArgb(245, 196, 0) : inkColor;
                var fillRect = new Rectangle(barRect.X, barRect.Y, Math.Min(barRect.Width, fillWidth), barRect.Height);
                using var fillBrush = new SolidBrush(fillColor);
                g.FillRectangle(fillBrush, fillRect);
            }

            var borderColor = isCritical ? Color.Firebrick : isLow ? Color.FromArgb(217, 139, 20) : Color.FromArgb(200, 210, 222);
            using (var borderPen = new Pen(borderColor, isCritical || isLow ? 1.5f : 1f))
                g.DrawRectangle(borderPen, barRect);
        }

        private static string FormatStatusBadge(MonitorService.SupplyLevelItem item)
        {
            if (item.Percent is { } pct)
            {
                if (pct == 0) return AppText.Pick("0% · Դատարկ!", "0% · Empty!");
                if (pct <= 10) return AppText.Pick($"{pct}% · Շուտով վերջանում է", $"{pct}% · Critical");
                if (pct <= 20) return AppText.Pick($"{pct}% · Քիչ է", $"{pct}% · Low");
                return $"{pct}%";
            }
            return item.RawLevel == -3
                ? AppText.Pick("Բավարար", "OK")
                : AppText.Pick("Անհայտ", "Unknown");
        }

        private static string FormatSupplyType(string type) => type.ToLowerInvariant() switch
        {
            "toner" or "toner-cartridge" => AppText.Pick("Տոներ", "Toner"),
            "ink" or "ink-cartridge" or "ink-ribbon" => AppText.Pick("Թանաք", "Ink"),
            "waste-toner" or "waste-ink" => AppText.Pick("Թափոնի տուփ", "Waste / Maint."),
            "opc" or "drum" => AppText.Pick("Թմբուկ (OPC)", "Drum (OPC)"),
            "fuser" => AppText.Pick("Վառարան (Fuser)", "Fuser"),
            _ => AppText.Pick("Սպառման նյութ", "Supply")
        };

        private static Color ResolveInkColor(string hint, string name)
        {
            var text = $"{hint} {name}".ToLowerInvariant();
            if (text.StartsWith('#') && text.Length >= 7)
            {
                try { return ColorTranslator.FromHtml(text[..7]); }
                catch { }
            }
            if (text.Contains("cyan") || text.Contains("երկնագույն")) return Color.FromArgb(0, 166, 224);
            if (text.Contains("magenta") || text.Contains("մանուշակ") || text.Contains("կարմրաման")) return Color.FromArgb(217, 30, 120);
            if (text.Contains("yellow") || text.Contains("դեղին")) return Color.FromArgb(250, 204, 21);
            if (text.Contains("black") || text.Contains("սև")) return Color.FromArgb(35, 42, 50);
            if (text.Contains("waste") || text.Contains("maint")) return Color.FromArgb(110, 118, 129);
            return Color.FromArgb(59, 130, 246);
        }
    }
}
