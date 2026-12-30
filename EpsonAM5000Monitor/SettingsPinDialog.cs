using System.Security.Cryptography;
using System.Text;

namespace EpsonAM5000Monitor;

internal sealed class SettingsPinDialog : Form
{
    private const string PinSalt = "MotaPrinterMonitor.SettingsPin.v1:";
    private static readonly string[] AllowedPinHashes =
    [
        "65E053072ECE07E4D6CDD7C7ED95408045836B072D53B4021121990881762880",
        "E3C275ABAC73DFE4271589527A702154D1D53F5FE8FF2C306E1204007444DBB7"
    ];

    private readonly TextBox _pinBox = new();
    private readonly Label _errorLabel = new();

    public SettingsPinDialog()
    {
        Text = AppText.Pick("Կարգավորումների PIN մուտք", "Settings PIN");
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(340, 178);
        BackColor = Color.FromArgb(246, 248, 251);
        Font = new Font("Segoe UI", 9.5f);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(18, 16, 18, 14),
            ColumnCount = 1,
            RowCount = 4,
            BackColor = Color.Transparent
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        root.Controls.Add(new Label
        {
            AutoSize = true,
            Text = AppText.Pick(
                "Մուտքագրեք PIN կոդը՝ «Կարգավորումներ» բաժինը բացելու համար։",
                "Enter the PIN code to open Settings."),
            ForeColor = Color.FromArgb(35, 55, 80),
            Margin = new Padding(0, 0, 0, 10)
        }, 0, 0);

        _pinBox.Dock = DockStyle.Top;
        _pinBox.UseSystemPasswordChar = true;
        _pinBox.MaxLength = 12;
        _pinBox.Font = new Font("Segoe UI", 12f, FontStyle.Bold);
        _pinBox.TextAlign = HorizontalAlignment.Center;
        _pinBox.PlaceholderText = "••••";
        _pinBox.Margin = new Padding(0, 0, 0, 6);
        _pinBox.KeyPress += (_, e) =>
        {
            if (!char.IsControl(e.KeyChar) && !char.IsDigit(e.KeyChar))
                e.Handled = true;
        };
        root.Controls.Add(_pinBox, 0, 1);

        _errorLabel.AutoSize = true;
        _errorLabel.ForeColor = Color.Firebrick;
        _errorLabel.Margin = new Padding(0, 0, 0, 8);
        _errorLabel.Text = "";
        root.Controls.Add(_errorLabel, 0, 2);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            WrapContents = false,
            Margin = Padding.Empty
        };

        var unlockBtn = new Button
        {
            Text = AppText.Pick("Մուտք", "Unlock"),
            Width = 104,
            Height = 32,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(35, 84, 135),
            ForeColor = Color.White,
            Cursor = Cursors.Hand,
            Margin = new Padding(8, 0, 0, 0)
        };
        unlockBtn.FlatAppearance.BorderSize = 0;
        unlockBtn.Click += (_, _) => TryUnlock();

        var cancelBtn = new Button
        {
            Text = AppText.Pick("Չեղարկել", "Cancel"),
            DialogResult = DialogResult.Cancel,
            Width = 98,
            Height = 32,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.White,
            ForeColor = Color.FromArgb(50, 65, 82),
            Cursor = Cursors.Hand,
            Margin = Padding.Empty
        };
        cancelBtn.FlatAppearance.BorderColor = Color.FromArgb(198, 210, 224);

        buttons.Controls.Add(unlockBtn);
        buttons.Controls.Add(cancelBtn);
        root.Controls.Add(buttons, 0, 3);

        Controls.Add(root);
        AcceptButton = unlockBtn;
        CancelButton = cancelBtn;
        Shown += (_, _) => _pinBox.Focus();
    }

    private void TryUnlock()
    {
        if (VerifyPin(_pinBox.Text.Trim()))
        {
            DialogResult = DialogResult.OK;
            Close();
            return;
        }

        _errorLabel.Text = AppText.Pick("Սխալ PIN կոդ։ Փորձեք կրկին։", "Incorrect PIN code. Try again.");
        _pinBox.SelectAll();
        _pinBox.Focus();
    }

    internal static bool VerifyPin(string pin)
    {
        if (string.IsNullOrEmpty(pin)) return false;
        var candidateHash = SHA256.HashData(Encoding.UTF8.GetBytes(PinSalt + pin));
        foreach (var hex in AllowedPinHashes)
        {
            var expected = Convert.FromHexString(hex);
            if (CryptographicOperations.FixedTimeEquals(candidateHash, expected))
                return true;
        }
        return false;
    }

    public static bool Prompt(IWin32Window owner)
    {
        using var dialog = new SettingsPinDialog();
        return dialog.ShowDialog(owner) == DialogResult.OK;
    }
}
