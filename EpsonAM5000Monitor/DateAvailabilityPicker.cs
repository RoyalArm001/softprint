using System.Globalization;
using System.ComponentModel;

namespace EpsonAM5000Monitor;

internal sealed class DateAvailabilityPicker : UserControl
{
    private readonly TextBox _dateText = new();
    private readonly Button _calendarButton = new();
    private IReadOnlySet<string> _availableDates = new HashSet<string>(StringComparer.Ordinal);
    private DateAvailabilityPopup? _popup;
    private DateTime _value = DateTime.Today;

    public event EventHandler? ValueChanged;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public DateTime Value
    {
        get => _value;
        set
        {
            var date = value.Date;
            if (_value == date) return;
            _value = date;
            UpdateDateText();
            ValueChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public DateAvailabilityPicker()
    {
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);
        MinimumSize = new Size(150, 30);
        Height = 32;
        BackColor = Color.White;

        _dateText.Dock = DockStyle.Fill;
        _dateText.ReadOnly = true;
        _dateText.TabStop = false;
        _dateText.BorderStyle = BorderStyle.FixedSingle;
        _dateText.TextAlign = HorizontalAlignment.Left;
        _dateText.Cursor = Cursors.Hand;
        _dateText.Click += (_, _) => OpenPopup();

        _calendarButton.Dock = DockStyle.Right;
        _calendarButton.Width = 30;
        _calendarButton.Text = "▼";
        _calendarButton.AccessibleName = AppText.Pick("Բացել օրացույցը", "Open calendar");
        _calendarButton.Font = new Font("Segoe UI", 8);
        _calendarButton.FlatStyle = FlatStyle.Flat;
        _calendarButton.FlatAppearance.BorderColor = Color.FromArgb(198, 210, 224);
        _calendarButton.Click += (_, _) => OpenPopup();

        Controls.Add(_dateText);
        Controls.Add(_calendarButton);
        UpdateDateText();
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        var desiredHeight = Math.Max(LogicalToDeviceUnits(30), _dateText.PreferredHeight + LogicalToDeviceUnits(4));
        if (Height < desiredHeight) Height = desiredHeight;
    }

    public void SetAvailableDates(IReadOnlySet<string> dates)
    {
        _availableDates = dates.ToHashSet(StringComparer.Ordinal);
        _popup?.SetAvailableDates(_availableDates);
    }

    private void UpdateDateText() => _dateText.Text = _value.ToString("d", CultureInfo.CurrentCulture);

    private void OpenPopup()
    {
        if (_popup is { IsDisposed: false })
        {
            _popup.Close();
            return;
        }

        var owner = FindForm();
        if (owner is null) return;

        var popup = new DateAvailabilityPopup(_value, _availableDates);
        _popup = popup;
        popup.DateSelected += date => Value = date;
        popup.FormClosed += (_, _) =>
        {
            if (ReferenceEquals(_popup, popup)) _popup = null;
        };

        var anchor = PointToScreen(new Point(0, Height));
        var workArea = Screen.FromControl(this).WorkingArea;
        var x = Math.Clamp(anchor.X, workArea.Left, Math.Max(workArea.Left, workArea.Right - popup.Width));
        var y = anchor.Y + popup.Height <= workArea.Bottom
            ? anchor.Y
            : Math.Max(workArea.Top, anchor.Y - Height - popup.Height);
        popup.Location = new Point(x, y);
        popup.Show(owner);
        popup.BringToFront();
    }
}

internal sealed class DateAvailabilityPopup : Form
{
    private readonly CultureInfo _culture;
    private readonly Label _monthLabel = new();
    private readonly AvailabilityMonthGrid _grid;
    private DateTime _month;

    public event Action<DateTime>? DateSelected;

    public DateAvailabilityPopup(DateTime selectedDate, IReadOnlySet<string> availableDates)
    {
        _month = new DateTime(selectedDate.Year, selectedDate.Month, 1);
        _culture = GetCalendarCulture();

        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.White;
        Padding = new Padding(8);

        var scale = Math.Max(1f, DeviceDpi / 96f);
        int Px(int value) => (int)Math.Round(value * scale);

        var navSize = Px(34);
        var headerHeight = Px(32);

        _grid = new AvailabilityMonthGrid(_month, selectedDate, availableDates, _culture, scale);
        _grid.DateSelected += date =>
        {
            DateSelected?.Invoke(date);
            Close();
        };

        var gridWidth = _grid.PreferredWidth;
        var gridHeight = _grid.PreferredHeight;
        var contentWidth = Math.Max(gridWidth, Px(280));
        var pad = Px(8);

        var previous = CreateNavigationButton("‹", AppText.Pick("Նախորդ ամիս", "Previous month"));
        previous.SetBounds(pad, pad, navSize, headerHeight);
        previous.Click += (_, _) => ChangeMonth(-1);

        _monthLabel.SetBounds(pad + navSize, pad, contentWidth - (navSize * 2), headerHeight);
        _monthLabel.TextAlign = ContentAlignment.MiddleCenter;
        _monthLabel.Font = new Font("Segoe UI", 10, FontStyle.Bold);
        _monthLabel.ForeColor = Color.FromArgb(35, 84, 135);

        var next = CreateNavigationButton("›", AppText.Pick("Հաջորդ ամիս", "Next month"));
        next.SetBounds(pad + contentWidth - navSize, pad, navSize, headerHeight);
        next.Click += (_, _) => ChangeMonth(1);

        _grid.SetBounds(pad + (contentWidth - gridWidth) / 2, pad + headerHeight + Px(4), gridWidth, gridHeight);

        var legend = new FlowLayoutPanel
        {
            Location = new Point(pad + Px(4), _grid.Bottom + Px(6)),
            Size = new Size(contentWidth, Px(26)),
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.Transparent,
            Padding = Padding.Empty,
            Margin = Padding.Empty
        };
        legend.Controls.Add(CreateLegendItem(Color.FromArgb(221, 245, 228), AppText.Pick("Տվյալ կա", "Data"), Px(15)));
        legend.Controls.Add(CreateLegendItem(Color.FromArgb(253, 228, 228), AppText.Pick("Դատարկ", "Empty"), Px(15)));

        ClientSize = new Size(contentWidth + pad * 2, legend.Bottom + pad);
        Controls.AddRange([previous, _monthLabel, next, _grid, legend]);
        UpdateMonthLabel();
        Deactivate += (_, _) => Close();
    }

    public void SetAvailableDates(IReadOnlySet<string> availableDates) => _grid.SetAvailableDates(availableDates);

    private void ChangeMonth(int months)
    {
        _month = _month.AddMonths(months);
        UpdateMonthLabel();
        _grid.SetMonth(_month);
    }

    private void UpdateMonthLabel() => _monthLabel.Text = _month.ToString("MMMM yyyy", _culture);

    private static Button CreateNavigationButton(string text, string accessibleName) => new()
    {
        Text = text,
        AccessibleName = accessibleName,
        FlatStyle = FlatStyle.Flat,
        FlatAppearance = { BorderSize = 0 },
        BackColor = Color.White,
        ForeColor = Color.FromArgb(35, 84, 135),
        Font = new Font("Segoe UI", 14, FontStyle.Bold),
        Cursor = Cursors.Hand
    };

    private static Control CreateLegendItem(Color color, string text, int swatchSize)
    {
        var item = new FlowLayoutPanel
        {
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, swatchSize, 0),
            Padding = Padding.Empty
        };
        item.Controls.Add(new Panel
        {
            BackColor = color,
            BorderStyle = BorderStyle.FixedSingle,
            Size = new Size(swatchSize, swatchSize),
            Margin = new Padding(0, 2, 5, 0)
        });
        item.Controls.Add(new Label
        {
            AutoSize = true,
            Text = text,
            ForeColor = Color.FromArgb(65, 75, 88),
            Font = new Font("Segoe UI", 8.5f),
            Margin = new Padding(0, 1, 0, 0)
        });
        return item;
    }

    private static CultureInfo GetCalendarCulture()
    {
        if (AppText.IsEnglish) return CultureInfo.GetCultureInfo("en-US");
        try { return CultureInfo.GetCultureInfo("hy-AM"); }
        catch (CultureNotFoundException) { return CultureInfo.CurrentCulture; }
    }
}

internal sealed class AvailabilityMonthGrid : Control
{
    private readonly int _weekdayHeaderHeight;
    private readonly int _cellHeight;
    private readonly int _cellWidth;
    private readonly CultureInfo _culture;
    private readonly DayOfWeek _firstDayOfWeek;
    private IReadOnlySet<string> _availableDates;
    private DateTime _month;
    private DateTime _selectedDate;

    public int PreferredWidth => _cellWidth * 7;
    public int PreferredHeight => _weekdayHeaderHeight + (_cellHeight * 6) + 2;

    public event Action<DateTime>? DateSelected;

    public AvailabilityMonthGrid(DateTime month, DateTime selectedDate, IReadOnlySet<string> availableDates, CultureInfo culture, float scale = 1f)
    {
        _weekdayHeaderHeight = (int)Math.Round(24 * scale);
        _cellHeight = (int)Math.Round(28 * scale);
        _cellWidth = (int)Math.Round(40 * scale);
        _month = new DateTime(month.Year, month.Month, 1);
        _selectedDate = selectedDate.Date;
        _availableDates = availableDates;
        _culture = culture;
        _firstDayOfWeek = culture.DateTimeFormat.FirstDayOfWeek;
        BackColor = Color.White;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    public void SetAvailableDates(IReadOnlySet<string> dates)
    {
        _availableDates = dates;
        Invalidate();
    }

    public void SetMonth(DateTime month)
    {
        _month = new DateTime(month.Year, month.Month, 1);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.Clear(BackColor);

        using var weekdayFont = new Font("Segoe UI", 8, FontStyle.Bold);
        using var dateFont = new Font("Segoe UI", 9);
        using var todayFont = new Font("Segoe UI", 9, FontStyle.Bold);
        using var greenBrush = new SolidBrush(Color.FromArgb(221, 245, 228));
        using var redBrush = new SolidBrush(Color.FromArgb(253, 228, 228));
        using var greenBorder = new Pen(Color.FromArgb(130, 190, 140));
        using var redBorder = new Pen(Color.FromArgb(223, 160, 160));
        using var selectedPen = new Pen(Color.FromArgb(35, 84, 135), 2);
        using var normalText = new SolidBrush(Color.FromArgb(45, 55, 68));
        using var adjacentText = new SolidBrush(Color.FromArgb(135, 142, 151));

        var dayNames = _culture.DateTimeFormat.AbbreviatedDayNames;
        for (var col = 0; col < 7; col++)
        {
            var index = ((int)_firstDayOfWeek + col) % 7;
            var name = dayNames[index];
            if (name.Length > 2) name = name[..2];
            var header = new Rectangle(col * _cellWidth, 0, _cellWidth, _weekdayHeaderHeight);
            TextRenderer.DrawText(e.Graphics, name, weekdayFont, header, Color.FromArgb(92, 103, 116),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        var firstOfMonth = new DateTime(_month.Year, _month.Month, 1);
        var offset = ((int)firstOfMonth.DayOfWeek - (int)_firstDayOfWeek + 7) % 7;
        var firstCellDate = firstOfMonth.AddDays(-offset);

        for (var index = 0; index < 42; index++)
        {
            var date = firstCellDate.AddDays(index);
            var row = index / 7;
            var col = index % 7;
            var rect = new Rectangle(col * _cellWidth + 1, _weekdayHeaderHeight + row * _cellHeight + 1, _cellWidth - 2, _cellHeight - 2);
            var hasData = _availableDates.Contains(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            var adjacentMonth = date.Month != _month.Month || date.Year != _month.Year;
            var background = hasData ? greenBrush : redBrush;
            var border = hasData ? greenBorder : redBorder;
            e.Graphics.FillRectangle(background, rect);
            e.Graphics.DrawRectangle(border, rect);

            var cellText = date.Day.ToString(CultureInfo.InvariantCulture);
            var textRect = Rectangle.Inflate(rect, -1, 0);
            TextRenderer.DrawText(e.Graphics, cellText, date.Date == DateTime.Today ? todayFont : dateFont, textRect,
                adjacentMonth ? adjacentText.Color : normalText.Color,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            if (date.Date == _selectedDate)
            {
                var selectedRect = Rectangle.Inflate(rect, -1, -1);
                e.Graphics.DrawRectangle(selectedPen, selectedRect);
            }
        }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        var y = e.Y - _weekdayHeaderHeight;
        if (e.Button != MouseButtons.Left || y < 0 || e.X < 0 || e.X >= 7 * _cellWidth) return;
        var row = y / _cellHeight;
        if (row >= 6) return;

        var firstOfMonth = new DateTime(_month.Year, _month.Month, 1);
        var offset = ((int)firstOfMonth.DayOfWeek - (int)_firstDayOfWeek + 7) % 7;
        var firstCellDate = firstOfMonth.AddDays(-offset);
        var index = row * 7 + e.X / _cellWidth;
        var selected = firstCellDate.AddDays(index);
        _selectedDate = selected.Date;
        Invalidate();
        DateSelected?.Invoke(selected.Date);
    }
}
