// Claude Usage Monitor — Windows sistem tepsisinde 5 saatlik Claude kullanım yüzdesini gösterir.
// Veri yalnızca ~/.claude/.credentials.json içindeki OAuth token ile api.anthropic.com'dan çekilir.
// Token dosyası yalnızca OKUNUR; uygulama hiçbir dosyaya kimlik bilgisi yazmaz.

using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace ClaudeUsageMonitor;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // --preview çıktı.png ["Font" ...] : ikon örneklerini PNG'ye çizer ve çıkar. Ağ isteği yok.
        if (args.Length >= 2 && args[0] == "--preview")
        {
            Preview.WritePng(args[1], args[2..]);
            return;
        }

        // --demo 17 31 : tepside sahte değerlerle çalışır. Ağ isteği yok; asıl uygulamayla aynı anda açılabilir.
        UsageSnapshot? demo = null;
        if (args.Length >= 1 && args[0] == "--demo")
        {
            double s = args.Length > 1 && double.TryParse(args[1], CultureInfo.InvariantCulture, out var a) ? a : 17;
            double w = args.Length > 2 && double.TryParse(args[2], CultureInfo.InvariantCulture, out var b) ? b : 31;
            var now = DateTimeOffset.UtcNow;
            demo = new UsageSnapshot(s, now.AddHours(1).AddMinutes(8), w, now.AddDays(5).AddHours(1));
        }

        // --font "Ad" : rakam yazı tipini değiştirir (demo ile farklı fontları yan yana denemek için).
        int fi = Array.IndexOf(args, "--font");
        string? fontName = fi >= 0 && fi + 1 < args.Length ? args[fi + 1] : null;
        if (fontName is not null) TrayTile.DigitFont = TrayTile.PickFont(fontName, "Segoe UI");

        string mutexName = demo is null ? @"Local\ClaudeUsageMonitor.SingleInstance"
                                        : @"Local\ClaudeUsageMonitor.Demo." + (fontName ?? "default");
        using var mutex = new Mutex(true, mutexName, out bool isNew);
        if (!isNew) return; // zaten çalışıyor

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
    private const string AppName = "ClaudeUsageMonitor";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ManualCooldown = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MinSpinnerTime = TimeSpan.FromMilliseconds(700);

    // Renkler: koyu kutucuk; rakam normalde sarı, uyarıda turuncu, kritikte kırmızı.
    internal static readonly Color TileBg = Color.FromArgb(30, 30, 30);
    internal static readonly Color DigitNormal = Color.FromArgb(255, 232, 60);   // parlak sarı
    private static readonly Color DigitWarning = Color.FromArgb(255, 170, 70);   // parlak turuncu
    private static readonly Color DigitCritical = Color.FromArgb(255, 105, 105); // parlak kırmızı
    private static readonly Color DigitIdle = Color.FromArgb(150, 150, 150);

    private readonly TrayTile _tile;
    private readonly ToolStripMenuItem _startupItem;
    private readonly System.Windows.Forms.Timer _pollTimer;
    private readonly System.Windows.Forms.Timer _tooltipTimer;
    private readonly System.Windows.Forms.Timer _spinTimer;
    private readonly UsageClient _client = new();

    private UsageSnapshot? _last;
    private string? _error;
    private DateTimeOffset? _lastUpdated;
    private DateTimeOffset _lastAttempt = DateTimeOffset.MinValue;
    private bool _busy;
    private float _spinAngle;
    private readonly UsageSnapshot? _demo;

    public TrayContext(UsageSnapshot? demo = null)
    {
        _demo = demo;
        _startupItem = new ToolStripMenuItem("Windows Başlangıcında Çalıştır", null, (_, _) => ToggleStartup())
        {
            Checked = IsStartupEnabled()
        };

        // Menünün üstünde hesap bilgisi: plan (kalın) ve e-posta. Menü her açıldığında yerel dosyalardan tazelenir.
        var planLabel = new ToolStripLabel { Font = new Font(SystemFonts.MenuFont ?? Control.DefaultFont, FontStyle.Bold) };
        var emailLabel = new ToolStripLabel { ForeColor = SystemColors.GrayText };

        var menu = new ContextMenuStrip();
        menu.Items.Add(planLabel);
        menu.Items.Add(emailLabel);
        menu.Items.Add(new ToolStripSeparator());
        menu.Opening += (_, _) =>
        {
            var info = AccountInfo.Read();
            planLabel.Text = (info.Plan ?? "Claude") + (_demo is null ? "" : " (demo)");
            emailLabel.Text = info.Email ?? "(e-posta bulunamadı)";
        };
        menu.Items.Add(new ToolStripMenuItem("Şimdi Yenile", null, async (_, _) => await RefreshAsync(manual: true)));
        menu.Items.Add(_startupItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Çıkış", null, (_, _) => ExitThread()));

        _tile = new TrayTile(menu, OnTileClick);

        _pollTimer = new System.Windows.Forms.Timer { Interval = (int)PollInterval.TotalMilliseconds };
        _pollTimer.Tick += async (_, _) => await RefreshAsync(manual: false);
        _pollTimer.Start();

        // Kalan süre tooltip'te canlı kalsın diye dakikada bir yalnızca metni günceller (ağ isteği yok).
        _tooltipTimer = new System.Windows.Forms.Timer { Interval = 60_000 };
        _tooltipTimer.Tick += (_, _) => UpdateTooltip();
        _tooltipTimer.Start();

        // Spinner yalnızca yenileme sürerken çalışır.
        _spinTimer = new System.Windows.Forms.Timer { Interval = 70 };
        _spinTimer.Tick += (_, _) =>
        {
            _spinAngle = (_spinAngle + 30f) % 360f;
            _tile.DrawSpinner(TileBg, DigitNormal, _spinAngle);
        };

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        _ = RefreshAsync(manual: false);
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e) { if (!_busy) Render(); }
    private void OnDisplaySettingsChanged(object? sender, EventArgs e) { if (!_busy) Render(); }

    private async void OnTileClick(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) await RefreshAsync(manual: true);
    }

    private async Task RefreshAsync(bool manual)
    {
        if (_busy) return;
        if (manual && DateTimeOffset.Now - _lastAttempt < ManualCooldown) return; // 429'u önlemek için

        _busy = true;
        _lastAttempt = DateTimeOffset.Now;
        if (manual)
        {
            // Manuel yenilemeden sonra otomatik sayaç baştan başlasın.
            _pollTimer.Stop();
            _pollTimer.Start();
        }
        _tile.Text = "Updating…";
        _spinTimer.Start();

        try
        {
            // Spinner fark edilsin diye en az ~0.7 sn gösterilir.
            var fetch = _demo is null ? _client.FetchAsync() : Task.FromResult(_demo);
            await Task.WhenAll(fetch, Task.Delay(MinSpinnerTime)).ContinueWith(_ => { });
            _last = await fetch;
            _error = null;
            _lastUpdated = DateTimeOffset.Now;
            SetPollInterval(PollInterval);
        }
        catch (Exception ex)
        {
            _error = ex is UsageException ue ? ue.Message : "Connection error";
            // 429: sunucuyu daha fazla zorlamamak için normal 5 dk aralık; diğer hatalarda (ağ yok vb.) 1 dk.
            SetPollInterval(ex is UsageException { RateLimited: true } ? PollInterval : RetryInterval);
        }
        finally
        {
            _spinTimer.Stop();
            _busy = false;
            Render();
            MemoryHelper.Trim();
        }
    }

    private void SetPollInterval(TimeSpan interval)
    {
        int ms = (int)interval.TotalMilliseconds;
        if (_pollTimer.Interval == ms) return;
        _pollTimer.Stop();
        _pollTimer.Interval = ms;
        _pollTimer.Start();
    }

    private void Render()
    {
        if (_last is null)
        {
            _tile.DrawLines(TileBg, (_error != null ? "!" : "–", _error != null ? DigitCritical : DigitIdle));
        }
        else
        {
            // Üst satır: 5 saatlik, alt satır: haftalık — her biri kendi eşik rengiyle.
            _tile.DrawLines(TileBg, Line(_last.SessionPercent), Line(_last.WeeklyPercent));
        }
        UpdateTooltip();
    }

    internal static (string, Color) Line(double? pct)
    {
        if (pct is not double p) return ("–", DigitIdle);
        string text = ((int)Math.Round(Math.Clamp(p, 0, 100))).ToString(CultureInfo.InvariantCulture);
        Color fg = p >= 85 ? DigitCritical : p >= 60 ? DigitWarning : DigitNormal;
        return (text, fg);
    }

    private void UpdateTooltip()
    {
        if (_busy) return; // yenilenirken "Updating…" kalsın
        string text;
        if (_last is null) text = _error ?? "Loading…";
        else
        {
            text =
                $"5 hour: {Pct(_last.SessionPercent)} ~ ({Remaining(_last.SessionResetsAt)})\n" +
                $"weekly: {Pct(_last.WeeklyPercent)} ~ ({Remaining(_last.WeeklyResetsAt)})\n" +
                (_error is not null ? $"⚠ {_error}" : $"update: {_lastUpdated:HH:mm}");
        }
        if (_demo is not null) text = $"[{TrayTile.DigitFont.Name}]\n" + text;
        _tile.Text = text.Length > 127 ? text[..127] : text; // NotifyIcon.Text sınırı
    }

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

    // --- Başlangıçta çalıştırma ------------------------------------------------------------

    private static bool IsStartupEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(AppName) is string;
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
        _startupItem.Checked = IsStartupEnabled();
    }

    protected override void ExitThreadCore()
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _pollTimer.Dispose();
        _tooltipTimer.Dispose();
        _spinTimer.Dispose();
        _tile.Dispose();
        _client.Dispose();
        base.ExitThreadCore();
    }
}

/// <summary>Tepsi ikonu: koyu yuvarlak köşeli kutucuk üzerine kutuyu dolduran rakamlar veya spinner.</summary>
internal sealed class TrayTile : IDisposable
{
    /// <summary>Rakam yazı tipi: ince ve sade. Bulunamazsa sıradaki aday kullanılır.</summary>
    public static FontFamily DigitFont { get; set; } = PickFont("Segoe UI Semibold", "Segoe UI", "Arial");

    private readonly NotifyIcon _icon;
    private IntPtr _handle = IntPtr.Zero;

    public TrayTile(ContextMenuStrip menu, MouseEventHandler onClick)
    {
        _icon = new NotifyIcon { ContextMenuStrip = menu, Text = "Loading…", Visible = true };
        _icon.MouseClick += onClick;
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
    /// 1 veya 2 satırı üst üste çizer. Alt/üst boşluk yok: rakamlar kutunun en üstünden en altına kadar uzanır,
    /// iki satır arasında yalnızca 1 px aralık kalır. Tüm satırlar aynı ölçekte.
    /// </summary>
    public static Bitmap RenderLines(Size size, Color background, FontFamily font, (string Text, Color Color)[] lines)
    {
        var bmp = NewCanvas(size, background, out var g);
        using (g)
        {
            int n = lines.Length;
            float padX = Math.Max(1f, size.Width / 16f);
            float gap = n > 1 ? Math.Max(1f, size.Height / 16f) : 0f;
            float bandH = n == 1 ? size.Height * 0.78f : (size.Height - gap * (n - 1)) / n;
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
                        using var brush = new SolidBrush(lines[i].Color);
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

    /// <summary>Dönen yay: yenileme sürerken gösterilir.</summary>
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

// --- Önizleme: ağ isteği atmadan ikonları PNG olarak çizer ------------------------------------

internal static class Preview
{
    /// <summary>
    /// Kullanım: ClaudeUsageMonitor.exe --preview çıktı.png ["Font 1" "Font 2" ...]
    /// Her satır bir yazı tipi; sütunlar örnek değerler ve spinner. Görev çubuğu mavisi zemin üzerinde,
    /// her ikon gerçek 16 px boyutunda çizilip piksel piksel büyütülür; altta gerçek boyutlu hali de var.
    /// </summary>
    public static void WritePng(string outPath, string[] fonts)
    {
        if (fonts.Length == 0)
            fonts = ["Segoe UI Semilight", "Segoe UI", "Segoe UI Light", "Arial", "Calibri", "Bahnschrift Light", "Bahnschrift Light Condensed"];

        var samples = new (double s, double w)[] { (17, 31), (65, 40), (92, 88), (100, 100), (5, 9) };
        var iconSize = new Size(16, 16);
        const int zoom = 6, cell = 16 * zoom, gapPx = 18, labelW = 260, rowH = cell + 28;
        Color taskbar = Color.FromArgb(18, 32, 200);

        int cols = samples.Length + 1; // + spinner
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
            FontFamily family;
            try { family = new FontFamily(name); }
            catch (ArgumentException) { g.DrawString($"{name} (yok)", labelFont, Brushes.Gray, 12, y + cell / 2 - 8); y += rowH; continue; }

            g.DrawString(name, labelFont, Brushes.White, 12, y + cell / 2 - 8);
            int x = labelW;
            var bitmaps = new List<Bitmap>();
            foreach (var (s, w) in samples)
                bitmaps.Add(TrayTile.RenderLines(iconSize, TrayContext.TileBg, family,
                    [TrayContext.Line(s), TrayContext.Line(w)]));
            bitmaps.Add(TrayTile.RenderSpinner(iconSize, TrayContext.TileBg, TrayContext.DigitNormal, 300f));

            foreach (var bmp in bitmaps)
            {
                g.DrawImage(bmp, new Rectangle(x, y, cell, cell));
                x += cell + gapPx;
            }
            // Gerçek boyut (16 px), görev çubuğundaki gibi
            x += 20;
            foreach (var bmp in bitmaps)
            {
                g.DrawImageUnscaled(bmp, x, y + cell / 2 - 8);
                x += 22;
                bmp.Dispose();
            }
            family.Dispose();
            y += rowH;
        }

        canvas.Save(outPath, System.Drawing.Imaging.ImageFormat.Png);
    }
}

// --- Anthropic kullanım uç noktası istemcisi -------------------------------------------------

internal sealed class UsageException(string message, bool rateLimited = false) : Exception(message)
{
    public bool RateLimited { get; } = rateLimited;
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

    public async Task<UsageSnapshot> FetchAsync()
    {
        string token = ReadAccessToken();

        using var req = new HttpRequestMessage(HttpMethod.Get, UsageUrl);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("anthropic-beta", "oauth-2025-04-20");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.UserAgent.ParseAdd("ClaudeUsageMonitor/1.0");

        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        if (res.StatusCode == HttpStatusCode.Unauthorized)
            throw new UsageException("Token expired - open Claude Code");
        if (res.StatusCode == HttpStatusCode.TooManyRequests)
            throw new UsageException("Rate limited (429)", rateLimited: true);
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

    private static string ReadAccessToken()
    {
        if (!File.Exists(CredentialsPath))
            throw new UsageException("Credentials file not found");

        try
        {
            // Claude Code dosyayı yazarken kilitli olabilir; paylaşımlı okuma kullan.
            using var fs = new FileStream(CredentialsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(fs);
            if (doc.RootElement.TryGetProperty("claudeAiOauth", out var oauth) &&
                oauth.TryGetProperty("accessToken", out var tok) &&
                tok.GetString() is { Length: > 0 } token)
            {
                return token;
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

// --- Hesap bilgisi (yalnızca yerel dosyalardan, ağ isteği yok) ---------------------------------

internal static class AccountInfo
{
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly string CredentialsPath = Path.Combine(Home, ".claude", ".credentials.json");
    private static readonly string ConfigPath = Path.Combine(Home, ".claude.json");

    // ~/.claude.json büyük olabilir; yalnızca değiştiğinde yeniden okunur.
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
            // Örn. default_claude_max_20x → "Claude Max 20x"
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

// --- Yardımcılar ---------------------------------------------------------------------------

internal static class NativeMethods
{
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
    /// <summary>Her yenilemeden sonra GC yapıp çalışma kümesini OS'a geri verir (Görev Yöneticisi'nde düşük RAM).</summary>
    public static void Trim()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        try { NativeMethods.EmptyWorkingSet(NativeMethods.GetCurrentProcess()); } catch { /* yoksay */ }
    }
}
