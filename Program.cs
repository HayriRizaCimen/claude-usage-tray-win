// Claude Usage Tray — shows Claude usage (5-hour session and weekly) in the Windows system tray.
// Data is fetched only from api.anthropic.com using the OAuth token in ~/.claude/.credentials.json.
// When "Auto-renew Token" is on, an expired token is renewed with the refresh token and written back to that file.

using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace ClaudeUsageTray;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // --preview out.png ["Font" ...] : renders sample icons to a PNG and exits. No network requests.
        if (args.Length >= 2 && args[0] == "--preview")
        {
            Preview.WritePng(args[1], args[2..]);
            return;
        }

        // --preview-menu / --preview-hover out.png [minutes] : renders the right-click menu or the hover card
        // with sample data to a PNG and exits.
        if (args.Length >= 2 && args[0] is "--preview-menu" or "--preview-hover")
        {
            int mins = args.Length > 2 && int.TryParse(args[2], out var m) ? m : 10;
            var now = DateTimeOffset.UtcNow;
            var snap = new UiSnapshot("Claude Pro", "user@example.com",
                new UsageSnapshot(17, now.AddHours(1).AddMinutes(8), 31, now.AddDays(5).AddHours(1)),
                null, false, DateTimeOffset.Now, mins, true, "dark", Color.Black, Color.Yellow, true);
            if (args[0] == "--preview-hover")
            {
                using var card = new HoverCardForm();
                using var cardBmp = card.RenderPreview(snap);
                cardBmp.Save(args[1], System.Drawing.Imaging.ImageFormat.Png);
                return;
            }
            using var form = new TrayMenuForm(() => { }, _ => { }, _ => { }, _ => { }, () => { }, () => { }, () => { });
            using var bmp = form.RenderPreview(snap);
            bmp.Save(args[1], System.Drawing.Imaging.ImageFormat.Png);
            return;
        }

        // --demo 17 31 : runs in the tray with fake values. No network requests; can run alongside the real app.
        UsageSnapshot? demo = null;
        if (args.Length >= 1 && args[0] == "--demo")
        {
            double s = args.Length > 1 && double.TryParse(args[1], CultureInfo.InvariantCulture, out var a) ? a : 17;
            double w = args.Length > 2 && double.TryParse(args[2], CultureInfo.InvariantCulture, out var b) ? b : 31;
            var now = DateTimeOffset.UtcNow;
            demo = new UsageSnapshot(s, now.AddHours(1).AddMinutes(8), w, now.AddDays(5).AddHours(1));
        }

        // --font "Name" : changes the digit font (to compare fonts side by side in demo mode).
        int fi = Array.IndexOf(args, "--font");
        string? fontName = fi >= 0 && fi + 1 < args.Length ? args[fi + 1] : null;
        if (fontName is not null) TrayTile.DigitFont = TrayTile.PickFont(fontName, "Segoe UI");

        string mutexName = demo is null ? @"Local\ClaudeUsageTray.SingleInstance"
                                        : @"Local\ClaudeUsageTray.Demo." + (fontName ?? "default");
        using var mutex = new Mutex(true, mutexName, out bool isNew);
        if (!isNew) return; // already running

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new TrayContext(demo));
    }
}

internal sealed record UsageSnapshot(
    double? SessionPercent, DateTimeOffset? SessionResetsAt,
    double? WeeklyPercent, DateTimeOffset? WeeklyResetsAt);

internal sealed class TrayContext : ApplicationContext
{
    private const string AppName = "ClaudeUsageTray";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const int MinPollMinutes = 1, MaxPollMinutes = 60; // pills offer 5/10/15; mouse wheel sets any value in range
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ManualCooldown = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan IdleThreshold = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MinSpinnerTime = TimeSpan.FromMilliseconds(700);

    // Colors: dark tile; digits yellow normally, orange on warning, red when critical.
    internal static readonly Color TileBg = Color.FromArgb(30, 30, 30);
    internal static readonly Color DigitNormal = Color.FromArgb(255, 232, 60);   // bright yellow
    private static readonly Color DigitWarning = Color.FromArgb(255, 170, 70);   // bright orange
    internal static readonly Color DigitCritical = Color.FromArgb(255, 105, 105); // bright red
    internal static readonly Color CriticalBg = Color.FromArgb(215, 45, 45);     // red band, white digits
    internal static readonly Color LightBg = Color.FromArgb(245, 245, 245);
    internal static readonly Color LightFg = Color.FromArgb(15, 15, 15);
    private static readonly Color DigitIdle = Color.FromArgb(150, 150, 150);

    private readonly TrayTile _tile;
    private readonly HoverCardForm _hoverCard = new();
    private readonly TrayMenuForm _menuForm;
    private readonly System.Windows.Forms.Timer _hoverTimer;
    private readonly System.Windows.Forms.Timer _pollTimer;
    private readonly System.Windows.Forms.Timer _tooltipTimer;
    private readonly System.Windows.Forms.Timer _spinTimer;
    private readonly UsageClient _client = new();

    private int _pollMinutes = 10;
    private string _iconStyle = "dark"; // "dark" (default) = dark tile, colored digits; "light" = white tile, black digits; "custom" = user RGB
    private Color _customBg = Color.FromArgb(30, 30, 30);
    private Color _customFg = Color.FromArgb(255, 232, 60);
    private UsageSnapshot? _last;
    private string? _error;
    private DateTimeOffset? _lastUpdated;
    private DateTimeOffset _lastAttempt = DateTimeOffset.MinValue;
    private DateTimeOffset _rateLimitedUntil = DateTimeOffset.MinValue;
    private int _rateLimitStreak;
    private bool _sessionLocked;
    private bool _deferredRefresh;
    private bool _busy;
    private float _spinAngle;
    private Point _hoverAnchor;
    private long _hoverFirstTick;
    private long _hoverLastTick;
    private readonly UsageSnapshot? _demo;

    private TimeSpan PollInterval => TimeSpan.FromMinutes(_pollMinutes);

    public TrayContext(UsageSnapshot? demo = null)
    {
        _demo = demo;

        // Restore cached usage, poll interval, and any active 429 cooldown so restarts don't trigger 429s.
        if (_demo is null && LocalCache.Load() is { } cached)
        {
            if (cached.PollMinutes is >= MinPollMinutes and <= MaxPollMinutes) _pollMinutes = cached.PollMinutes;
            if (cached.IconTheme is "light" or "dark" or "custom") _iconStyle = cached.IconTheme;
            if (cached.CustomBg is int cb) _customBg = Color.FromArgb(255, Color.FromArgb(cb));
            if (cached.CustomFg is int cf) _customFg = Color.FromArgb(255, Color.FromArgb(cf));
            if (cached.AutoRenewToken is bool ar) _client.AutoRenew = ar;
            if (cached.Snapshot is not null)
            {
                _last = cached.Snapshot;
                _lastUpdated = cached.LastUpdated;
            }
            if (cached.RateLimitedUntil > DateTimeOffset.UtcNow)
            {
                _rateLimitedUntil = cached.RateLimitedUntil;
                _rateLimitStreak = Math.Max(1, cached.RateLimitStreak);
                _error = "Rate limited (429)";
            }
        }

        _menuForm = new TrayMenuForm(
            onRefreshNow: () => _ = RefreshAsync(manual: true, force: true),
            onSelectInterval: SetPollMinutes,
            onSelectIconStyle: SetIconStyle,
            onPickColor: PickCustomColor,
            onToggleStartup: ToggleStartup,
            onToggleAutoRenew: ToggleAutoRenew,
            onExit: ExitThread);

        _hoverTimer = new System.Windows.Forms.Timer { Interval = 100 };
        _hoverTimer.Tick += OnHoverTimerTick;

        _tile = new TrayTile(OnTileClick, OnTileMouseMove);

        _pollTimer = new System.Windows.Forms.Timer { Interval = (int)PollInterval.TotalMilliseconds };
        _pollTimer.Tick += async (_, _) => await RefreshAsync(manual: false);

        // Updates tooltip text every minute and resumes any refresh deferred while the PC was idle.
        _tooltipTimer = new System.Windows.Forms.Timer { Interval = 60_000 };
        _tooltipTimer.Tick += async (_, _) =>
        {
            UpdateTooltip();
            if (_deferredRefresh && !_sessionLocked && !_busy &&
                NativeMethods.GetIdleTime() < TimeSpan.FromMinutes(2) &&
                DateTimeOffset.UtcNow >= _rateLimitedUntil)
            {
                _deferredRefresh = false;
                await RefreshAsync(manual: false);
            }
        };
        _tooltipTimer.Start();

        // The spinner runs only while a refresh is in progress.
        _spinTimer = new System.Windows.Forms.Timer { Interval = 70 };
        _spinTimer.Tick += (_, _) =>
        {
            _spinAngle = (_spinAngle + 30f) % 360f;
            var (sbg, sfg) = _iconStyle switch
            {
                "light" => (LightBg, LightFg),
                "custom" => (_customBg, _customFg),
                _ => (TileBg, DigitNormal),
            };
            _tile.DrawSpinner(sbg, sfg, _spinAngle);
        };

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;

        Render();

        if (_demo is not null)
        {
            _pollTimer.Start();
            _ = RefreshAsync(manual: false);
        }
        else if (DateTimeOffset.UtcNow < _rateLimitedUntil)
        {
            SchedulePoll(_rateLimitedUntil - DateTimeOffset.UtcNow);
        }
        else if (_last is not null && _lastUpdated is { } updated && DateTimeOffset.UtcNow - updated < PollInterval)
        {
            var remaining = PollInterval - (DateTimeOffset.UtcNow - updated);
            SchedulePoll(remaining < TimeSpan.FromSeconds(15) ? TimeSpan.FromSeconds(15) : remaining);
        }
        else
        {
            _pollTimer.Start();
            _ = RefreshAsync(manual: false);
        }
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e) { if (!_busy) Render(); }
    private void OnDisplaySettingsChanged(object? sender, EventArgs e) { if (!_busy) Render(); }

    private async void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock)
        {
            _sessionLocked = true;
        }
        else if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            _sessionLocked = false;
            bool stale = _lastUpdated is null || DateTimeOffset.UtcNow - _lastUpdated.Value >= PollInterval;
            if ((_deferredRefresh || stale) && DateTimeOffset.UtcNow >= _rateLimitedUntil)
            {
                _deferredRefresh = false;
                await RefreshAsync(manual: false);
            }
        }
    }

    private void SetIconStyle(string style)
    {
        if (style is not ("light" or "dark" or "custom") || style == _iconStyle) return;
        _iconStyle = style;
        SaveCache();
        if (!_busy) Render();
        RefreshOpenPopups();
    }

    private void PickCustomColor(string which)
    {
        using var dlg = new ColorDialog { FullOpen = true, AnyColor = true, Color = which == "bg" ? _customBg : _customFg };
        if (dlg.ShowDialog() != DialogResult.OK) return;
        if (which == "bg") _customBg = dlg.Color; else _customFg = dlg.Color;
        _iconStyle = "custom";
        SaveCache();
        if (!_busy) Render();
        RefreshOpenPopups();
    }

    private void SetPollMinutes(int minutes)
    {
        minutes = Math.Clamp(minutes, MinPollMinutes, MaxPollMinutes);
        if (minutes == _pollMinutes) return;
        _pollMinutes = minutes;
        if (DateTimeOffset.UtcNow >= _rateLimitedUntil)
            SchedulePoll(PollInterval);
        SaveCache();
        RefreshOpenPopups();
    }

    private void OnTileMouseMove(object? sender, MouseEventArgs e)
    {
        if (_menuForm.Visible || Control.MouseButtons != MouseButtons.None) return;
        long now = Environment.TickCount64;
        if (!_hoverTimer.Enabled && !_hoverCard.Visible)
        {
            _hoverAnchor = Cursor.Position;
            _hoverFirstTick = now;
            _hoverLastTick = now;
            _hoverTimer.Start();
        }
        else
        {
            _hoverLastTick = now;
        }
    }

    private void OnHoverTimerTick(object? sender, EventArgs e)
    {
        if (_menuForm.Visible || Control.MouseButtons != MouseButtons.None)
        {
            HideHoverCard();
            return;
        }

        var pos = Cursor.Position;
        int dx = pos.X - _hoverAnchor.X;
        int dy = pos.Y - _hoverAnchor.Y;
        int distSq = dx * dx + dy * dy;

        if (_hoverCard.Visible)
        {
            if (distSq > 28 * 28 && !_hoverCard.Bounds.Contains(pos))
                HideHoverCard();
        }
        else
        {
            long now = Environment.TickCount64;
            if (now - _hoverLastTick > 350 || distSq > 24 * 24)
            {
                _hoverTimer.Stop();
            }
            else if (now - _hoverFirstTick >= 180)
            {
                _hoverCard.ShowAt(_hoverAnchor, BuildUiSnapshot());
            }
        }
    }

    private void HideHoverCard()
    {
        _hoverTimer.Stop();
        if (_hoverCard.Visible) _hoverCard.Hide();
    }

    private async void OnTileClick(object? sender, MouseEventArgs e)
    {
        HideHoverCard();
        if (e.Button == MouseButtons.Left)
        {
            await RefreshAsync(manual: true);
        }
        else if (e.Button == MouseButtons.Right)
        {
            _menuForm.ShowAt(Cursor.Position, BuildUiSnapshot());
        }
    }

    private async Task RefreshAsync(bool manual, bool force = false)
    {
        if (_busy) return;
        var now = DateTimeOffset.UtcNow;

        if (_demo is null && !force)
        {
            if (now < _rateLimitedUntil)
            {
                UpdateTooltip();
                return;
            }
            if (manual && now - _lastAttempt < ManualCooldown) return;
            if (!manual && (_sessionLocked || NativeMethods.GetIdleTime() >= IdleThreshold))
            {
                _deferredRefresh = true;
                return;
            }
        }

        _busy = true;
        _deferredRefresh = false;
        _lastAttempt = now;
        RefreshOpenPopups();
        _spinTimer.Start();

        try
        {
            // Show the spinner for at least ~0.7 s so it is noticeable.
            var fetch = _demo is null ? _client.FetchAsync() : Task.FromResult(_demo);
            await Task.WhenAll(fetch, Task.Delay(MinSpinnerTime)).ContinueWith(_ => { });
            _last = await fetch;
            _error = null;
            _lastUpdated = DateTimeOffset.Now;
            _rateLimitStreak = 0;
            _rateLimitedUntil = DateTimeOffset.MinValue;
            SchedulePoll(AddJitter(PollInterval));
            SaveCache();
        }
        catch (Exception ex)
        {
            _error = ex is UsageException ue ? ue.Message : "Connection error";
            if (ex is UsageException { RateLimited: true } rle)
            {
                _rateLimitStreak++;
                // Exponential backoff: 5m -> 10m -> 20m -> 30m, honoring server Retry-After if longer.
                int expMins = Math.Min(30, 5 * (1 << Math.Min(_rateLimitStreak - 1, 3)));
                var delay = TimeSpan.FromMinutes(expMins);
                if (rle.RetryAfter is { } ra && ra > delay)
                    delay = ra > TimeSpan.FromMinutes(60) ? TimeSpan.FromMinutes(60) : ra;
                delay = AddJitter(delay);
                _rateLimitedUntil = DateTimeOffset.UtcNow + delay;
                SchedulePoll(delay);
                SaveCache();
            }
            else
            {
                SchedulePoll(RetryInterval);
            }
        }
        finally
        {
            _spinTimer.Stop();
            _busy = false;
            Render();
            MemoryHelper.Trim();
        }
    }

    private static TimeSpan AddJitter(TimeSpan baseDelay) =>
        baseDelay + TimeSpan.FromSeconds(Random.Shared.Next(10, 40));

    private void SchedulePoll(TimeSpan interval)
    {
        int ms = (int)Math.Clamp(interval.TotalMilliseconds, 10_000, int.MaxValue);
        _pollTimer.Stop();
        _pollTimer.Interval = ms;
        _pollTimer.Start();
    }

    private void SaveCache()
    {
        if (_demo is not null) return;
        LocalCache.Save(new CachedState(_last, _lastUpdated, _rateLimitedUntil, _rateLimitStreak, _pollMinutes, _iconStyle, _customBg.ToArgb(), _customFg.ToArgb(), _client.AutoRenew));
    }

    private void Render()
    {
        if (_last is null)
        {
            var only = (_error != null ? "!" : "–", _error != null ? DigitCritical : DigitIdle);
            if (_iconStyle == "light") only = (only.Item1, LightFg);
            else if (_iconStyle == "custom") only = (only.Item1, _customFg);
            _tile.DrawLines(CurrentBg(), only);
        }
        else
        {
            // Top line: 5-hour, bottom line: weekly — each with its own threshold color.
            var top = Line(_last.SessionPercent);
            var bottom = Line(_last.WeeklyPercent);
            if (_error != null)
            {
                // Last fetch failed: keep the old numbers but gray them out so stale data is obvious.
                top = (top.Item1, DigitIdle);
                bottom = (bottom.Item1, DigitIdle);
            }
            else if (_iconStyle == "light")
            {
                top = (top.Item1, LightFg);
                bottom = (bottom.Item1, LightFg);
            }
            else if (_iconStyle == "custom")
            {
                top = (top.Item1, _customFg);
                bottom = (bottom.Item1, _customFg);
            }
            _tile.DrawLines(CurrentBg(), top, bottom);
        }
        UpdateTooltip();
    }

    private Color CurrentBg() => _iconStyle switch { "light" => LightBg, "custom" => _customBg, _ => TileBg };

    internal static (string, Color) Line(double? pct)
    {
        if (pct is not double p) return ("–", DigitIdle);
        string text = ((int)Math.Round(Math.Clamp(p, 0, 100))).ToString(CultureInfo.InvariantCulture);
        Color fg = p >= 85 ? DigitCritical : p >= 60 ? DigitWarning : DigitNormal;
        return (text, fg);
    }

    private UiSnapshot BuildUiSnapshot()
    {
        var info = AccountInfo.Read();
        string plan = (info.Plan ?? "Claude") + (_demo is null ? "" : " (demo)");
        string email = info.Email ?? "(email not found)";

        string? status = _busy ? "Updating…" : _error;
        bool isWarning = !_busy && _error is not null;
        if (isWarning && DateTimeOffset.UtcNow < _rateLimitedUntil)
            status = $"Rate limited (~{Remaining(_rateLimitedUntil)})";

        return new UiSnapshot(plan, email, _last, status, isWarning, _lastUpdated, _pollMinutes, IsStartupEnabled(), _iconStyle, _customBg, _customFg, _client.AutoRenew);
    }

    private void RefreshOpenPopups()
    {
        if (!_hoverCard.Visible && !_menuForm.Visible) return;
        var snap = BuildUiSnapshot();
        if (_hoverCard.Visible) _hoverCard.RefreshData(snap);
        if (_menuForm.Visible) _menuForm.RefreshData(snap);
    }

    private void UpdateTooltip() => RefreshOpenPopups();

    private static string Pct(double? p) => p is double v ? $"{Math.Round(v):0}%" : "—";

    private static string Remaining(DateTimeOffset? resetsAt)
    {
        if (resetsAt is not { } r) return "—";
        var left = r - DateTimeOffset.UtcNow;
        if (left <= TimeSpan.Zero) return "now";
        if (left.TotalDays >= 1) return $"{(int)left.TotalDays}d {left.Hours}h";
        if (left.TotalHours >= 1) return $"{(int)left.TotalHours}h {left.Minutes}m";
        return $"{Math.Max(1, left.Minutes)}m";
    }

    // --- Run at Windows startup -----------------------------------------------------------

    private static bool IsStartupEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(AppName) is string;
    }

    private void ToggleAutoRenew()
    {
        _client.AutoRenew = !_client.AutoRenew;
        SaveCache();
        RefreshOpenPopups();
        // Turning it on while the token is expired: renew and fetch right away.
        if (_client.AutoRenew && _error is not null && _error.StartsWith("Token")) _ = RefreshAsync(manual: true, force: true);
    }

    private void ToggleStartup()
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
        if (IsStartupEnabled())
        {
            key.DeleteValue(AppName, throwOnMissingValue: false);
        }
        else
        {
            string exe = Environment.ProcessPath ?? Application.ExecutablePath;
            key.SetValue(AppName, $"\"{exe}\"");
        }
        RefreshOpenPopups();
    }

    protected override void ExitThreadCore()
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        _hoverTimer.Dispose();
        _hoverCard.Dispose();
        _menuForm.Dispose();
        _pollTimer.Dispose();
        _tooltipTimer.Dispose();
        _spinTimer.Dispose();
        _tile.Dispose();
        _client.Dispose();
        base.ExitThreadCore();
    }
}

/// <summary>Tray icon: dark rounded tile with digits filling the tile, or a spinner.</summary>
internal sealed class TrayTile : IDisposable
{
    /// <summary>Digit font chosen with --font; null (default) draws the built-in pixel digits.</summary>
    public static FontFamily? DigitFont { get; set; }

    /// <summary>Used for symbols and for tile sizes where the pixel digits don't fit well.</summary>
    private static readonly FontFamily FallbackFont = PickFont("Segoe UI Semibold", "Segoe UI", "Arial");

    // Hand-drawn digits, one string per pixel row. Scaled fonts turn into gray smudges at this size.
    // Two heights: the 6 px set leaves a 1 px margin on a 16 px tile, the 7 px set is for tiles with more room.
    private static readonly string[][] PixelDigits6 =
    [
        [".##.", "#..#", "#..#", "#..#", "#..#", ".##."], // 0
        [".#.", "##.", ".#.", ".#.", ".#.", "###"],       // 1
        [".##.", "#..#", "...#", "..#.", ".#..", "####"], // 2
        ["###.", "...#", ".##.", "...#", "...#", "###."], // 3
        ["#..#", "#..#", "#..#", "####", "...#", "...#"], // 4 (open top, so the extra weight does not fill it in)
        ["####", "#...", "###.", "...#", "...#", "###."], // 5
        [".##.", "#...", "###.", "#..#", "#..#", ".##."], // 6
        ["####", "...#", "..#.", "..#.", ".#..", ".#.."], // 7
        [".##.", "#..#", ".##.", "#..#", "#..#", ".##."], // 8
        [".##.", "#..#", "#..#", ".###", "...#", ".##."], // 9
    ];
    private static readonly string[][] PixelDigits7 =
    [
        [".##.", "#..#", "#..#", "#..#", "#..#", "#..#", ".##."], // 0
        [".#.", "##.", ".#.", ".#.", ".#.", ".#.", "###"],        // 1
        [".##.", "#..#", "...#", "..#.", ".#..", "#...", "####"], // 2
        ["###.", "...#", "...#", ".##.", "...#", "...#", "###."], // 3
        ["#..#", "#..#", "#..#", "####", "...#", "...#", "...#"], // 4
        ["####", "#...", "###.", "...#", "...#", "#..#", ".##."], // 5
        [".##.", "#...", "#...", "###.", "#..#", "#..#", ".##."], // 6
        ["####", "...#", "...#", "..#.", "..#.", ".#..", ".#.."], // 7
        [".##.", "#..#", "#..#", ".##.", "#..#", "#..#", ".##."], // 8
        [".##.", "#..#", "#..#", ".###", "...#", "...#", ".##."], // 9
    ];

    /// <summary>
    /// Extra stroke weight for the pixel digits: opacity of the column added to the right of each stroke.
    /// 0 = thin, 255 = strokes twice as thick (which starts to fill in 0, 6 and 8).
    /// </summary>
    private const int PixelWeightAlpha = 89;

    private readonly NotifyIcon _icon;
    private IntPtr _handle = IntPtr.Zero;

    public TrayTile(MouseEventHandler onClick, MouseEventHandler onMove)
    {
        _icon = new NotifyIcon { Text = "", Visible = true };
        _icon.MouseClick += onClick;
        _icon.MouseMove += onMove;
    }

    public string Text { set => _icon.Text = value; }

    public static FontFamily PickFont(params string[] names)
    {
        foreach (var name in names)
        {
            try { return new FontFamily(name); } catch (ArgumentException) { }
        }
        return FontFamily.GenericSansSerif;
    }

    public void DrawLines(Color background, params (string Text, Color Color)[] lines) =>
        SetBitmap(RenderLines(SystemInformation.SmallIconSize, background, DigitFont, lines));

    public void DrawSpinner(Color background, Color color, float angle) =>
        SetBitmap(RenderSpinner(SystemInformation.SmallIconSize, background, color, angle));

    /// <summary>
    /// Draws 1 or 2 lines stacked. No top/bottom padding: digits span the full tile height,
    /// with a small gap between the two lines. All lines use the same scale.
    /// A null font draws the built-in pixel digits.
    /// </summary>
    public static Bitmap RenderLines(Size size, Color background, FontFamily? font, (string Text, Color Color)[] lines)
    {
        if (font is null && RenderPixelLines(size, background, lines) is { } pixel) return pixel;
        font ??= FallbackFont;

        var bmp = NewCanvas(size, background, out var g);
        using (g)
        {
            int n = lines.Length;
            float padX = Math.Max(1f, size.Width / 16f);
            // The gap must start and end on whole pixels. A 1 px gap on a 16 px tile put both edges on half pixels,
            // so anti-aliasing filled it and the digits looked joined. Keeping (height - gap) even avoids that.
            int gap = 0;
            if (n > 1)
            {
                gap = Math.Max(1, (int)Math.Round(size.Height / 16f));
                if ((size.Height - gap) % 2 != 0) gap++;
            }
            float bandH = n == 1 ? size.Height * 0.78f : (size.Height - gap * (n - 1)) / (float)n;
            float maxW = size.Width - 2 * padX;

            var paths = new GraphicsPath[n];
            try
            {
                float scale = float.MaxValue;
                for (int i = 0; i < n; i++)
                {
                    paths[i] = new GraphicsPath();
                    paths[i].AddString(lines[i].Text, font, (int)FontStyle.Regular, 100f, PointF.Empty, StringFormat.GenericTypographic);
                    var b = paths[i].GetBounds();
                    if (b.Width > 0 && b.Height > 0)
                        scale = Math.Min(scale, Math.Min(maxW / b.Width, bandH / b.Height));
                }

                if (scale != float.MaxValue)
                {
                    for (int i = 0; i < n; i++)
                    {
                        var b = paths[i].GetBounds();
                        float cy = n == 1 ? size.Height / 2f : i * (bandH + gap) + bandH / 2f;
                        using var m = new Matrix();
                        m.Translate(size.Width / 2f, cy);
                        m.Scale(scale, scale);
                        m.Translate(-(b.X + b.Width / 2f), -(b.Y + b.Height / 2f));
                        paths[i].Transform(m);
                        Color fg = lines[i].Color;
                        if (fg == TrayContext.DigitCritical)
                        {
                            FillCriticalBand(g, size, i, n);
                            fg = Color.White;
                        }
                        using var brush = new SolidBrush(fg);
                        g.FillPath(brush, paths[i]);
                    }
                }
            }
            finally
            {
                foreach (var p in paths) p?.Dispose();
            }
        }
        return bmp;
    }

    /// <summary>
    /// Draws two lines of digits with the pixel font at a whole-number scale, so every edge is sharp.
    /// Returns null for other text, or when the digits would fill too little of the tile (e.g. 24 px icons).
    /// </summary>
    private static Bitmap? RenderPixelLines(Size size, Color background, (string Text, Color Color)[] lines)
    {
        if (lines.Length != 2 || lines.Any(l => l.Text.Length == 0 || l.Text.Any(c => c is < '0' or > '9'))) return null;

        // Glyph widths are the same in both sets.
        static int WidthOf(string text, int spacing = 1) =>
            text.Sum(c => PixelDigits7[c - '0'][0].Length) + (text.Length - 1) * spacing;

        // Rows needed per scale step: two lines, 2 px between them, and 1 px at the top and bottom edges.
        int maxScaleX = size.Width / lines.Max(l => WidthOf(l.Text));
        int scale7 = Math.Min(size.Height / (2 * 7 + 4), maxScaleX);
        int scale6 = Math.Min(size.Height / (2 * 6 + 4), maxScaleX);
        bool use7 = 7 * scale7 >= 6 * scale6;
        var digits = use7 ? PixelDigits7 : PixelDigits6;
        int rows = use7 ? 7 : 6;
        int scale = use7 ? scale7 : scale6;
        int digitH = rows * scale;
        if (scale < 1 || digitH < size.Height / 2 * 0.7f) return null;

        // The extra weight needs one more column per digit. "100" has no room for it on a 16 px tile, so it stays thin.
        bool weighted = lines.All(l => (WidthOf(l.Text, 2) + 1) * scale <= size.Width - 2 * scale);
        int spacing = weighted ? 2 : 1;

        var bmp = NewCanvas(size, background, out var g);
        using (g)
        {
            for (int i = 0; i < 2; i++)
            {
                Color fg = lines[i].Color;
                if (fg == TrayContext.DigitCritical)
                {
                    FillCriticalBand(g, size, i, 2);
                    fg = Color.White;
                }

                // Both lines sit 1 px (scaled) away from the middle.
                int gap = 2 * scale;
                int top = (size.Height - 2 * digitH - gap) / 2 + i * (digitH + gap);
                // Center the solid strokes only: counting the faint weight column made the digits look shifted to the left.
                int x = (size.Width - WidthOf(lines[i].Text, spacing) * scale) / 2;
                using var brush = new SolidBrush(fg);
                using var weightBrush = new SolidBrush(Color.FromArgb(PixelWeightAlpha, fg));
                foreach (char c in lines[i].Text)
                {
                    var glyph = digits[c - '0'];
                    for (int r = 0; r < rows; r++)
                        for (int col = 0; col < glyph[r].Length; col++)
                        {
                            if (glyph[r][col] != '#') continue;
                            g.FillRectangle(brush, x + col * scale, top + r * scale, scale, scale);
                            bool strokeEnds = col + 1 == glyph[r].Length || glyph[r][col + 1] != '#';
                            if (weighted && strokeEnds)
                                g.FillRectangle(weightBrush, x + (col + 1) * scale, top + r * scale, scale, scale);
                        }
                    x += (glyph[0].Length + spacing) * scale;
                }
            }
        }
        return bmp;
    }

    /// <summary>Critical: red band behind this line, clipped to the rounded tile (matches the popup's red accent).</summary>
    private static void FillCriticalBand(Graphics g, Size size, int line, int lineCount)
    {
        float h = size.Height / (float)lineCount;
        using var tile = RoundedRect(new RectangleF(0, 0, size.Width, size.Height), size.Width / 5f);
        using var bandBrush = new SolidBrush(TrayContext.CriticalBg);
        g.SetClip(tile);
        g.FillRectangle(bandBrush, 0f, h * line, size.Width, h);
        g.ResetClip();
    }

    /// <summary>Rotating arc shown while a refresh is in progress.</summary>
    public static Bitmap RenderSpinner(Size size, Color background, Color color, float angle)
    {
        var bmp = NewCanvas(size, background, out var g);
        using (g)
        {
            float stroke = Math.Max(1.5f, size.Width / 8f);
            float inset = stroke / 2f + Math.Max(1f, size.Width / 8f);
            var r = new RectangleF(inset, inset, size.Width - 2 * inset, size.Height - 2 * inset);

            using (var track = new Pen(Color.FromArgb(70, color), stroke))
                g.DrawEllipse(track, r);
            using var arc = new Pen(color, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawArc(arc, r, angle, 100f);
        }
        return bmp;
    }

    private static Bitmap NewCanvas(Size size, Color background, out Graphics g)
    {
        var bmp = new Bitmap(size.Width, size.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        using var tile = RoundedRect(new RectangleF(0, 0, size.Width, size.Height), size.Width / 5f);
        using var bgBrush = new SolidBrush(background);
        g.FillPath(bgBrush, tile);
        return bmp;
    }

    private void SetBitmap(Bitmap bmp)
    {
        using (bmp)
        {
            IntPtr newHandle = bmp.GetHicon();
            var old = _handle;
            _icon.Icon = Icon.FromHandle(newHandle);
            _handle = newHandle;
            if (old != IntPtr.Zero) NativeMethods.DestroyIcon(old);
        }
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        float d = radius * 2;
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        if (_handle != IntPtr.Zero) NativeMethods.DestroyIcon(_handle);
    }
}

// --- Preview: renders icons to a PNG without any network request ------------------------------

internal static class Preview
{
    /// <summary>
    /// Usage: ClaudeUsageTray.exe --preview out.png ["Font 1" "Font 2" ...]
    /// One row per font ("Pixel" is the built-in default); columns are sample values and the spinner, on a taskbar-blue background.
    /// Each icon is drawn at the real 16 px size and scaled up pixel by pixel; the actual size is shown on the right.
    /// </summary>
    public static void WritePng(string outPath, string[] fonts)
    {
        if (fonts.Length == 0)
            fonts = ["Pixel", "Segoe UI Semilight", "Segoe UI", "Segoe UI Light", "Arial", "Calibri", "Bahnschrift Light", "Bahnschrift Light Condensed"];

        var samples = new (double s, double w)[] { (17, 31), (65, 40), (92, 88), (100, 100), (5, 9) };
        var iconSize = new Size(16, 16);
        const int zoom = 6, cell = 16 * zoom, gapPx = 18, labelW = 260, rowH = cell + 28;
        Color taskbar = Color.FromArgb(18, 32, 200);

        int cols = samples.Length + 3; // + spinner + 2 red-style samples
        int width = labelW + cols * (cell + gapPx) + 40 + cols * 22;
        int height = 20 + fonts.Length * rowH + 10;

        using var canvas = new Bitmap(width, height);
        using var g = Graphics.FromImage(canvas);
        g.Clear(taskbar);
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var labelFont = new Font("Segoe UI", 13f, GraphicsUnit.Pixel);

        int y = 20;
        foreach (var name in fonts)
        {
            FontFamily? family = null; // "Pixel" = built-in digits
            try { if (name != "Pixel") family = new FontFamily(name); }
            catch (ArgumentException) { g.DrawString($"{name} (not installed)", labelFont, Brushes.Gray, 12, y + cell / 2 - 8); y += rowH; continue; }

            g.DrawString(name, labelFont, Brushes.White, 12, y + cell / 2 - 8);
            int x = labelW;
            var bitmaps = new List<Bitmap>();
            foreach (var (s, w) in samples)
                bitmaps.Add(TrayTile.RenderLines(iconSize, TrayContext.TileBg, family,
                    [TrayContext.Line(s), TrayContext.Line(w)]));
            bitmaps.Add(TrayTile.RenderSpinner(iconSize, TrayContext.TileBg, TrayContext.DigitNormal, 300f));
            // Light style: black digits on a white tile.
            bitmaps.Add(TrayTile.RenderLines(iconSize, TrayContext.LightBg, family, [("17", TrayContext.LightFg), ("31", TrayContext.LightFg)]));
            bitmaps.Add(TrayTile.RenderLines(iconSize, TrayContext.LightBg, family, [("50", TrayContext.LightFg), ("83", TrayContext.LightFg)]));

            foreach (var bmp in bitmaps)
            {
                g.DrawImage(bmp, new Rectangle(x, y, cell, cell));
                x += cell + gapPx;
            }
            // Actual size (16 px), as on the taskbar
            x += 20;
            foreach (var bmp in bitmaps)
            {
                g.DrawImageUnscaled(bmp, x, y + cell / 2 - 8);
                x += 22;
                bmp.Dispose();
            }
            family?.Dispose();
            y += rowH;
        }

        canvas.Save(outPath, System.Drawing.Imaging.ImageFormat.Png);
    }
}

// --- Anthropic usage endpoint client ----------------------------------------------------------

internal sealed class UsageException(string message, bool rateLimited = false, TimeSpan? retryAfter = null, bool unauthorized = false) : Exception(message)
{
    public bool Unauthorized { get; } = unauthorized;
    public bool RateLimited { get; } = rateLimited;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

internal sealed class UsageClient : IDisposable
{
    private const string UsageUrl = "https://api.anthropic.com/api/oauth/usage";

    private static readonly string CredentialsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", ".credentials.json");

    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    })
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    // Public OAuth client id of Claude Code; the refresh token was issued to it.
    private const string ClientId = "9d1c250a-e61b-44d9-88ed-5944d1962f5e";
    private static readonly string[] TokenUrls =
        ["https://platform.claude.com/v1/oauth/token", "https://console.anthropic.com/v1/oauth/token"];

    public bool AutoRenew { get; set; } = true;

    public async Task<UsageSnapshot> FetchAsync()
    {
        var cred = ReadCredentials();
        string token = cred.AccessToken;
        bool renewed = false;
        if (AutoRenew && cred.ExpiresAt is { } exp && exp <= DateTimeOffset.UtcNow.AddMinutes(2))
        {
            token = await RenewAsync();
            renewed = true;
        }

        try { return await FetchWithTokenAsync(token); }
        catch (UsageException ex) when (ex.Unauthorized && AutoRenew && !renewed)
        {
            return await FetchWithTokenAsync(await RenewAsync());
        }
    }

    private async Task<UsageSnapshot> FetchWithTokenAsync(string token)
    {

        using var req = new HttpRequestMessage(HttpMethod.Get, UsageUrl);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("anthropic-beta", "oauth-2025-04-20");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.UserAgent.ParseAdd("ClaudeUsageTray/1.0");

        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        if (res.StatusCode == HttpStatusCode.Unauthorized)
            throw new UsageException(AutoRenew ? "Token expired - claude auth login" : "Token expired - open Claude Code", unauthorized: true);
        if (res.StatusCode == HttpStatusCode.TooManyRequests)
        {
            TimeSpan? retryAfter = null;
            if (res.Headers.RetryAfter is { } ra)
            {
                if (ra.Delta is { } d && d > TimeSpan.Zero) retryAfter = d;
                else if (ra.Date is { } dt)
                {
                    var diff = dt - DateTimeOffset.UtcNow;
                    if (diff > TimeSpan.Zero) retryAfter = diff;
                }
            }
            throw new UsageException("Rate limited (429)", rateLimited: true, retryAfter: retryAfter);
        }
        if (!res.IsSuccessStatusCode)
            throw new UsageException($"API error: {(int)res.StatusCode}");

        await using var stream = await res.Content.ReadAsStreamAsync();
        using var doc = await JsonDocument.ParseAsync(stream);
        var root = doc.RootElement;

        var (sPct, sReset) = ReadWindow(root, "five_hour");
        var (wPct, wReset) = ReadWindow(root, "seven_day");
        return new UsageSnapshot(sPct, sReset, wPct, wReset);
    }

    private static (double?, DateTimeOffset?) ReadWindow(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var w) || w.ValueKind != JsonValueKind.Object)
            return (null, null);

        double? pct = w.TryGetProperty("utilization", out var u) && u.ValueKind == JsonValueKind.Number
            ? u.GetDouble() : null;

        DateTimeOffset? reset = w.TryGetProperty("resets_at", out var r) && r.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(r.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)
            ? dt : null;

        return (pct, reset);
    }

    private sealed record Credentials(string AccessToken, string? RefreshToken, DateTimeOffset? ExpiresAt);

    /// <summary>Gets a new access token with the refresh token and writes it back to the credentials file.</summary>
    private async Task<string> RenewAsync()
    {
        var cred = ReadCredentials();
        if (cred.RefreshToken is not { Length: > 0 } rt)
            throw new UsageException("Token expired - claude auth login", unauthorized: true);

        foreach (var url in TokenUrls)
        {
            var body = new JsonObject { ["grant_type"] = "refresh_token", ["refresh_token"] = rt, ["client_id"] = ClientId };
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json")
            };
            req.Headers.UserAgent.ParseAdd("ClaudeUsageTray/1.0");
            HttpResponseMessage res;
            try { res = await _http.SendAsync(req); }
            catch (HttpRequestException) { continue; }
            using (res)
            {
                if (res.StatusCode == HttpStatusCode.NotFound) continue;
                if (res.StatusCode == HttpStatusCode.TooManyRequests)
                    throw new UsageException("Rate limited (429)", rateLimited: true);
                if (!res.IsSuccessStatusCode)
                    throw new UsageException("Token renew failed - claude auth login", unauthorized: true);

                var json = JsonNode.Parse(await res.Content.ReadAsStringAsync());
                string? access = json?["access_token"]?.GetValue<string>();
                if (string.IsNullOrEmpty(access)) break;
                string newRefresh = json?["refresh_token"]?.GetValue<string>() ?? rt;
                long expiresIn = json?["expires_in"]?.GetValue<long>() ?? 3600;
                WriteCredentials(access, newRefresh, DateTimeOffset.UtcNow.AddSeconds(expiresIn).ToUnixTimeMilliseconds());
                return access;
            }
        }
        throw new UsageException("Token renew failed - claude auth login", unauthorized: true);
    }

    private static void WriteCredentials(string access, string refresh, long expiresAtMs)
    {
        try
        {
            // Keep every other field (scopes, subscription type...) as Claude Code wrote it.
            var root = JsonNode.Parse(File.ReadAllText(CredentialsPath)) as JsonObject ?? new JsonObject();
            if (root["claudeAiOauth"] is not JsonObject oauth) root["claudeAiOauth"] = oauth = new JsonObject();
            oauth["accessToken"] = access;
            oauth["refreshToken"] = refresh;
            oauth["expiresAt"] = expiresAtMs;
            string tmp = CredentialsPath + ".tray.tmp";
            File.WriteAllText(tmp, root.ToJsonString());
            File.Move(tmp, CredentialsPath, overwrite: true);
        }
        catch { /* the new token is still used for this request */ }
    }

    private static string ReadAccessToken() => ReadCredentials().AccessToken;

    private static Credentials ReadCredentials()
    {
        if (!File.Exists(CredentialsPath))
            throw new UsageException("Credentials file not found");

        try
        {
            // Claude Code may be writing the file; open with shared read access.
            using var fs = new FileStream(CredentialsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(fs);
            if (doc.RootElement.TryGetProperty("claudeAiOauth", out var oauth) &&
                oauth.TryGetProperty("accessToken", out var tok) &&
                tok.GetString() is { Length: > 0 } token)
            {
                string? refresh = oauth.TryGetProperty("refreshToken", out var r) ? r.GetString() : null;
                DateTimeOffset? exp = oauth.TryGetProperty("expiresAt", out var e) && e.ValueKind == JsonValueKind.Number && e.GetInt64() > 0
                    ? DateTimeOffset.FromUnixTimeMilliseconds(e.GetInt64()) : null;
                return new Credentials(token, refresh, exp);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            throw new UsageException("Cannot read credentials");
        }

        throw new UsageException("Not logged in (claude login)");
    }

    public void Dispose() => _http.Dispose();
}

// --- Account info (local files only, no network request) ---------------------------------------

internal static class AccountInfo
{
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly string CredentialsPath = Path.Combine(Home, ".claude", ".credentials.json");
    private static readonly string ConfigPath = Path.Combine(Home, ".claude.json");

    // ~/.claude.json can be large; it is re-read only when it changes.
    private static DateTime _configStamp;
    private static string? _email;

    public static (string? Plan, string? Email) Read() => (ReadPlan(), ReadEmail());

    private static string? ReadPlan()
    {
        try
        {
            using var doc = ParseShared(CredentialsPath);
            if (!doc.RootElement.TryGetProperty("claudeAiOauth", out var o)) return null;
            string? sub = o.TryGetProperty("subscriptionType", out var s) ? s.GetString() : null;
            string tier = o.TryGetProperty("rateLimitTier", out var t) ? t.GetString() ?? "" : "";
            if (string.IsNullOrEmpty(sub)) return null;

            string name = "Claude " + char.ToUpperInvariant(sub[0]) + sub[1..];
            // e.g. default_claude_max_20x → "Claude Max 20x"
            var mult = System.Text.RegularExpressions.Regex.Match(tier, @"(\d+x)$");
            if (mult.Success) name += " " + mult.Groups[1].Value;
            return name;
        }
        catch { return null; }
    }

    private static string? ReadEmail()
    {
        try
        {
            var stamp = File.GetLastWriteTimeUtc(ConfigPath);
            if (stamp == _configStamp) return _email;

            using var doc = ParseShared(ConfigPath);
            _email = doc.RootElement.TryGetProperty("oauthAccount", out var a) &&
                     a.TryGetProperty("emailAddress", out var e) ? e.GetString() : null;
            _configStamp = stamp;
            return _email;
        }
        catch { return _email; }
    }

    private static JsonDocument ParseShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return JsonDocument.Parse(fs);
    }
}

// --- Local state cache (prevents redundant startup calls and preserves 429 backoff) -----------

internal sealed record CachedState(
    UsageSnapshot? Snapshot,
    DateTimeOffset? LastUpdated,
    DateTimeOffset RateLimitedUntil,
    int RateLimitStreak,
    int PollMinutes,
    string? IconTheme = null,
    int? CustomBg = null,
    int? CustomFg = null,
    bool? AutoRenewToken = null);

internal static class LocalCache
{
    private static readonly string CachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ClaudeUsageTray", "cache.json");

    public static CachedState? Load()
    {
        try
        {
            if (!File.Exists(CachePath)) return null;
            using var fs = File.OpenRead(CachePath);
            return JsonSerializer.Deserialize<CachedState>(fs);
        }
        catch { return null; }
    }

    public static void Save(CachedState state)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            string tmp = CachePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state));
            File.Move(tmp, CachePath, overwrite: true);
        }
        catch { /* ignore read-only / locked disk */ }
    }
}

// --- Helpers ---------------------------------------------------------------------------------

internal static class NativeMethods
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    public static TimeSpan GetIdleTime()
    {
        var lii = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref lii)) return TimeSpan.Zero;
        uint elapsedMs = unchecked((uint)Environment.TickCount - lii.dwTime);
        return TimeSpan.FromMilliseconds(elapsedMs);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("kernel32.dll")]
    public static extern IntPtr GetCurrentProcess();

    [DllImport("psapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool EmptyWorkingSet(IntPtr hProcess);
}

internal static class MemoryHelper
{
    /// <summary>After each refresh, runs a GC and returns the working set to the OS (low RAM in Task Manager).</summary>
    public static void Trim()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        try { NativeMethods.EmptyWorkingSet(NativeMethods.GetCurrentProcess()); } catch { /* yoksay */ }
    }
}
