# Claude Usage Monitor

An ultra-lightweight Windows system tray app that shows your Claude usage in a single icon: **5-hour session** usage on top, **weekly** usage below.

![Preview](preview.png)

- Single ~180 KB `.exe`, ~10–15 MB RAM. Download it from [Releases](https://github.com/HayriRizaCimen/claude-usage-tray-win/releases).
- Data: reads the Claude Code OAuth token from `~/.claude/.credentials.json` (read-only) and queries the `api.anthropic.com` usage endpoint every 5 minutes. No data is sent to any third-party server.
- Colors (per line): 0–60% yellow, 60–85% orange, 85%+ red.
- A spinner shows while refreshing. On errors it retries after 1 minute; on 429 (rate limit) after 5 minutes.

## Usage

- **Hover:**
  ```
  5 hour: 17% ~ (1h 8m)
  weekly: 31% ~ (5d 1h)
  update: 11:52
  ```
- **Left-click:** refresh now (at most once every 10 seconds).
- **Right-click:** plan and email, Refresh Now, Run at Windows Startup, Exit.

To keep the icon always visible on the taskbar: Settings → Personalization → Taskbar → Other system tray icons → turn on ClaudeUsageMonitor.

### Preview modes (no network requests)

```powershell
# Render sample icons to a PNG (optionally with a list of fonts)
ClaudeUsageMonitor.exe --preview preview.png "Segoe UI Semibold" "Consolas"

# Run in the tray with fake values; can run alongside the real app
ClaudeUsageMonitor.exe --demo 92 40 --font "Consolas"
```

## Build

Requires the .NET 8 SDK (or newer).

Small exe (~180 KB, requires the .NET 8 Desktop Runtime):

```powershell
dotnet publish -c Release -o publish
```

Self-contained exe with no runtime required (~70 MB):

```powershell
dotnet publish -c Release -o publish-standalone -p:SelfContained=true
```

## Notes

- You must be signed in with Claude Code first (`claude login`).
- If the access token expires, the icon shows `!`; opening Claude Code once refreshes the token. The app does not refresh the token itself, to avoid corrupting Claude Code's credentials file.
- The endpoint used (`/api/oauth/usage`) is an undocumented, internal Anthropic endpoint and may change without notice.
- This project is not an official Anthropic product and is not affiliated with Anthropic.

## License

MIT — see [LICENSE](LICENSE).
