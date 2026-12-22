using System.Drawing;
using System.Drawing.Drawing2D;
using System.Media;
using System.Windows.Forms;

namespace WindowsInjector;

/// <summary>
/// Status/settings window — SkeletonKey's counterpart to the Mac control
/// panel. Dark charcoal layout with centered brand, status pill, and a
/// port card. Port is locked until Edit; Apply saves and locks again.
/// Close hides to tray; minimize goes to the taskbar.
/// </summary>
internal sealed class SettingsForm : Form
{
    private static readonly Color Bg = Color.FromArgb(0x1C, 0x1C, 0x1E);
    private static readonly Color CardBg = Color.FromArgb(0x2C, 0x2C, 0x2E);
    private static readonly Color FieldBg = Color.FromArgb(0x3A, 0x3A, 0x3C);
    private static readonly Color TextPrimary = Color.FromArgb(0xF5, 0xF5, 0xF7);
    private static readonly Color TextMuted = Color.FromArgb(0x8E, 0x8E, 0x93);
    private static readonly Color DividerColor = Color.FromArgb(0x3A, 0x3A, 0x3C);
    private static readonly Color Accent = Color.FromArgb(0x30, 0xD1, 0x58);
    private static readonly Color StatusOrange = Color.FromArgb(0xFF, 0x9F, 0x0A);
    private static readonly Color StatusGreen = Color.FromArgb(0x30, 0xD1, 0x58);
    private static readonly Color StatusRed = Color.FromArgb(0xFF, 0x45, 0x3A);

    private readonly Action<int> onPortApply;
    private readonly RoundedPanel statusPill = new() { CornerRadius = 12 };
    private readonly PictureBox statusDot = new();
    private readonly Label statusLabel = new();
    private readonly Label uacLabel = new();
    private readonly TextBox portBox = new();
    private readonly Button portActionButton = new();
    private readonly Button quitButton = new();
    private bool portEditing;
    private bool portDirty;
    private bool syncingPortText;

    public SettingsForm(Action<int> onPortApply)
    {
        this.onPortApply = onPortApply;

        // Clone so WinForms disposing Form.Icon (e.g. ShowInTaskbar toggles)
        // never tears down the shared tray brand icon.
        Icon = (Icon)TrayIcons.AppIcon.Clone();

        AutoScaleDimensions = new SizeF(7F, 15F);
        AutoScaleMode = AutoScaleMode.Font;
        Text = "SkeletonKey";
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimizeBox = true;
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = true;
        BackColor = Bg;
        ForeColor = TextPrimary;
        Font = new Font("Segoe UI", 9f);
        Padding = new Padding(28, 28, 28, 24);
        ClientSize = new Size(400, 520);
        MinimumSize = new Size(400, 520);

        var root = new TableLayoutPanel
        {
            ColumnCount = 1,
            Dock = DockStyle.Fill,
            BackColor = Bg,
            Padding = new Padding(0)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));

        var brandLabel = new Label
        {
            Text = "SKELETONKEY",
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            ForeColor = TextMuted,
            AutoSize = false,
            Dock = DockStyle.Fill,
            Height = 20,
            TextAlign = ContentAlignment.MiddleCenter
        };

        var versionLabel = new Label
        {
            Text = "v" + AppVersion.Display,
            Font = new Font("Segoe UI", 8f),
            ForeColor = TextMuted,
            AutoSize = false,
            Dock = DockStyle.Fill,
            Height = 18,
            TextAlign = ContentAlignment.MiddleCenter,
            Margin = new Padding(0, 0, 0, 10)
        };

        statusDot.Size = new Size(10, 10);
        statusDot.SizeMode = PictureBoxSizeMode.StretchImage;
        statusDot.Image = TrayIcons.CreateDotBitmap(StatusOrange, 32);
        statusDot.Margin = new Padding(0, 2, 6, 0);
        statusDot.BackColor = Color.Transparent;

        statusLabel.AutoSize = true;
        statusLabel.Font = new Font("Segoe UI", 11f, FontStyle.Bold);
        statusLabel.ForeColor = StatusOrange;
        statusLabel.Text = "Starting…";
        statusLabel.Margin = new Padding(0);
        statusLabel.BackColor = Color.Transparent;

        var pillInner = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            Margin = new Padding(0),
            Padding = new Padding(12, 6, 12, 6),
            Anchor = AnchorStyles.None
        };
        pillInner.Controls.Add(statusDot);
        pillInner.Controls.Add(statusLabel);

        statusPill.AutoSize = true;
        statusPill.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        statusPill.BackColor = BlendTint(StatusOrange);
        statusPill.Margin = new Padding(0);
        statusPill.Anchor = AnchorStyles.None;
        statusPill.Controls.Add(pillInner);

        var pillHost = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = false,
            Dock = DockStyle.Fill,
            Height = 44,
            BackColor = Color.Transparent,
            Padding = new Padding(0),
            Margin = new Padding(0, 0, 0, 16)
        };
        pillHost.Layout += (_, _) =>
        {
            statusPill.Left = Math.Max(0, (pillHost.ClientSize.Width - statusPill.Width) / 2);
            statusPill.Top = Math.Max(0, (pillHost.ClientSize.Height - statusPill.Height) / 2);
        };
        pillHost.Controls.Add(statusPill);

        var divider = new Panel
        {
            Height = 1,
            Dock = DockStyle.Fill,
            BackColor = DividerColor,
            Margin = new Padding(0, 0, 0, 16)
        };

        var portCard = new RoundedPanel
        {
            CornerRadius = 12,
            BackColor = CardBg,
            Dock = DockStyle.Fill,
            Padding = new Padding(16),
            Margin = new Padding(0, 0, 0, 8),
            Height = 96
        };

        var portCaption = new Label
        {
            Text = "Port",
            Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            ForeColor = TextMuted,
            AutoSize = false,
            Dock = DockStyle.Fill,
            Height = 20,
            TextAlign = ContentAlignment.MiddleCenter,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 8)
        };

        portBox.Dock = DockStyle.Fill;
        portBox.Font = new Font("Segoe UI", 11f);
        portBox.BackColor = FieldBg;
        portBox.ForeColor = TextPrimary;
        portBox.BorderStyle = BorderStyle.FixedSingle;
        portBox.Margin = new Padding(0, 0, 8, 0);
        portBox.Multiline = false;
        portBox.TextAlign = HorizontalAlignment.Left;
        portBox.TextChanged += OnPortTextChanged;

        portActionButton.Dock = DockStyle.Fill;
        portActionButton.Width = 88;
        portActionButton.Margin = new Padding(0);
        portActionButton.Cursor = Cursors.Hand;
        portActionButton.FlatStyle = FlatStyle.Flat;
        portActionButton.FlatAppearance.BorderSize = 0;
        portActionButton.Click += OnPortActionClicked;

        var portRow = new TableLayoutPanel
        {
            ColumnCount = 2,
            RowCount = 1,
            Dock = DockStyle.Fill,
            BackColor = Color.Transparent,
            Margin = new Padding(0),
            Height = 32
        };
        portRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        portRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 88F));
        portRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        portRow.Controls.Add(portBox, 0, 0);
        portRow.Controls.Add(portActionButton, 1, 0);

        var cardInner = new TableLayoutPanel
        {
            ColumnCount = 1,
            RowCount = 2,
            Dock = DockStyle.Fill,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        cardInner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        cardInner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        cardInner.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        cardInner.Controls.Add(portCaption, 0, 0);
        cardInner.Controls.Add(portRow, 0, 1);
        portCard.Controls.Add(cardInner);

        var hintLabel = new Label
        {
            Text = "Changing the port restarts the listener.",
            AutoSize = false,
            Dock = DockStyle.Fill,
            Height = 36,
            Font = new Font("Segoe UI", 8.5f),
            ForeColor = TextMuted,
            Margin = new Padding(0, 0, 0, 6)
        };

        uacLabel.Text = "UAC / Admin: Standard mode";
        uacLabel.AutoSize = false;
        uacLabel.Dock = DockStyle.Fill;
        uacLabel.Height = 36;
        uacLabel.Font = new Font("Segoe UI", 8.5f);
        uacLabel.ForeColor = TextMuted;
        uacLabel.Margin = new Padding(0, 0, 0, 14);

        StyleQuietButton(quitButton, "Quit");
        quitButton.Click += (_, _) => Application.Exit();
        quitButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;

        var quitRow = new Panel
        {
            Dock = DockStyle.Fill,
            Height = 32,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        quitRow.Controls.Add(quitButton);
        quitRow.Resize += (_, _) =>
        {
            quitButton.Top = 0;
            quitButton.Left = Math.Max(0, quitRow.ClientSize.Width - quitButton.Width);
        };

        void AddRow(Control control, SizeType type, float height)
        {
            root.RowStyles.Add(new RowStyle(type, height));
            root.Controls.Add(control, 0, root.RowCount);
            root.RowCount++;
        }

        AddRow(brandLabel, SizeType.Absolute, 20);
        AddRow(versionLabel, SizeType.Absolute, 28);
        AddRow(pillHost, SizeType.Absolute, 48);
        AddRow(divider, SizeType.Absolute, 17);
        AddRow(portCard, SizeType.Absolute, 100);
        AddRow(hintLabel, SizeType.Absolute, 40);
        AddRow(uacLabel, SizeType.Absolute, 50);
        AddRow(quitRow, SizeType.Percent, 100F);

        Controls.Add(root);

        MouseDown += (_, _) => ClearPortFocus();
        root.MouseDown += (_, _) => ClearPortFocus();
        AttachClearFocus(brandLabel);
        AttachClearFocus(versionLabel);
        AttachClearFocus(statusPill);
        AttachClearFocus(pillInner);
        AttachClearFocus(statusLabel);
        AttachClearFocus(statusDot);
        AttachClearFocus(pillHost);
        AttachClearFocus(divider);
        AttachClearFocus(portCard);
        AttachClearFocus(portCaption);
        AttachClearFocus(cardInner);
        AttachClearFocus(portRow);
        AttachClearFocus(hintLabel);
        AttachClearFocus(uacLabel);
        AttachClearFocus(quitRow);

        SetPortEditing(false);

        FormClosing += OnFormClosing;
        VisibleChanged += OnVisibleChanged;
        Shown += (_, _) =>
        {
            Text = "SkeletonKey";
            ClearPortFocus();
        };
    }

    /// <summary>
    /// Restore a normal, taskbar-visible window when opened from the tray.
    /// </summary>
    public void Present()
    {
        ShowInTaskbar = true;
        if (WindowState == FormWindowState.Minimized)
        {
            WindowState = FormWindowState.Normal;
        }
        Show();
        Activate();
        BringToFront();
        ClearPortFocus();
    }

    private void OnVisibleChanged(object? sender, EventArgs e)
    {
        if (Visible)
        {
            ShowInTaskbar = true;
            BeginInvoke(ClearPortFocus);
        }
    }

    private void OnPortTextChanged(object? sender, EventArgs e)
    {
        if (!syncingPortText && portEditing)
        {
            portDirty = true;
        }
    }

    private void OnPortActionClicked(object? sender, EventArgs e)
    {
        if (!portEditing)
        {
            SetPortEditing(true);
            portBox.Focus();
            portBox.SelectAll();
            return;
        }

        if (int.TryParse(portBox.Text.Trim(), out var port) && port is > 0 and <= 65535)
        {
            portDirty = false;
            Settings.SavePort(port);
            onPortApply(port);
            SetPortEditing(false);
            ClearPortFocus();
        }
        else
        {
            SystemSounds.Beep.Play();
        }
    }

    private void SetPortEditing(bool editing)
    {
        portEditing = editing;
        portBox.ReadOnly = !editing;
        portBox.TabStop = editing;
        portBox.Cursor = editing ? Cursors.IBeam : Cursors.Default;
        portBox.BackColor = editing ? FieldBg : Color.FromArgb(0x32, 0x32, 0x34);
        portBox.ForeColor = editing ? TextPrimary : TextMuted;

        if (editing)
        {
            portActionButton.Text = "Apply";
            portActionButton.BackColor = Accent;
            portActionButton.ForeColor = Color.White;
            portActionButton.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
            portActionButton.FlatAppearance.MouseOverBackColor = Color.FromArgb(0x48, 0xE0, 0x70);
            portActionButton.FlatAppearance.MouseDownBackColor = Color.FromArgb(0x28, 0xB8, 0x4C);
            portActionButton.FlatAppearance.BorderSize = 0;
        }
        else
        {
            portActionButton.Text = "Edit";
            portActionButton.BackColor = FieldBg;
            portActionButton.ForeColor = TextPrimary;
            portActionButton.Font = new Font("Segoe UI", 9f);
            portActionButton.FlatAppearance.MouseOverBackColor = DividerColor;
            portActionButton.FlatAppearance.MouseDownBackColor = CardBg;
            portActionButton.FlatAppearance.BorderSize = 1;
            portActionButton.FlatAppearance.BorderColor = DividerColor;
            portDirty = false;
        }
    }

    private void ClearPortFocus()
    {
        if (ActiveControl == portBox || portBox.Focused)
        {
            ActiveControl = null;
        }
    }

    private void AttachClearFocus(Control control)
    {
        control.MouseDown += (_, _) => ClearPortFocus();
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            if (portEditing)
            {
                SetPortEditing(false);
            }
            Hide();
            ShowInTaskbar = false;
        }
    }

    public void UpdateStatus(bool listening, int port, bool connected, bool capturing, string? error)
    {
        if (!portEditing || !portDirty || string.IsNullOrWhiteSpace(portBox.Text))
        {
            var portText = port.ToString();
            if (portBox.Text != portText)
            {
                syncingPortText = true;
                portBox.Text = portText;
                syncingPortText = false;
                portDirty = false;
            }
        }

        var color = !listening ? StatusRed : capturing ? StatusGreen : StatusOrange;

        var oldImage = statusDot.Image;
        statusDot.Image = TrayIcons.CreateDotBitmap(color, 32);
        oldImage?.Dispose();

        statusLabel.ForeColor = color;
        statusLabel.Text = error
            ?? (capturing ? "Capturing" : connected ? "Connected (idle)" : listening ? "Listening" : "Stopped");

        statusPill.BackColor = BlendTint(color);
        statusPill.Invalidate();
        statusPill.Parent?.PerformLayout();
    }

    public void UpdateUacStatus(bool serviceActive)
    {
        uacLabel.Text = serviceActive
            ? "UAC / Admin: Enabled (SYSTEM service)"
            : "UAC / Admin: Disabled (install service from tray menu)";
        uacLabel.ForeColor = serviceActive ? StatusGreen : TextMuted;
    }

    private static Color BlendTint(Color accent)
    {
        const float a = 0.14f;
        return Color.FromArgb(
            (int)(accent.R * a + Bg.R * (1 - a)),
            (int)(accent.G * a + Bg.G * (1 - a)),
            (int)(accent.B * a + Bg.B * (1 - a)));
    }

    private static void StyleQuietButton(Button button, string text)
    {
        button.Text = text;
        button.AutoSize = true;
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = 1;
        button.FlatAppearance.BorderColor = DividerColor;
        button.BackColor = FieldBg;
        button.ForeColor = TextPrimary;
        button.Font = new Font("Segoe UI", 8.5f);
        button.Padding = new Padding(12, 3, 12, 3);
        button.Margin = new Padding(0);
        button.Cursor = Cursors.Hand;
        button.FlatAppearance.MouseOverBackColor = DividerColor;
        button.FlatAppearance.MouseDownBackColor = CardBg;
    }

    private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        var diameter = radius * 2;
        var path = new GraphicsPath();
        if (diameter <= 0 || bounds.Width < diameter || bounds.Height < diameter)
        {
            path.AddRectangle(bounds);
            return path;
        }

        var arc = new Rectangle(bounds.Location, new Size(diameter, diameter));
        path.AddArc(arc, 180, 90);
        arc.X = bounds.Right - diameter;
        path.AddArc(arc, 270, 90);
        arc.Y = bounds.Bottom - diameter;
        path.AddArc(arc, 0, 90);
        arc.X = bounds.Left;
        path.AddArc(arc, 90, 90);
        path.CloseFigure();
        return path;
    }

    private sealed class RoundedPanel : Panel
    {
        public int CornerRadius { get; set; } = 12;

        public RoundedPanel()
        {
            DoubleBuffered = true;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var brush = new SolidBrush(Parent?.BackColor ?? Bg);
            e.Graphics.FillRectangle(brush, ClientRectangle);
            using var fill = new SolidBrush(BackColor);
            using var path = RoundedRect(ClientRectangle, CornerRadius);
            e.Graphics.FillPath(fill, path);
        }
    }
}
