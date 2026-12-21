# Daisey Tracker

Windows tray app (C#, .NET 8, WinForms). Tracks which apps you use, when you're away, and what's playing audio.

## Use it

1. Download `DaiseyTracker.exe` from **Releases > latest**. Self-contained, no .NET needed.
2. Put it in a fixed folder (e.g. `C:\Tools\DaiseyTracker\`), double-click. Tray menu: tick **Start with Windows**.
   Don't move the exe while it runs.
3. Install **Google Drive for desktop**. Summaries go to `My Drive\DaiseyTracker\daisey-YYYY-MM-DD-PCNAME.json` every 1 min (one file per PC; the dashboard adds them up).
4. Open the claude.ai dashboard artifact (reads those files from your Drive).

It auto-updates from GitHub releases (a minute after start, then every minute; tray: *Check for updates*).
Local dashboard: `http://localhost:5757` (double-click the tray icon).
SmartScreen may warn (unsigned exe): More info > Run anyway.

## What it records

Polls every 1s into `%LOCALAPPDATA%\DaiseyTracker\events.db` (SQLite, `events(stream, ts, duration, data)`):

- `window`: foreground process + title, only while not AFK.
- `afk`: AFK after 3 min without input, back-dated to the last input.
- `audio`: processes with a WASAPI session peak > 0 (background Spotify counts). Separate from active time.

Heartbeat merge: same data as the stream's last event and gap <= 3s extends it, else a new row.

## Daily summary

`summary\YYYY-MM-DD.json` in the data folder (copied to Drive). A day runs 06:00–05:59. Written every 1 min, at day end (06:00), on quit and via *Export today*. Raw events in `events.db` older than 90 days are deleted; summaries are kept. No window titles: browser time is grouped by a site name guessed from the end of the tab title ("... - YouTube" -> YouTube), else "Other". `detailMinutes` is the project/file open inside each app, guessed from "item - App" titles (top 6 per app, name only).

```json
{
  "date": "2026-11-15",
  "dayStartMinute": 360,
  "activeMinutes": 312.4,
  "appMinutes": { "chrome.exe": 140.2, "Code.exe": 98.0 },
  "siteMinutes": { "YouTube": 40.0, "GitHub": 25.5, "Other": 30.1 },
  "detailMinutes": { "Code.exe": { "DaiseyTracker": 80.0 }, "EXCEL.EXE": { "Budget.xlsx": 12.0 } },
  "timeline": [[540, 585, "Code.exe", "DaiseyTracker"], [585, 600, "chrome.exe", "YouTube"]],
  "hourlyMinutes": [0, 0, 0, 0, 0, 0, 0, 0, 0, 42.1, 55.0, 48.3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
  "audioMinutesByProcess": { "Spotify.exe": 210.0 }
}
```

## Work log

`daisey-work-PCNAME.json` in the same Drive folder, every 10 min, last 45 days. For the Progress page's reports. Per day:

- `jobs`: active minutes per company, from window titles naming a company in `Job Hunt\jobs.json` (in My Drive or up to two folders down).
- `jobPages`: other browser pages with job words in the title (never mail, chat or bank pages).
- `fmod`: FMOD events and snapshots saved that day while FMOD Studio was in use here. FMOD projects are found up to
  4 levels under the desktop; to set them by hand, list the folders in `%LOCALAPPDATA%\DaiseyTracker\fmod-folders.txt`.

It only reads those files. Titles that match nothing are never written. Email addresses are removed.

Errors: `error.log` in the data folder, also copied to `My Drive\DaiseyTracker\daisey-error-PCNAME.log`.
Other sync folder: put its path in `%LOCALAPPDATA%\DaiseyTracker\sync-folder.txt`.

## Build from source

Windows + .NET 8 SDK:

```
cd src\DaiseyTracker
dotnet run
```

Local builds are version 0.0.0 and never self-update. CI (`.github/workflows/build.yml`) builds a single-file exe and publishes release `v1.0.<run>`.
Packages: Microsoft.Data.Sqlite, NAudio.

## Dashboard

`dashboard/daisey.html` is the source of the claude.ai artifact dashboard. It reads the Drive files through the Google Drive connector, merges PCs, and warns when no PC has written for 10 min.

## Daisey

The tray app links to a Daisey account (morsedero.com/daisey/now). On first start it opens Daisey's
Approve page in the browser; one click links this PC. After that it sends the day's summary to Daisey
every 2 min when it changed (every 5 min when not), and Daisey shows it under **PC activity**
(menu, or Settings → Computer). Tray menu: *Connect to Daisey* / *Connected to Daisey* (click to stop).
*Open dashboard* opens Daisey's PC activity once linked. The device token is in `daisey-link.txt`
in the data folder. Server side: `daisey/functions/daisey-now-tracker.js` in the site repo.
