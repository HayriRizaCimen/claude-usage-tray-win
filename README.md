# Claude Usage Tray

An ultra-lightweight Windows system tray app that shows your Claude usage in a single icon: **5-hour session** usage on top, **weekly** usage below.

![Preview](preview.png)

- Single ~0.5 MB `.exe`, ~10–15 MB RAM. Download it from [Releases](https://github.com/HayriRizaCimen/claude-usage-tray-win/releases).
- Data: reads the Claude Code OAuth token from `~/.claude/.credentials.json` (read-only) and queries the `api.anthropic.com` usage endpoint every 10 minutes by default (configurable: 1–60 min). Pauses automatically while the screen is locked or the PC is idle, and caches the last snapshot locally in `%LocalAppData%\ClaudeUsageTray\cache.json`. No data is sent to any third-party server.
- Icon themes (right-click → Tray icon):
  - **Dark** (default): dark tile, per-line colors: 0–60% yellow, 60–85% orange, 85%+ white on red.
  - **Light**: white tile, black digits.
  - **Custom**: pick any background and text color (RGB) via Colors → Back / Text.
- When a refresh fails, the last known numbers stay on the icon but turn gray, so stale data is obvious.
- A spinner shows while refreshing. On errors it retries after 1 minute; on 429 (rate limit) it honors `Retry-After` and backs off exponentially (`5 → 10 → 20 → 30 min` + jitter).

## Usage

- **Hover:**
  ```
  5 hour: 17% ~ (1h 8m)
  weekly: 31% ~ (5d 1h)
  update: 11:52
  ```
- **Left-click:** refresh now (at most once every 60 seconds, paused during active 429 backoff).
- **Right-click:** plan, email, live usage summary, Interval (5 / 10 / 15 min, or scroll the mouse wheel over the row to set 1–60 min), Tray icon theme (Dark / Light / Custom), Colors (Back / Text), Refresh Now (forces an immediate refresh even during backoff), Run at Startup, Exit.

To keep the icon always visible on the taskbar: Settings → Personalization → Taskbar → Other system tray icons → turn on Claude Usage Tray.

### Preview modes (no network requests)

```powershell
# Render sample icons to a PNG (optionally with a list of fonts)
ClaudeUsageTray.exe --preview preview.png "Segoe UI Semibold" "Consolas"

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

- You must be signed in with Claude Code first (`claude login`).
- If the access token expires or is missing, the numbers turn gray (or the icon shows `!` when there is no data yet) and the popup shows the reason; opening Claude Code or running `claude auth login` refreshes the token. The app does not refresh the token itself, to avoid corrupting Claude Code's credentials file.
- The endpoint used (`/api/oauth/usage`) is an undocumented, internal Anthropic endpoint and may change without notice.
- This project is not an official Anthropic product and is not affiliated with Anthropic.

## License

MIT — see [LICENSE](LICENSE).
