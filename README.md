# Claude Usage Tray

An ultra-lightweight Windows system tray app that shows your Claude usage in a single icon: **5-hour session** usage on top, **weekly** usage below.

![Preview](preview.png)

- Single ~0.5 MB `.exe`, ~10–15 MB RAM. Download it from [Releases](https://github.com/HayriRizaCimen/claude-usage-tray-win/releases).
- Data: reads the Claude Code OAuth token from `~/.claude/.credentials.json` and queries the `api.anthropic.com` usage endpoint every 10 minutes by default (configurable: 1–60 min). Pauses automatically while the screen is locked or the PC is idle, and caches the last snapshot locally in `%LocalAppData%\ClaudeUsageTray\cache.json`. No data is sent to any third-party server.
- **Auto-renew Token** (on by default): when the login token has expired, the app renews it with the stored refresh token and writes the new token back to `~/.claude/.credentials.json`, so Claude Code doesn't have to be open. Turn it off in the right-click menu to keep that file read-only.
- Icon themes (right-click → Tray icon):
  - **Dark** (default): dark tile, per-line colors: 0–60% yellow, 60–85% orange, 85%+ white on red.
  - **Light**: white tile, black digits.
  - **Custom**: pick any background and text color (RGB) via Colors → Back / Text.
- When a refresh fails, the last known numbers stay on the icon but turn gray, so stale data is obvious.
- A spinner shows while refreshing. On errors it retries after 1 minute; on 429 (rate limit) it honors `Retry-After` and backs off exponentially (`5 → 10 → 20 → 30 min` + jitter).

## Usage

- **Hover:** a small card with the 5-hour session (large, thick bar), weekly usage (thin bar), time left until each reset, and the last update time.
- **Left-click:** refresh now (at most once every 60 seconds, paused during active 429 backoff).
- **Right-click:** plan, email, live usage summary, Interval (1–60 min: use the ▲▼ arrows or scroll the mouse wheel over the row), Tray icon theme (Dark / Light / Custom), Colors (Back / Text), Refresh Now (forces an immediate refresh even during backoff), Run at Startup, Auto-renew Token, Exit.

To keep the icon always visible on the taskbar: Settings → Personalization → Taskbar → Other system tray icons → turn on Claude Usage Tray.

### Preview modes (no network requests)

```powershell
# Render sample icons to a PNG (optionally with a list of fonts; "Pixel" is the built-in default)
ClaudeUsageTray.exe --preview preview.png Pixel "Segoe UI Semibold"

# Render the right-click menu or the hover card with sample data to a PNG
ClaudeUsageTray.exe --preview-menu menu.png
ClaudeUsageTray.exe --preview-hover hover.png

# Run in the tray with fake values; can run alongside the real app
ClaudeUsageTray.exe --demo 92 40 --font "Consolas"
```

## Build

Requires the .NET 8 SDK (or newer).

Small exe (~0.5 MB, requires the .NET 8 Desktop Runtime):

```powershell
dotnet publish -c Release -o publish
```

Self-contained exe with no runtime required (~70 MB):

```powershell
dotnet publish -c Release -o publish-standalone -p:SelfContained=true
```

## Notes

- You must be signed in with Claude Code first (`claude auth login`).
- If the token can't be renewed, is missing, or has expired while Auto-renew Token is off, the numbers turn gray (or the icon shows `!` when there is no data yet) and the popup shows the reason; run `claude auth login` to sign in again.
- Token renewal goes to Anthropic's own OAuth endpoint (`platform.claude.com`, falling back to `console.anthropic.com`), using Claude Code's public client id. Only the token fields in the credentials file are changed. If Claude Code renews the token at the same moment, one of the two may have to sign in again.
- The usage endpoint (`/api/oauth/usage`) and the token renewal flow are undocumented, internal Anthropic interfaces and may change without notice.
- This project is not an official Anthropic product and is not affiliated with Anthropic.

## License

MIT — see [LICENSE](LICENSE).
