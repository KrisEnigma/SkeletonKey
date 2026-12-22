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
    private const int LogicalClientWidth = 420;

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
    private readonly TableLayoutPanel root;
    private readonly RoundedPanel statusPill = new() { CornerRadius = 12 };
    private readonly TableLayoutPanel pillLayout;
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

        // Logical 96-DPI design; PerMonitorV2 + AutoScaleMode.Dpi scales the
        // whole layout (padding, margins, bounds, minimum sizes) to the monitor
        // DPI. Fonts are in points and render at the monitor DPI on their own.
        // IMPORTANT: AutoScaleDimensions/AutoScaleMode are set at the very end
        // of the constructor. Setting them earlier performs the DPI scale-up
        // immediately (before the controls exist), leaving every later
        // control at 96-DPI pixel sizes while fonts render at 200%.
        Text = "SkeletonKey";
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimizeBox = true;
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = true;
        BackColor = Bg;
        ForeColor = TextPrimary;
        Font = new Font("Segoe UI", 9f);
        Padding = new Padding(0);
        AutoSize = false;

        root = new TableLayoutPanel
        {
            ColumnCount = 1,
            RowCount = 8,
            AutoSize = false,
            Dock = DockStyle.Fill,
            BackColor = Bg,
            Padding = new Padding(24, 22, 24, 18),
            Margin = new Padding(0)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        for (var i = 0; i < 8; i++)
        {
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        }

        var brandLabel = new Label
        {
            Text = "SKELETONKEY",
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            ForeColor = TextMuted,
            AutoSize = true,
            Anchor = AnchorStyles.None,
            TextAlign = ContentAlignment.MiddleCenter,
            Margin = new Padding(0, 0, 0, 2)
        };

        var versionLabel = new Label
        {
            Text = "v" + AppVersion.Display,
            Font = new Font("Segoe UI", 8f),
            ForeColor = TextMuted,
            AutoSize = true,
            Anchor = AnchorStyles.None,
            TextAlign = ContentAlignment.MiddleCenter,
            Margin = new Padding(0, 0, 0, 10)
        };

        statusDot.Size = new Size(10, 10);
        statusDot.SizeMode = PictureBoxSizeMode.StretchImage;
        statusDot.Image = TrayIcons.CreateDotBitmap(StatusOrange, 32);
        statusDot.Margin = new Padding(0, 0, 7, 0);
        statusDot.Anchor = AnchorStyles.None;
        statusDot.BackColor = Color.Transparent;

        statusLabel.AutoSize = true;
        statusLabel.Font = new Font("Segoe UI", 11f, FontStyle.Bold);
        statusLabel.ForeColor = StatusOrange;
        statusLabel.Text = "Starting…";
        statusLabel.Margin = new Padding(0);
        statusLabel.Anchor = AnchorStyles.Left;
        statusLabel.BackColor = Color.Transparent;

        // AutoSize table (not a nested FlowLayoutPanel) keeps the pill tight
        // around the dot + label and lets it grow when the status text changes.
        pillLayout = new TableLayoutPanel
        {
            ColumnCount = 2,
            RowCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            BorderStyle = BorderStyle.None,
            CellBorderStyle = TableLayoutPanelCellBorderStyle.None,
            Margin = new Padding(0),
            Padding = new Padding(14, 6, 14, 6)
        };
        pillLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        pillLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        pillLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        pillLayout.Controls.Add(statusDot, 0, 0);
        pillLayout.Controls.Add(statusLabel, 1, 0);

        statusPill.AutoSize = true;
        statusPill.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        statusPill.BorderStyle = BorderStyle.None;
        // Square HWND stays form-colored; only the rounded path uses the tint.
        statusPill.BackColor = Bg;
        statusPill.FillColor = BlendTint(StatusOrange);
        statusPill.Margin = new Padding(0, 0, 0, 14);
        statusPill.Padding = new Padding(0);
        statusPill.Anchor = AnchorStyles.None;
        statusPill.Controls.Add(pillLayout);

        var divider = new Panel
        {
            Height = 1,
            Dock = DockStyle.Fill,
            BackColor = DividerColor,
            Margin = new Padding(0, 0, 0, 14),
            MinimumSize = new Size(0, 1)
        };

        var portCard = new TableLayoutPanel
        {
            ColumnCount = 1,
            RowCount = 2,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Anchor = AnchorStyles.Left | AnchorStyles.Right,
            BackColor = CardBg,
            Padding = new Padding(16, 14, 16, 16),
            Margin = new Padding(0, 0, 0, 10)
        };
        portCard.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        portCard.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        portCard.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var portCaption = new Label
        {
            Text = "Port",
            Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            ForeColor = TextMuted,
            AutoSize = true,
            Anchor = AnchorStyles.None,
            TextAlign = ContentAlignment.MiddleCenter,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 8)
        };

        portBox.Dock = DockStyle.Fill;
        portBox.AutoSize = false;
        portBox.Font = new Font("Segoe UI", 10f);
        portBox.BackColor = FieldBg;
        portBox.ForeColor = TextPrimary;
        portBox.BorderStyle = BorderStyle.FixedSingle;
        portBox.Margin = new Padding(0, 0, 8, 0);
        portBox.Multiline = false;
        portBox.TextAlign = HorizontalAlignment.Left;
        portBox.MinimumSize = new Size(0, 34);
        portBox.Size = new Size(220, 34);
        portBox.TextChanged += OnPortTextChanged;

        portActionButton.AutoSize = false;
        portActionButton.Size = new Size(96, 34);
        portActionButton.MinimumSize = new Size(96, 34);
        portActionButton.Dock = DockStyle.Fill;
        portActionButton.Margin = new Padding(0);
        portActionButton.Cursor = Cursors.Hand;
        portActionButton.FlatStyle = FlatStyle.Flat;
        portActionButton.FlatAppearance.BorderSize = 0;
        portActionButton.Click += OnPortActionClicked;

        var portRow = new TableLayoutPanel
        {
            ColumnCount = 2,
            RowCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill,
            BackColor = Color.Transparent,
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        portRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        portRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        portRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        portRow.Controls.Add(portBox, 0, 0);
        portRow.Controls.Add(portActionButton, 1, 0);

        portCard.Controls.Add(portCaption, 0, 0);
        portCard.Controls.Add(portRow, 0, 1);

        var hintLabel = new Label
        {
            Text = "Changing the port restarts the listener.",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Font = new Font("Segoe UI", 8.5f),
            ForeColor = TextMuted,
            Margin = new Padding(0, 0, 0, 8)
        };

        uacLabel.Text = "UAC / Admin: Standard mode";
        uacLabel.AutoSize = true;
        uacLabel.Anchor = AnchorStyles.Left;
        uacLabel.Font = new Font("Segoe UI", 8.5f);
        uacLabel.ForeColor = TextMuted;
        uacLabel.Margin = new Padding(0, 0, 0, 12);

        StyleQuietButton(quitButton, "Quit");
        quitButton.Click += (_, _) => Application.Exit();
        quitButton.Anchor = AnchorStyles.Right;

        root.Controls.Add(brandLabel, 0, 0);
        root.Controls.Add(versionLabel, 0, 1);
        root.Controls.Add(statusPill, 0, 2);
        root.Controls.Add(divider, 0, 3);
        root.Controls.Add(portCard, 0, 4);
        root.Controls.Add(hintLabel, 0, 5);
        root.Controls.Add(uacLabel, 0, 6);
        root.Controls.Add(quitButton, 0, 7);

        Controls.Add(root);

        // Fixed logical width; height follows the measured content below.
        ClientSize = new Size(LogicalClientWidth, 100);

        // Scale only now that the full control tree exists (see note above).
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        FitHeightToContent();

        MouseDown += (_, _) => ClearPortFocus();
        root.MouseDown += (_, _) => ClearPortFocus();
        AttachClearFocus(brandLabel);
        AttachClearFocus(versionLabel);
        AttachClearFocus(statusPill);
        AttachClearFocus(pillLayout);
        AttachClearFocus(statusLabel);
        AttachClearFocus(statusDot);
        AttachClearFocus(divider);
        AttachClearFocus(portCard);
        AttachClearFocus(portCaption);
        AttachClearFocus(portRow);
        AttachClearFocus(hintLabel);
        AttachClearFocus(uacLabel);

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

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        var width = (int)Math.Round(LogicalClientWidth * e.DeviceDpiNew / 96f);
        if (ClientSize.Width != width)
        {
            ClientSize = new Size(width, ClientSize.Height);
        }
        FitHeightToContent();
    }

    private void FitHeightToContent()
    {
        root.PerformLayout();
        var width = ClientSize.Width;
        var preferred = root.GetPreferredSize(new Size(width, 0));
        if (ClientSize.Height != preferred.Height)
        {
            ClientSize = new Size(width, preferred.Height);
        }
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

        statusPill.FillColor = BlendTint(color);
        statusPill.Invalidate();
        statusLabel.Parent?.PerformLayout();
        statusPill.PerformLayout();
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
        button.AutoSizeMode = AutoSizeMode.GrowAndShrink;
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
        public RoundedPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            DoubleBuffered = true;
            BorderStyle = BorderStyle.None;
        }

        public int CornerRadius { get; set; } = 12;

        public Color FillColor { get; set; } = Bg;

        public override Size GetPreferredSize(Size proposedSize)
        {
            if (Controls.Count == 0)
            {
                return base.GetPreferredSize(proposedSize);
            }

            var child = Controls[0];
            var childSize = child.AutoSize
                ? child.GetPreferredSize(Size.Empty)
                : child.Size;
            return new Size(
                childSize.Width + Padding.Horizontal,
                childSize.Height + Padding.Vertical);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            var backdrop = Parent?.BackColor ?? Bg;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            using var backdropBrush = new SolidBrush(backdrop);
            e.Graphics.FillRectangle(backdropBrush, ClientRectangle);
            var radius = Math.Max(1, (int)Math.Round(CornerRadius * DeviceDpi / 96f));
            var bounds = ClientRectangle;
            if (bounds.Width > 1 && bounds.Height > 1)
            {
                bounds.Width -= 1;
                bounds.Height -= 1;
            }
            using var fill = new SolidBrush(FillColor);
            using var path = RoundedRect(bounds, radius);
            e.Graphics.FillPath(fill, path);
        }
    }
}
