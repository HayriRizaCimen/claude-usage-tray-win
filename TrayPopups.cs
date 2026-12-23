using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace ClaudeUsageTray;

internal sealed record UiSnapshot(
    string Plan,
    string Email,
    UsageSnapshot? Usage,
    string? StatusText,
    bool IsWarning,
    DateTimeOffset? LastUpdated,
    int PollMinutes,
    bool StartupEnabled,
    string IconStyle,
    Color CustomBg,
    Color CustomFg,
    bool AutoRenewToken);

internal static class PopupTheme
{
    public static readonly Color Bg = Color.FromArgb(26, 26, 26);
    public static readonly Color CardBg = Color.FromArgb(35, 35, 35);
    public static readonly Color Border = Color.FromArgb(56, 56, 56);
    public static readonly Color Divider = Color.FromArgb(46, 46, 46);
    public static readonly Color HoverBg = Color.FromArgb(46, 46, 46);
    public static readonly Color ExitHoverBg = Color.FromArgb(62, 34, 36);
    public static readonly Color TrackBg = Color.FromArgb(54, 54, 54);

    public static readonly Color TextPrimary = Color.FromArgb(245, 245, 245);
    public static readonly Color TextSecondary = Color.FromArgb(182, 182, 182);
    public static readonly Color TextMuted = Color.FromArgb(132, 132, 132);
    public static readonly Color TextDanger = Color.FromArgb(255, 118, 118);

    public static readonly Color AccentNormal = Color.FromArgb(255, 232, 60);
    public static readonly Color AccentWarn = Color.FromArgb(255, 170, 70);
    public static readonly Color AccentCrit = Color.FromArgb(255, 105, 105);
    public static readonly Color AccentIdle = Color.FromArgb(150, 150, 150);

    public static readonly Color PillActiveBg = Color.FromArgb(56, 48, 26);
    public static readonly Color PillActiveBorder = Color.FromArgb(118, 100, 46);
    public static readonly Color ToggleOffBg = Color.FromArgb(66, 66, 66);
    public static readonly Color ToggleKnob = Color.FromArgb(242, 242, 242);

    // Classic Segoe UI has the sharpest ClearType hinting on 96 DPI (1080p) displays.
    public static readonly string UiFontName = "Segoe UI";

    public const TextFormatFlags MeasureFlags =
        TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;

    public const TextFormatFlags BaseFlags = MeasureFlags | TextFormatFlags.EndEllipsis;

    public static Color UsageColor(double? pct) => pct switch
    {
        null => AccentIdle,
        >= 85 => AccentCrit,
        >= 60 => AccentWarn,
        _ => AccentNormal
    };

    public static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
        if (d <= 0.5f) { path.AddRectangle(r); return path; }
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static void FillRoundedRect(Graphics g, Brush brush, RectangleF r, float radius)
    {
        using var path = RoundedRect(r, radius);
        g.FillPath(brush, path);
    }

    public static void DrawRoundedRect(Graphics g, Pen pen, RectangleF r, float radius)
    {
        using var path = RoundedRect(r, radius);
        g.DrawPath(pen, path);
    }

    public static void ApplyWin11Chrome(IntPtr hwnd)
    {
        try
        {
            int dark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
            int corner = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(hwnd, 33, ref corner, sizeof(int)); // DWMWA_WINDOW_CORNER_PREFERENCE
        }
        catch { /* graceful fallback on Windows 10 */ }
    }

    public static Point PositionNearTray(Size popupSize, Point anchor)
    {
        var wa = Screen.FromPoint(anchor).WorkingArea;
        int margin = 8;
        int x = anchor.X - popupSize.Width / 2;
        x = Math.Clamp(x, wa.Left + margin, Math.Max(wa.Left + margin, wa.Right - popupSize.Width - margin));

        int y = anchor.Y >= wa.Top + wa.Height / 2
            ? wa.Bottom - popupSize.Height - margin
            : wa.Top + margin;
        y = Math.Clamp(y, wa.Top + margin, Math.Max(wa.Top + margin, wa.Bottom - popupSize.Height - margin));
        return new Point(x, y);
    }

    private static Color Blend(Color c, Color bg, float amount) => Color.FromArgb(
        (int)(c.R * amount + bg.R * (1 - amount)),
        (int)(c.G * amount + bg.G * (1 - amount)),
        (int)(c.B * amount + bg.B * (1 - amount)));

    /// <summary>
    /// Draws label, percent, reset time and bar. The primary row (5h session) is larger with a thick bar;
    /// the secondary row (weekly) is thinner and dimmed unless it reaches the warning level.
    /// </summary>
    public static void DrawUsageRow(
        Graphics g, int x, int y, int w, float s, Color surfaceBg,
        string label, double? pct, DateTimeOffset? resetsAt,
        Font labelFont, Font pctFont, Font metaFont, bool primary)
    {
        using var bigLabel = primary ? new Font(UiFontName, 9.5f, FontStyle.Bold) : null;
        using var bigPct = primary ? new Font(UiFontName, 12f, FontStyle.Bold) : null;
        labelFont = bigLabel ?? labelFont;
        pctFont = bigPct ?? pctFont;

        string pctText = pct is double v ? $"{Math.Round(v):0}%" : "—";
        string resetText = FormatRemaining(resetsAt);
        Color accent = UsageColor(pct);
        if (!primary && pct is null or < 60) accent = Blend(accent, surfaceBg, 0.65f);

        int textH = (int)Math.Round((primary ? 22 : 18) * s);
        TextRenderer.DrawText(g, label, labelFont, new Rectangle(x, y, w / 2, textH), primary ? TextPrimary : TextSecondary, surfaceBg,
            BaseFlags | TextFormatFlags.VerticalCenter);

        string metaStr = resetText == "—" ? "" : $" · {resetText}";
        var maxSz = new Size(int.MaxValue, int.MaxValue);
        int metaW = metaStr.Length > 0 ? TextRenderer.MeasureText(g, metaStr, metaFont, maxSz, MeasureFlags).Width : 0;
        int pctW = TextRenderer.MeasureText(g, pctText, pctFont, maxSz, MeasureFlags).Width;

        int pctX = x + w - metaW - pctW;
        TextRenderer.DrawText(g, pctText, pctFont, new Rectangle(pctX, y, pctW + 4, textH), accent, surfaceBg,
            MeasureFlags | TextFormatFlags.VerticalCenter);
        if (metaStr.Length > 0)
        {
            TextRenderer.DrawText(g, metaStr, metaFont, new Rectangle(pctX + pctW, y, metaW + 4, textH), TextMuted, surfaceBg,
                MeasureFlags | TextFormatFlags.VerticalCenter);
        }

        // Crisp rounded progress bar
        int barY = y + (int)Math.Round((primary ? 24 : 20) * s);
        float barH = (float)Math.Round((primary ? 9f : 3f) * s);
        var trackRect = new RectangleF(x, barY, w, barH);
        using var bTrack = new SolidBrush(TrackBg);
        FillRoundedRect(g, bTrack, trackRect, barH / 2f);

        if (pct is double p && p > 0.2)
        {
            float fillW = Math.Max(barH, (float)(Math.Clamp(p, 0, 100) / 100.0) * w);
            var fillRect = new RectangleF(x, barY, fillW, barH);
            using var bFill = new SolidBrush(accent);
            FillRoundedRect(g, bFill, fillRect, barH / 2f);
        }
    }

    public static void DrawStatusLine(Graphics g, int x, int y, int w, int h, float s, Color surfaceBg, UiSnapshot data, Font font)
    {
        string text = data.StatusText is not null
            ? data.StatusText
            : (data.LastUpdated is { } dt ? $"Updated {dt:HH:mm}" : "Loading…");

        int textX = x;
        if (data.IsWarning)
        {
            float iconSz = 11f * s;
            float iconY = y + (h - iconSz) / 2f;
            DrawWarningIcon(g, x, iconY, iconSz, AccentWarn);
            textX += (int)Math.Round(iconSz + 6f * s);
        }

        Color fg = data.IsWarning ? AccentWarn : TextMuted;
        TextRenderer.DrawText(g, text, font, new Rectangle(textX, y, Math.Max(10, w - (textX - x)), h), fg, surfaceBg,
            BaseFlags | TextFormatFlags.VerticalCenter);
    }

    // --- Crisp custom vector icons (never relies on broken Unicode font glyphs) ---

    public static void DrawRefreshIcon(Graphics g, float cx, float cy, float r, Color color, float s)
    {
        using var pen = new Pen(color, Math.Max(1.35f, 1.45f * s))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        var rect = new RectangleF(cx - r, cy - r, r * 2f, r * 2f);
        float head = 2.4f * s;

        // Top arc: from upper-right (322 deg) counter-clockwise over the top to left (175 deg)
        g.DrawArc(pen, rect, 175f, 147f);
        // Downward chevron arrowhead at the left tip (175 deg)
        float lx = cx - r;
        float ly = cy + r * 0.08f;
        g.DrawLines(pen, new[]
        {
            new PointF(lx - head, ly - head * 0.85f),
            new PointF(lx, ly + head * 0.35f),
            new PointF(lx + head, ly - head * 0.85f)
        });

        // Bottom arc: from lower-left (142 deg) counter-clockwise under the bottom to right (355 deg / -5 deg)
        g.DrawArc(pen, rect, -5f, 147f);
        // Upward chevron arrowhead at the right tip (-5 deg)
        float rx = cx + r;
        float ry = cy - r * 0.08f;
        g.DrawLines(pen, new[]
        {
            new PointF(rx - head, ry + head * 0.85f),
            new PointF(rx, ry - head * 0.35f),
            new PointF(rx + head, ry + head * 0.85f)
        });
    }

    public static void DrawStartupIcon(Graphics g, float cx, float cy, float r, Color color, float s)
    {
        // Minimal power symbol (open circle + top vertical stem)
        using var pen = new Pen(color, Math.Max(1.35f, 1.45f * s))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };
        var rect = new RectangleF(cx - r, cy - r + 0.6f * s, r * 2f, r * 2f);
        g.DrawArc(pen, rect, -52f, 284f);
        g.DrawLine(pen, cx, cy - r - 0.8f * s, cx, cy - 0.3f * s);
    }

    public static void DrawCloseIcon(Graphics g, float cx, float cy, float r, Color color, float s)
    {
        using var pen = new Pen(color, Math.Max(1.35f, 1.45f * s))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };
        float d = r * 0.78f;
        g.DrawLine(pen, cx - d, cy - d, cx + d, cy + d);
        g.DrawLine(pen, cx + d, cy - d, cx - d, cy + d);
    }

    public static void DrawWarningIcon(Graphics g, float x, float y, float sz, Color color)
    {
        using var pen = new Pen(color, Math.Max(1.2f, sz * 0.11f))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        var pts = new[]
        {
            new PointF(x + sz * 0.5f, y + sz * 0.08f),
            new PointF(x + sz * 0.94f, y + sz * 0.88f),
            new PointF(x + sz * 0.06f, y + sz * 0.88f)
        };
        g.DrawPolygon(pen, pts);
        g.DrawLine(pen, x + sz * 0.5f, y + sz * 0.36f, x + sz * 0.5f, y + sz * 0.60f);
        using var b = new SolidBrush(color);
        float dot = Math.Max(1.3f, sz * 0.12f);
        g.FillEllipse(b, x + sz * 0.5f - dot / 2f, y + sz * 0.71f - dot / 2f, dot, dot);
    }

    public static string FormatRemaining(DateTimeOffset? resetsAt)
    {
        if (resetsAt is not { } r) return "—";
        var left = r - DateTimeOffset.UtcNow;
        if (left <= TimeSpan.Zero) return "now";
        if (left.TotalDays >= 1) return $"{(int)left.TotalDays}d {left.Hours}h";
        if (left.TotalHours >= 1) return $"{(int)left.TotalHours}h {left.Minutes}m";
        return $"{Math.Max(1, left.Minutes)}m";
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}

/// <summary>Minimal dark hover card shown above the tray icon without stealing focus.</summary>
internal sealed class HoverCardForm : Form
{
    private UiSnapshot? _data;

    public HoverCardForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        BackColor = PopupTheme.Bg;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000000 | 0x00000080 | 0x00000008; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        PopupTheme.ApplyWin11Chrome(Handle);
    }

    public void ShowAt(Point anchor, UiSnapshot data)
    {
        _data = data;
        UpdateSize();
        Location = PopupTheme.PositionNearTray(Size, anchor);
        if (!Visible) Show();
        Invalidate();
    }

    public void RefreshData(UiSnapshot data)
    {
        _data = data;
        if (!Visible) return;
        UpdateSize();
        Invalidate();
    }

    /// <summary>Renders the card off-screen with the given data (used by --preview-hover).</summary>
    public Bitmap RenderPreview(UiSnapshot data)
    {
        _data = data;
        UpdateSize();
        var bmp = new Bitmap(Width, Height);
        using var g = Graphics.FromImage(bmp);
        OnPaint(new PaintEventArgs(g, new Rectangle(Point.Empty, Size)));
        return bmp;
    }

    private void UpdateSize()
    {
        float s = DeviceDpi / 96f;
        int w = (int)Math.Round(236 * s);
        int h = _data?.Usage is not null ? (int)Math.Round(119 * s) : (int)Math.Round(44 * s);
        if (Size.Width != w || Size.Height != h) Size = new Size(w, h);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(PopupTheme.Bg);

        float s = DeviceDpi / 96f;
        using (var pen = new Pen(PopupTheme.Border, 1f))
            g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);

        if (_data is null) return;

        int pad = (int)Math.Round(12 * s);
        int contentW = Width - pad * 2;

        using var labelFont = new Font(PopupTheme.UiFontName, 9f, FontStyle.Regular);
        using var pctFont = new Font(PopupTheme.UiFontName, 9f, FontStyle.Bold);
        using var metaFont = new Font(PopupTheme.UiFontName, 8.5f, FontStyle.Regular);

        if (_data.Usage is { } u)
        {
            PopupTheme.DrawUsageRow(g, pad, pad, contentW, s, PopupTheme.Bg, "5h session", u.SessionPercent, u.SessionResetsAt, labelFont, pctFont, metaFont, primary: true);
            PopupTheme.DrawUsageRow(g, pad, pad + (int)Math.Round(43 * s), contentW, s, PopupTheme.Bg, "Weekly", u.WeeklyPercent, u.WeeklyResetsAt, labelFont, pctFont, metaFont, primary: false);
            PopupTheme.DrawStatusLine(g, pad, pad + (int)Math.Round(76 * s), contentW, (int)Math.Round(18 * s), s, PopupTheme.Bg, _data, metaFont);
        }
        else
        {
            PopupTheme.DrawStatusLine(g, pad, 0, contentW, Height, s, PopupTheme.Bg, _data, labelFont);
        }
    }
}

/// <summary>Modern minimal Windows 11 dark right-click flyout.</summary>
internal sealed class TrayMenuForm : Form
{
    private readonly Action _onRefreshNow;
    private readonly Action<int> _onSelectInterval;
    private readonly Action<string> _onSelectIconStyle;
    private readonly Action<string> _onPickColor;
    private readonly Action _onToggleStartup;
    private readonly Action _onToggleAutoRenew;
    private readonly Action _onExit;

    private UiSnapshot? _data;
    private string? _hoverId;

    private readonly Dictionary<string, Rectangle> _hitRects = new();
    private Rectangle _intervalRow;   // mouse wheel over this row adjusts the interval by 1 minute
    private int _wheelAccum;

    public TrayMenuForm(Action onRefreshNow, Action<int> onSelectInterval, Action<string> onSelectIconStyle, Action<string> onPickColor, Action onToggleStartup, Action onToggleAutoRenew, Action onExit)
    {
        _onRefreshNow = onRefreshNow;
        _onSelectInterval = onSelectInterval;
        _onSelectIconStyle = onSelectIconStyle;
        _onPickColor = onPickColor;
        _onToggleStartup = onToggleStartup;
        _onToggleAutoRenew = onToggleAutoRenew;
        _onExit = onExit;

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        KeyPreview = true;
        BackColor = PopupTheme.Bg;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x00000080 | 0x00000008; // WS_EX_TOOLWINDOW | WS_EX_TOPMOST
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        PopupTheme.ApplyWin11Chrome(Handle);
    }

    public void ShowAt(Point anchor, UiSnapshot data)
    {
        _data = data;
        _hoverId = null;
        UpdateSize();
        Location = PopupTheme.PositionNearTray(Size, anchor);
        Show();
        NativeMethods.SetForegroundWindow(Handle);
        Activate();
        Invalidate();
    }

    public void RefreshData(UiSnapshot data)
    {
        _data = data;
        if (!Visible) return;
        UpdateSize();
        Invalidate();
    }

    private void UpdateSize()
    {
        float s = DeviceDpi / 96f;
        int w = (int)Math.Round(268 * s);
        int usageH = _data?.Usage is not null ? 113 : 42;
        int h = (int)Math.Round((60 + usageH + 158 + 38 + 38 + 34) * s);
        Size = new Size(w, h);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        Hide();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape)
        {
            Hide();
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        string? hit = HitTest(e.Location);
        if (hit != _hoverId)
        {
            _hoverId = hit;
            Cursor = hit is not null ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_data is null || !_intervalRow.Contains(e.Location)) return;
        if (e is HandledMouseEventArgs h) h.Handled = true;

        // Accumulate so precision touchpads (small deltas) step once per full notch.
        _wheelAccum += e.Delta;
        int steps = _wheelAccum / 120;
        if (steps == 0) return;
        _wheelAccum -= steps * 120;

        int next = Math.Clamp(_data.PollMinutes + steps, TrayContext.MinPollMinutes, TrayContext.MaxPollMinutes);
        if (next != _data.PollMinutes) _onSelectInterval(next);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoverId is not null)
        {
            _hoverId = null;
            Cursor = Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        string? hit = HitTest(e.Location);
        if (hit is null) return;

        switch (hit)
        {
            case "refresh":
                Hide();
                _onRefreshNow();
                break;
            case "startup":
                _onToggleStartup();
                break;
            case "autorenew":
                _onToggleAutoRenew();
                break;
            case "exit":
                Hide();
                _onExit();
                break;
            case "int_up":
                if (_data!.PollMinutes < TrayContext.MaxPollMinutes) _onSelectInterval(_data.PollMinutes + 1);
                break;
            case "int_down":
                if (_data!.PollMinutes > TrayContext.MinPollMinutes) _onSelectInterval(_data.PollMinutes - 1);
                break;
            case "style_light":
                _onSelectIconStyle("light");
                break;
            case "style_dark":
                _onSelectIconStyle("dark");
                break;
            case "style_custom":
                _onSelectIconStyle("custom");
                break;
            case "color_bg":
                Hide();
                _onPickColor("bg");
                break;
            case "color_fg":
                Hide();
                _onPickColor("fg");
                break;
        }
    }

    /// <summary>Renders the menu off-screen with the given data (used by --preview-menu).</summary>
    public Bitmap RenderPreview(UiSnapshot data)
    {
        _data = data;
        UpdateSize();
        var bmp = new Bitmap(Width, Height);
        using var g = Graphics.FromImage(bmp);
        OnPaint(new PaintEventArgs(g, new Rectangle(Point.Empty, Size)));
        return bmp;
    }

    private static void DrawArrow(Graphics g, Rectangle r, bool up, float s, Color color)
    {
        float cx = r.X + r.Width / 2f, cy = r.Y + r.Height / 2f;
        float hw = 3.5f * s, hh = 2.2f * s;
        PointF[] tri = up
            ? [new(cx - hw, cy + hh), new(cx + hw, cy + hh), new(cx, cy - hh)]
            : [new(cx - hw, cy - hh), new(cx + hw, cy - hh), new(cx, cy + hh)];
        using var b = new SolidBrush(color);
        g.FillPolygon(b, tri);
    }

    private string? HitTest(Point pt)
    {
        foreach (var kv in _hitRects)
            if (kv.Value.Contains(pt)) return kv.Key;
        return null;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(PopupTheme.Bg);

        _hitRects.Clear();
        float s = DeviceDpi / 96f;

        using (var pen = new Pen(PopupTheme.Border, 1f))
            g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);

        if (_data is null) return;

        int pad = (int)Math.Round(12 * s);
        int contentW = Width - pad * 2;
        int y = pad;

        using var planFont = new Font(PopupTheme.UiFontName, 10f, FontStyle.Bold);
        using var emailFont = new Font(PopupTheme.UiFontName, 8.5f, FontStyle.Regular);
        using var labelFont = new Font(PopupTheme.UiFontName, 9f, FontStyle.Regular);
        using var pctFont = new Font(PopupTheme.UiFontName, 9f, FontStyle.Bold);
        using var actionFont = new Font(PopupTheme.UiFontName, 9f, FontStyle.Regular);
        using var pillFont = new Font(PopupTheme.UiFontName, 8.5f, FontStyle.Bold);

        // 1. Header: Plan + Email
        int planH = (int)Math.Round(20 * s);
        int emailH = (int)Math.Round(17 * s);
        TextRenderer.DrawText(g, _data.Plan, planFont, new Rectangle(pad, y, contentW, planH),
            PopupTheme.TextPrimary, PopupTheme.Bg, PopupTheme.BaseFlags | TextFormatFlags.VerticalCenter);
        y += planH;
        TextRenderer.DrawText(g, _data.Email, emailFont, new Rectangle(pad, y, contentW, emailH),
            PopupTheme.TextMuted, PopupTheme.Bg, PopupTheme.BaseFlags | TextFormatFlags.VerticalCenter);
        y += emailH + (int)Math.Round(10 * s);

        // 2. Inner Usage Card
        int cardH = _data.Usage is not null ? (int)Math.Round(107 * s) : (int)Math.Round(38 * s);
        var cardRect = new RectangleF(pad, y, contentW, cardH);
        using (var bCard = new SolidBrush(PopupTheme.CardBg))
            PopupTheme.FillRoundedRect(g, bCard, cardRect, 7f * s);

        int innerPad = (int)Math.Round(10 * s);
        int innerW = contentW - innerPad * 2;
        if (_data.Usage is { } u)
        {
            PopupTheme.DrawUsageRow(g, pad + innerPad, y + (int)Math.Round(8 * s), innerW, s, PopupTheme.CardBg,
                "5h session", u.SessionPercent, u.SessionResetsAt, labelFont, pctFont, emailFont, primary: true);
            PopupTheme.DrawUsageRow(g, pad + innerPad, y + (int)Math.Round(51 * s), innerW, s, PopupTheme.CardBg,
                "Weekly", u.WeeklyPercent, u.WeeklyResetsAt, labelFont, pctFont, emailFont, primary: false);
            PopupTheme.DrawStatusLine(g, pad + innerPad, y + (int)Math.Round(83 * s), innerW, (int)Math.Round(18 * s),
                s, PopupTheme.CardBg, _data, emailFont);
        }
        else
        {
            PopupTheme.DrawStatusLine(g, pad + innerPad, y, innerW, cardH, s, PopupTheme.CardBg, _data, labelFont);
        }

        y += cardH + (int)Math.Round(10 * s);

        // 3. Interval stepper: [ 10 min | ▲▼ ] — arrows or mouse wheel change it by 1 minute.
        int rowH = (int)Math.Round(32 * s);
        _intervalRow = new Rectangle(pad, y, Width - 2 * pad, rowH);
        TextRenderer.DrawText(g, "Interval", actionFont,
            new Rectangle(pad + (int)Math.Round(6 * s), y, (int)Math.Round(90 * s), rowH),
            PopupTheme.TextSecondary, PopupTheme.Bg, PopupTheme.BaseFlags | TextFormatFlags.VerticalCenter);

        int pillH = (int)Math.Round(24 * s);
        int pillGap = (int)Math.Round(4 * s);
        int boxW = (int)Math.Round(96 * s);
        int arrowW = (int)Math.Round(22 * s);
        var box = new Rectangle(Width - pad - boxW, y + (rowH - pillH) / 2, boxW, pillH);
        var upRect = new Rectangle(box.Right - arrowW, box.Y, arrowW, box.Height / 2);
        var downRect = new Rectangle(box.Right - arrowW, box.Y + box.Height / 2, arrowW, box.Height - box.Height / 2);
        _hitRects["int_up"] = upRect;
        _hitRects["int_down"] = downRect;

        using (var bBox = new SolidBrush(PopupTheme.CardBg))
            PopupTheme.FillRoundedRect(g, bBox, box, 5f * s);
        g.SetClip(box);
        foreach (var (id, r) in new[] { ("int_up", upRect), ("int_down", downRect) })
            if (_hoverId == id)
                using (var bHov = new SolidBrush(PopupTheme.HoverBg)) g.FillRectangle(bHov, r);
        g.ResetClip();
        using (var pBox = new Pen(PopupTheme.PillActiveBorder, 1f))
        {
            PopupTheme.DrawRoundedRect(g, pBox, new RectangleF(box.X + 0.5f, box.Y + 0.5f, box.Width - 1f, box.Height - 1f), 5f * s);
            g.DrawLine(pBox, upRect.X, box.Y + 1, upRect.X, box.Bottom - 2);
        }
        using (var pMid = new Pen(PopupTheme.Divider, 1f))
            g.DrawLine(pMid, upRect.X + 1, downRect.Y, box.Right - 2, downRect.Y);

        var valueRect = new Rectangle(box.X, box.Y, box.Width - arrowW, box.Height);
        TextRenderer.DrawText(g, $"{_data.PollMinutes} min", pillFont, valueRect, PopupTheme.AccentNormal, PopupTheme.CardBg,
            PopupTheme.BaseFlags | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

        bool canUp = _data.PollMinutes < TrayContext.MaxPollMinutes;
        bool canDown = _data.PollMinutes > TrayContext.MinPollMinutes;
        DrawArrow(g, upRect, up: true, s, !canUp ? PopupTheme.TextMuted : _hoverId == "int_up" ? PopupTheme.TextPrimary : PopupTheme.TextSecondary);
        DrawArrow(g, downRect, up: false, s, !canDown ? PopupTheme.TextMuted : _hoverId == "int_down" ? PopupTheme.TextPrimary : PopupTheme.TextSecondary);

        y += rowH + (int)Math.Round(6 * s);

        // 3b. Tray icon style pills (Dark | Light | Custom)
        TextRenderer.DrawText(g, "Tray icon", actionFont,
            new Rectangle(pad + (int)Math.Round(6 * s), y, (int)Math.Round(90 * s), rowH),
            PopupTheme.TextSecondary, PopupTheme.Bg, PopupTheme.BaseFlags | TextFormatFlags.VerticalCenter);
        int stylePillW = (int)Math.Round(52 * s);
        int sx = Width - pad - (stylePillW * 3 + pillGap * 2);
        int sy = y + (rowH - pillH) / 2;
        foreach (var (styleId, label) in new[] { ("dark", "Dark"), ("light", "Light"), ("custom", "Custom") })
        {
            string id = $"style_{styleId}";
            var pr = new Rectangle(sx, sy, stylePillW, pillH);
            _hitRects[id] = pr;
            bool active = _data.IconStyle == styleId;
            bool hovered = _hoverId == id;
            Color bg = active ? PopupTheme.PillActiveBg : hovered ? PopupTheme.HoverBg : PopupTheme.CardBg;
            Color fg = active ? PopupTheme.AccentNormal : PopupTheme.TextSecondary;
            using (var bBg = new SolidBrush(bg))
                PopupTheme.FillRoundedRect(g, bBg, pr, 5f * s);
            if (active)
            {
                using var pBorder = new Pen(PopupTheme.PillActiveBorder, 1f);
                PopupTheme.DrawRoundedRect(g, pBorder, new RectangleF(pr.X + 0.5f, pr.Y + 0.5f, pr.Width - 1f, pr.Height - 1f), 5f * s);
            }
            TextRenderer.DrawText(g, label, pillFont, pr, fg, bg,
                PopupTheme.BaseFlags | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            sx += stylePillW + pillGap;
        }
        y += rowH + (int)Math.Round(6 * s);

        // 3c. Custom colors: click a swatch to pick background / text RGB.
        TextRenderer.DrawText(g, "Colors", actionFont,
            new Rectangle(pad + (int)Math.Round(6 * s), y, (int)Math.Round(90 * s), rowH),
            PopupTheme.TextSecondary, PopupTheme.Bg, PopupTheme.BaseFlags | TextFormatFlags.VerticalCenter);
        int swW = (int)Math.Round(80 * s);
        int cx0 = Width - pad - (swW * 2 + pillGap);
        foreach (var (cid, label, col) in new[] { ("color_bg", "Back", _data.CustomBg), ("color_fg", "Text", _data.CustomFg) })
        {
            var pr = new Rectangle(cx0, sy + rowH + (int)Math.Round(6 * s), swW, pillH);
            _hitRects[cid] = pr;
            bool hovered = _hoverId == cid;
            using (var bBg = new SolidBrush(hovered ? PopupTheme.HoverBg : PopupTheme.CardBg))
                PopupTheme.FillRoundedRect(g, bBg, pr, 5f * s);
            int sw = (int)Math.Round(14 * s);
            var swr = new Rectangle(pr.X + (int)Math.Round(6 * s), pr.Y + (pr.Height - sw) / 2, sw, sw);
            using (var bSw = new SolidBrush(col)) g.FillRectangle(bSw, swr);
            using (var pSw = new Pen(PopupTheme.Border, 1f)) g.DrawRectangle(pSw, swr);
            var tr = new Rectangle(swr.Right + (int)Math.Round(4 * s), pr.Y, pr.Right - swr.Right - (int)Math.Round(4 * s), pr.Height);
            TextRenderer.DrawText(g, label, pillFont, tr, PopupTheme.TextSecondary, hovered ? PopupTheme.HoverBg : PopupTheme.CardBg,
                PopupTheme.BaseFlags | TextFormatFlags.VerticalCenter);
            cx0 += swW + pillGap;
        }
        y += rowH + (int)Math.Round(6 * s);

        // Divider
        using (var pDiv = new Pen(PopupTheme.Divider, 1f))
            g.DrawLine(pDiv, pad, y, Width - pad, y);
        y += (int)Math.Round(6 * s);

        // 4. Refresh Now
        DrawActionRow(g, "refresh", pad, y, contentW, rowH, s, "Refresh Now", actionFont,
            PopupTheme.TextPrimary, PopupTheme.HoverBg,
            (cx, cy, c) => PopupTheme.DrawRefreshIcon(g, cx, cy, 5.5f * s, c, s));
        y += rowH + (int)Math.Round(2 * s);

        // 5. Run at Startup (with modern mini toggle switch)
        DrawActionRow(g, "startup", pad, y, contentW, rowH, s, "Run at Startup", actionFont,
            PopupTheme.TextPrimary, PopupTheme.HoverBg,
            (cx, cy, c) => PopupTheme.DrawStartupIcon(g, cx, cy, 5.3f * s, c, s));
        DrawToggle(g, Width - pad - 36f * s, y + (rowH - 16f * s) / 2f, 28f * s, 16f * s, _data.StartupEnabled);
        y += rowH + (int)Math.Round(2 * s);

        // 5b. Auto-renew Token: renews an expired login token with the refresh token (no need to open Claude Code).
        DrawActionRow(g, "autorenew", pad, y, contentW, rowH, s, "Auto-renew Token", actionFont,
            PopupTheme.TextPrimary, PopupTheme.HoverBg,
            (cx, cy, c) => PopupTheme.DrawRefreshIcon(g, cx, cy, 5.5f * s, c, s));
        DrawToggle(g, Width - pad - 36f * s, y + (rowH - 16f * s) / 2f, 28f * s, 16f * s, _data.AutoRenewToken);
        y += rowH + (int)Math.Round(6 * s);

        // Divider
        using (var pDiv = new Pen(PopupTheme.Divider, 1f))
            g.DrawLine(pDiv, pad, y, Width - pad, y);
        y += (int)Math.Round(6 * s);

        // 6. Exit
        bool exitHover = _hoverId == "exit";
        Color exitFg = exitHover ? PopupTheme.TextDanger : PopupTheme.TextSecondary;
        DrawActionRow(g, "exit", pad, y, contentW, rowH, s, "Exit", actionFont,
            exitFg, PopupTheme.ExitHoverBg,
            (cx, cy, c) => PopupTheme.DrawCloseIcon(g, cx, cy, 5.2f * s, c, s));
    }

    private void DrawActionRow(
        Graphics g, string id, int x, int y, int w, int h, float s,
        string text, Font font, Color fg, Color hoverBg, Action<float, float, Color> drawIcon)
    {
        var r = new Rectangle(x, y, w, h);
        _hitRects[id] = r;

        bool hovered = _hoverId == id;
        Color rowBg = hovered ? hoverBg : PopupTheme.Bg;
        if (hovered)
        {
            using var bHover = new SolidBrush(hoverBg);
            PopupTheme.FillRoundedRect(g, bHover, r, 6f * s);
        }

        drawIcon(x + 15f * s, y + h / 2f, fg);
        int textX = x + (int)Math.Round(30 * s);
        TextRenderer.DrawText(g, text, font, new Rectangle(textX, y, w - (textX - x) - (int)Math.Round(8 * s), h),
            fg, rowBg, PopupTheme.BaseFlags | TextFormatFlags.VerticalCenter);
    }

    private static void DrawToggle(Graphics g, float x, float y, float w, float h, bool on)
    {
        var track = new RectangleF(x, y, w, h);
        using (var bTrack = new SolidBrush(on ? PopupTheme.AccentNormal : PopupTheme.ToggleOffBg))
            PopupTheme.FillRoundedRect(g, bTrack, track, h / 2f);

        float pad = h * 0.16f;
        float knobD = h - pad * 2f;
        float kx = on ? x + w - knobD - pad : x + pad;
        using var bKnob = new SolidBrush(on ? PopupTheme.Bg : PopupTheme.ToggleKnob);
        g.FillEllipse(bKnob, kx, y + pad, knobD, knobD);
    }
}
