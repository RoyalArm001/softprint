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
            _lastUpdated.Text = AppText.Pick("Ստուգում եմ տպիչների կարգավիճակը և թանաքը…", "Checking Product Status and ink levels…");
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
        _title.Text = AppText.Pick("Տպիչների կարգավիճակ և թանաք / նյութեր (Product Status)", "Product Status — ink & supplies");
        _refreshButton.Text = AppText.Pick("Թարմացնել հիմա", "Refresh");
        Render();
    }

    private void Render()
    {
        if (!_loading)
        {
            _lastUpdated.Text = _checkedAt is { } ts
                ? AppText.Pick($"Վերջին ստուգումը՝ {ts:HH:mm:ss}", $"Last checked: {ts:HH:mm:ss}")
                : AppText.Pick("Սեղմեք «Թարմացնել հիմա»՝ ստուգելու համար։", "Click Refresh to load Product Status.");
        }

        var allItems = _snapshots.SelectMany(s => s.Items).ToList();
        var critical = allItems.Count(i => i.Percent is <= 10);
        var low = allItems.Count(i => i.Percent is > 10 and <= 20);
        var ok = allItems.Count(i => (i.Percent is > 20) || (i.Percent is null && i.RawLevel == -3));

        _summary.Text = _snapshots.Count == 0
            ? AppText.Pick("Տվյալները դեռ չեն ստուգվել։", "Product Status has not been loaded yet.")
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

        var cardWidth = ComputeCardWidth();
        foreach (var snapshot in _snapshots)
            _cardsPanel.Controls.Add(BuildPrinterCard(snapshot, cardWidth));

        _cardsPanel.ResumeLayout(true);
    }

    private int ComputeCardWidth()
    {
        var minW = LogicalToDeviceUnits(480);
        var maxW = LogicalToDeviceUnits(780);
        var avail = Math.Max(minW, _cardsPanel.ClientSize.Width - LogicalToDeviceUnits(28));
        if (avail >= LogicalToDeviceUnits(1060))
            return Math.Min(maxW, (avail - LogicalToDeviceUnits(18)) / 2);
        return Math.Min(maxW, avail);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_cardsPanel.Controls.Count == 0) return;
        var cardWidth = ComputeCardWidth();
        foreach (Control card in _cardsPanel.Controls)
        {
            card.MinimumSize = new Size(cardWidth, 0);
            card.MaximumSize = new Size(cardWidth, 0);
            card.Width = cardWidth;
        }
    }

    private Control BuildPrinterCard(MonitorService.PrinterSupplySnapshot snapshot, int cardWidth)
    {
        var card = new Panel
        {
            Width = cardWidth,
            MinimumSize = new Size(cardWidth, 0),
            MaximumSize = new Size(cardWidth, 0),
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle,
            Padding = new Padding(16, 14, 16, 14),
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

        // Product Status header bar (blue left accent bar, matching Epson style!)
        var headerRow = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            Margin = new Padding(0, 0, 0, 8),
            BackColor = Color.Transparent
        };
        headerRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        headerRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        headerRow.Controls.Add(new Panel
        {
            Width = LogicalToDeviceUnits(5),
            Height = LogicalToDeviceUnits(38),
            BackColor = Color.FromArgb(0, 64, 196),
            Margin = new Padding(0, 2, 10, 0)
        }, 0, 0);
        var titleStack = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, Margin = Padding.Empty };
        titleStack.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font("Segoe UI", 12, FontStyle.Bold),
            ForeColor = Color.FromArgb(24, 48, 86),
            Text = string.IsNullOrWhiteSpace(snapshot.Model)
                ? snapshot.PrinterName
                : $"{snapshot.PrinterName}  —  {snapshot.Model}"
        });
        titleStack.Controls.Add(new Label
        {
            AutoSize = true,
            ForeColor = Color.DimGray,
            Text = $"{(string.IsNullOrWhiteSpace(snapshot.Address) ? "USB / Local" : snapshot.Address)}  •  {MonitorService.FormatPrinterType(snapshot.PrinterType)}  •  {snapshot.Source}"
        });
        headerRow.Controls.Add(titleStack, 1, 0);
        body.Controls.Add(headerRow);

        // Printer Status & Scanner Status framed boxes (matches the screenshot!)
        var statusFrame = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            Margin = new Padding(0, 0, 0, 10),
            BackColor = Color.Transparent
        };
        statusFrame.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
        statusFrame.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
        statusFrame.Controls.Add(CreateStatusBox(
            AppText.Pick("Տպիչի կարգավիճակ (Printer Status)", "Printer Status"),
            LocalizeDeviceStatus(snapshot.PrinterStatus)), 0, 0);
        statusFrame.Controls.Add(CreateStatusBox(
            AppText.Pick("Սկաների կարգավիճակ (Scanner Status)", "Scanner Status"),
            LocalizeDeviceStatus(snapshot.ScannerStatus)), 1, 0);
        body.Controls.Add(statusFrame);

        if (!string.IsNullOrWhiteSpace(snapshot.OtherStatus))
        {
            body.Controls.Add(new Label
            {
                AutoSize = true,
                Dock = DockStyle.Top,
                ForeColor = Color.FromArgb(145, 50, 20),
                BackColor = Color.FromArgb(255, 244, 224),
                Padding = new Padding(10, 6, 10, 6),
                Margin = new Padding(0, 0, 0, 10),
                Text = "⚠ " + snapshot.OtherStatus
            });
        }

        if (snapshot.StateReasons.Count > 0)
        {
            body.Controls.Add(new Label
            {
                AutoSize = true,
                Dock = DockStyle.Top,
                ForeColor = Color.FromArgb(160, 45, 30),
                BackColor = Color.FromArgb(255, 241, 240),
                Padding = new Padding(10, 6, 10, 6),
                Margin = new Padding(0, 0, 0, 10),
                Text = "⚠ " + string.Join(", ", snapshot.StateReasons)
            });
        }

        // Vertical Ink Tank Gauges box (exact BK, Y, M, C, Maintenance Box layout!)
        if (snapshot.Items.Count == 0)
        {
            body.Controls.Add(new Label
            {
                AutoSize = true,
                Dock = DockStyle.Top,
                ForeColor = Color.DimGray,
                Margin = new Padding(0, 4, 0, 4),
                Text = snapshot.Note ?? AppText.Pick(
                    "Այս տպիչից թանաքի/նյութի մակարդակի տվյալ հասանելի չէ։",
                    "No ink/supply level data was reported by this printer.")
            });
        }
        else
        {
            var tankBox = new Panel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = Color.White,
                Padding = new Padding(12, 10, 12, 10),
                Margin = new Padding(0, 0, 0, 10)
            };
            var tankRow = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                BackColor = Color.Transparent,
                Margin = Padding.Empty
            };
            foreach (var item in snapshot.Items)
                tankRow.Controls.Add(new VerticalTankGauge(item));
            tankBox.Controls.Add(tankRow);
            body.Controls.Add(tankBox);
        }

        // Paper Cassettes / Trays summary (when available from Epson Product Status!)
        if (snapshot.PaperTrays.Count > 0)
        {
            var trayRow = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                Margin = Padding.Empty,
                BackColor = Color.Transparent
            };
            foreach (var tray in snapshot.PaperTrays)
            {
                var lvlLower = tray.Level.ToLowerInvariant();
                var isEmpty = lvlLower.Contains("empty") || lvlLower.Contains("none");
                var isLow = lvlLower.Contains("low");
                var bg = isEmpty ? Color.FromArgb(254, 226, 226) : isLow ? Color.FromArgb(255, 243, 205) : Color.FromArgb(236, 245, 252);
                var fg = isEmpty ? Color.Firebrick : isLow ? Color.FromArgb(148, 92, 0) : Color.FromArgb(40, 62, 88);
                var shortSize = tray.PaperSize.Replace("Auto(", "").Replace(")", "").Replace("Horizontal", "H");
                var lvlText = string.IsNullOrWhiteSpace(tray.Level) ? "" : " · " + LocalizePaperLevel(tray.Level);
                trayRow.Controls.Add(new Label
                {
                    AutoSize = true,
                    Text = $"{LocalizeTrayName(tray.Name)}: {shortSize}{lvlText}",
                    BackColor = bg,
                    ForeColor = fg,
                    BorderStyle = BorderStyle.FixedSingle,
                    Padding = new Padding(8, 3, 8, 3),
                    Margin = new Padding(0, 0, 8, 6),
                    Font = new Font("Segoe UI", 8.5f, isLow || isEmpty ? FontStyle.Bold : FontStyle.Regular)
                });
            }
            body.Controls.Add(trayRow);
        }

        card.Controls.Add(body);
        return card;
    }

    private static GroupBox CreateStatusBox(string title, string value)
    {
        var lower = value.ToLowerInvariant();
        var isOk = lower.Contains("available") || lower.Contains("հասանելի") || lower.Contains("ready") || lower.Contains("online");
        var isOffline = lower.Contains("offline") || lower.Contains("error") || lower.Contains("unavailable") || lower.Contains("անհասանելի") || lower.Contains("օֆլայն");
        var color = isOffline ? Color.Firebrick : isOk ? Color.FromArgb(22, 118, 68) : Color.FromArgb(45, 55, 68);

        var group = new GroupBox
        {
            Text = title,
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(160, 56),
            Padding = new Padding(10, 6, 10, 8),
            Margin = new Padding(0, 0, 8, 0),
            ForeColor = Color.FromArgb(72, 84, 98),
            Font = new Font("Segoe UI", 9f)
        };
        group.Controls.Add(new Label
        {
            AutoSize = true,
            Dock = DockStyle.Top,
            Text = string.IsNullOrWhiteSpace(value) ? "—" : value,
            ForeColor = color,
            Font = new Font("Segoe UI", 10f, FontStyle.Bold),
            Margin = new Padding(0, 2, 0, 0)
        });
        return group;
    }

    private static string LocalizeDeviceStatus(string raw)
    {
        var trimmed = raw.Trim();
        if (string.IsNullOrWhiteSpace(trimmed) || trimmed == "—") return "—";
        if (trimmed.Equals("Available.", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("Available", StringComparison.OrdinalIgnoreCase))
            return AppText.Pick("Հասանելի է։", "Available.");
        if (trimmed.Equals("Unavailable.", StringComparison.OrdinalIgnoreCase))
            return AppText.Pick("Անհասանելի է։", "Unavailable.");
        if (trimmed.Equals("Offline", StringComparison.OrdinalIgnoreCase))
            return AppText.Pick("Օֆլայն", "Offline");
        return trimmed;
    }

    private static string LocalizePaperLevel(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "full" => AppText.Pick("Լիքն է", "Full"),
        "low" => AppText.Pick("Քիչ է", "Low"),
        "empty" => AppText.Pick("Դատարկ է", "Empty"),
        "ok" => AppText.Pick("Նորմալ", "OK"),
        _ => raw.Trim()
    };

    private static string LocalizeTrayName(string raw)
    {
        if (AppText.IsEnglish) return raw;
        if (raw.StartsWith("Cassette ", StringComparison.OrdinalIgnoreCase))
            return "Թղթի դարակ " + raw["Cassette ".Length..];
        if (raw.Equals("Paper Tray", StringComparison.OrdinalIgnoreCase))
            return "Հետևի դարակ";
        return raw;
    }

    private sealed class VerticalTankGauge : Panel
    {
        private readonly MonitorService.SupplyLevelItem _item;

        public VerticalTankGauge(MonitorService.SupplyLevelItem item)
        {
            _item = item;
            Size = new Size(88, 128);
            Margin = new Padding(0, 0, 12, 4);
            BackColor = Color.White;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            var target = new Size(LogicalToDeviceUnits(90), LogicalToDeviceUnits(134));
            if (Size != target) Size = target;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.White);

            var scale = Math.Max(1f, DeviceDpi / 96f);
            int Px(int v) => (int)Math.Round(v * scale);

            var pctText = _item.Percent is { } pct
                ? $"{pct}%"
                : (_item.RawLevel == -3 ? AppText.Pick("OK", "OK") : "?");
            var isCritical = _item.Percent is <= 10;
            var isLow = _item.Percent is > 10 and <= 20;
            var isMaintBox = _item.Type.Equals("waste-ink", StringComparison.OrdinalIgnoreCase)
                             || _item.Type.Equals("waste-toner", StringComparison.OrdinalIgnoreCase)
                             || _item.Code.Equals("MB", StringComparison.OrdinalIgnoreCase);

            var pctColor = isCritical ? Color.Firebrick : isLow ? Color.FromArgb(190, 105, 0) : Color.FromArgb(40, 50, 62);
            using (var pctFont = new Font(Font.FontFamily, 9.5f, FontStyle.Bold))
            {
                TextRenderer.DrawText(g, pctText, pctFont, new Rectangle(0, 0, Width, Px(20)), pctColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }

            // Vertical cartridge tank rectangle (matching Epson Product Status visual!)
            var tankW = Px(28);
            var tankH = Px(68);
            var tankX = (Width - tankW) / 2;
            var tankY = Px(22);
            var tankRect = new Rectangle(tankX, tankY, tankW, tankH);

            using (var whiteBg = new SolidBrush(Color.White))
                g.FillRectangle(whiteBg, tankRect);

            var fraction = _item.Percent is { } p ? p / 100f : (_item.RawLevel == -3 ? 0.65f : 0f);
            if (fraction > 0f)
            {
                var fillH = Math.Max(Px(2), (int)Math.Round(tankH * fraction));
                var fillRect = new Rectangle(tankX + 1, tankY + tankH - fillH, tankW - 1, fillH);
                var fillColor = ResolveInkColor(_item.ColorHint, _item.Name, isMaintBox);
                using var fillBrush = new SolidBrush(fillColor);
                g.FillRectangle(fillBrush, fillRect);
            }

            var borderColor = isCritical ? Color.Firebrick : isLow ? Color.FromArgb(217, 139, 20) : Color.FromArgb(80, 88, 96);
            using (var borderPen = new Pen(borderColor, isCritical || isLow ? 2f : 1.3f))
                g.DrawRectangle(borderPen, tankRect);

            // Bottom label: BK / Y / M / C or Maintenance Box icon + short name + cartridge code (T08G1 / C9371)
            var labelTop = tankY + tankH + Px(4);
            if (isMaintBox)
            {
                // Draw crisp little maintenance box / waste drop icon
                var ix = Width / 2;
                var iy = labelTop + Px(2);
                using var iconPen = new Pen(Color.FromArgb(40, 48, 56), Math.Max(1.3f, 1.3f * scale));
                g.DrawLines(iconPen, [
                    new Point(ix - Px(8), iy + Px(7)),
                    new Point(ix - Px(8), iy + Px(14)),
                    new Point(ix + Px(8), iy + Px(14)),
                    new Point(ix + Px(8), iy + Px(7))
                ]);
                using var dropBrush = new SolidBrush(Color.FromArgb(99, 99, 17));
                using var dropPath = new GraphicsPath();
                dropPath.AddPolygon([
                    new Point(ix, iy),
                    new Point(ix - Px(4), iy + Px(8)),
                    new Point(ix + Px(4), iy + Px(8))
                ]);
                g.FillPath(dropBrush, dropPath);
                g.FillEllipse(dropBrush, ix - Px(4), iy + Px(6), Px(8), Px(6));
            }
            else
            {
                var shortCode = !string.IsNullOrWhiteSpace(_item.Code)
                    ? _item.Code
                    : _item.Name.Length > 8 ? _item.Name[..7] + "…" : _item.Name;
                using var codeFont = new Font(Font.FontFamily, 9f, FontStyle.Bold);
                TextRenderer.DrawText(g, shortCode, codeFont, new Rectangle(0, labelTop, Width, Px(18)), Color.FromArgb(25, 32, 40),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }

            if (!string.IsNullOrWhiteSpace(_item.PartCode))
            {
                using var partFont = new Font(Font.FontFamily, 7.5f, FontStyle.Regular);
                TextRenderer.DrawText(g, _item.PartCode, partFont, new Rectangle(0, labelTop + Px(18), Width, Px(16)), Color.DimGray,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
            else if (isMaintBox)
            {
                using var partFont = new Font(Font.FontFamily, 7.2f, FontStyle.Regular);
                TextRenderer.DrawText(g, AppText.Pick("Թափոն", "Maint."), partFont, new Rectangle(0, labelTop + Px(18), Width, Px(16)), Color.DimGray,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
        }

        private static Color ResolveInkColor(string hint, string name, bool isMaintBox)
        {
            var text = $"{hint} {name}".ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(hint) && hint.StartsWith('#') && hint.Length >= 7)
            {
                try { return ColorTranslator.FromHtml(hint[..7]); }
                catch { }
            }
            if (isMaintBox) return Color.FromArgb(99, 99, 17);
            if (text.Contains("cyan") || text.Contains("երկնագույն")) return Color.FromArgb(0, 174, 239);
            if (text.Contains("magenta") || text.Contains("մանուշակ")) return Color.FromArgb(237, 0, 140);
            if (text.Contains("yellow") || text.Contains("դեղին")) return Color.FromArgb(255, 242, 0);
            if (text.Contains("black") || text.Contains("սև")) return Color.FromArgb(18, 22, 26);
            return Color.FromArgb(59, 130, 246);
        }
    }
}
