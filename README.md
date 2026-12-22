# DiskIoStats — Windows Disk Activity & SSD Read/Write Monitor

English | [中文](README.zh-CN.md)

[![Latest Release](https://img.shields.io/github/v/release/NanokoChn/DiskIoStats?include_prereleases&label=release)](https://github.com/NanokoChn/DiskIoStats/releases)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0078D4)](https://github.com/NanokoChn/DiskIoStats/releases)
[![License: MIT](https://img.shields.io/github/license/NanokoChn/DiskIoStats)](LICENSE)

A free, open-source, lightweight Windows 10/11 disk read/write monitor that runs quietly in the system tray. Track live physical disk speed, cumulative SSD writes, which apps are reading or writing in the background, and long-term I/O history — without adding unnecessary disk load.

![DiskIoStats Windows disk activity monitor overview showing real-time SSD read and write speed, trend charts, and top I/O apps](docs/screenshots/overview.png)

*Rendered from the application UI using synthetic demo data (no personal device or application information).*

## Features

- **Real-time physical disk monitoring (Windows)**: Live read, write, and total throughput, 60-point trend charts, and cumulative volume written/read across three windows (since start, last 1 hour, and today), sourced from Windows `PhysicalDisk` cumulative counter deltas (excluding `_Total`).
- **Per-app & process I/O ranking**: See which programs are active right now, grouped by application with sorting, search, active-only filter, hidden-app suppression, 60-second sparklines/trend charts, per-PID breakdowns, and executable path inspection.
- **Disk activity anomaly alerts**: Detects Burst, Sustained High, and Low Sustained read/write activity with global, per-disk, and per-application rules. Supports acknowledge, ignore once, snooze 1 hour, and permanent trust actions using neutral, non-alarmist wording.
- **Long-term history & daily reports**: SQLite (WAL) persistence with minute-level Replay, App Trends, Daily & Weekly summaries, heatmaps, and CSV/JSON exports.
- **Multi-language UI**: Built-in English (`en-US`) and Simplified Chinese (`zh-CN`). Defaults to `System` (Chinese locales use `zh-CN`; all other locales use `en-US`). Switching languages takes effect after restart.
- **Optional ETW file I/O attribution**: Attributes file read/write requests to target volumes via an independent, on-demand elevated helper (`DiskIoStats.TraceHost.exe`) when you need to pinpoint disk writes beyond approximate process I/O. Disabled by default.
- **Optional read-only SMART SSD health & wear tracking**: Displays power-on hours, SSD wear/health percentage, and cumulative counters alongside disk monitoring, with SSD wear threshold alerts and device-counter reconciliation. Disabled by default.
- **Desktop integration**: Single-instance execution, system tray menu with top-writer summary, configurable sampling intervals (1 / 5 / 10 / 30 s), light/dark/system themes, and optional start-with-Windows.

> **Scope note**: DiskIoStats focuses strictly on disk I/O monitoring. It does **not** perform disk cleanup, antivirus scanning, bad-sector repair, temperature dashboards, or system optimization.

![DiskIoStats history daily report showing cumulative physical disk read and write volume, coverage days, and daily bar charts](docs/screenshots/daily-report.png)

*History daily report rendered from the application UI using synthetic physical disk data.*

## Download

Grab the latest Windows 10/11 x64 portable package from [GitHub Releases](https://github.com/NanokoChn/DiskIoStats/releases) (each release includes a `.sha256` checksum file).

- **Basic monitoring**: Extract and run the self-contained `DiskIoStats.exe` — no .NET runtime installation required.
- **Optional ETW attribution or SMART**: Keep the **entire extracted folder** so `DiskIoStats.TraceHost.exe` and its dependencies remain alongside `DiskIoStats.exe`, and install the .NET 8 Desktop Runtime (x64). Both features prompt for UAC only when explicitly enabled.
- **Upgrading**: Exit the running instance from the system tray menu first, then extract the new archive over the **entire folder** (do not replace only `DiskIoStats.exe`).

## Data Sources

Each data source keeps its own label and is never summed across layers:

| Layer | Source | Purpose |
| --- | --- | --- |
| Physical Disk I/O (Windows) | `PhysicalDisk` counters | Primary real-time metrics, totals, charts, and physical reports |
| Logical Volume I/O | `LogicalDisk` counters | Legacy volume reference, per-drive rules, and live CSV logging |
| Process I/O | `GetProcessIoCounters` | Approximate app ranking (includes non-disk I/O such as network/pipes) |
| File Requests (ETW) | Kernel FileIO trace | Optional per-volume attribution (includes page-cache requests; top-N per window) |
| SMART Corroboration | Read-only SMART snapshots | Optional SSD wear alerts and device-counter reconciliation |

## FAQ

### How do I see which program is writing to my disk on Windows?
Open **App Ranking** to sort active applications by write speed, last-hour writes, or total speed (based on Windows `GetProcessIoCounters`). Because process I/O can include network or pipe traffic, enable optional **ETW attribution** under **Settings → Performance** when you need file-level read/write requests attributed to a specific target volume.

### How is DiskIoStats different from Task Manager or Resource Monitor?
Windows Task Manager and Resource Monitor show real-time snapshots only. DiskIoStats keeps running quietly in the system tray to record cumulative totals (since start, last 1 hour, today), minute-level replay, daily/weekly summaries, sustained anomaly alerts, and optional SMART wear reconciliation — so you can still investigate spikes hours or days later.

### Does continuous monitoring wear out my SSD?
DiskIoStats is designed for low overhead. Live CSV export is disabled by default, sampling runs on a background thread at a configurable interval (1 / 5 / 10 / 30 s), and history is aggregated into a local SQLite (WAL) database rather than logging every raw sample to disk.

### Do I need administrator rights?
No. Basic physical disk monitoring, process I/O ranking, anomaly alerts, and history reports run as a standard user (`asInvoker`). Only the optional `DiskIoStats.TraceHost.exe` helper prompts for UAC when you explicitly enable ETW attribution or read-only SMART corroboration.

## Run from Source

Requires Windows 10 / 11 x64 and the .NET 8 SDK.

```powershell
dotnet build DiskIoStats.sln -c Debug -p:RestoreLockedMode=true
dotnet run --project src/DiskIoStats -c Debug --no-build
```

Run tests after building:

```powershell
dotnet test DiskIoStats.sln -c Debug --no-build
```

## Build Portable Release

```powershell
dotnet restore DiskIoStats.sln --locked-mode
dotnet publish src/DiskIoStats -c Release -r win-x64 --no-restore
```

Output is generated in `src/DiskIoStats/bin/Release/net8.0-windows/win-x64/publish/`. Language packs are embedded directly in the main assembly (no satellite folders).

## Data, Permissions & Privacy

- Settings, SQLite history (`history.db`), and rolling logs are stored locally under `%AppData%\DiskIoStats\`.
- Live CSV export is disabled by default to avoid extra disk writes.
- Exported CSV headers and suggested filenames follow the active UI language; numeric values and ISO 8601 timestamps always use `CultureInfo.InvariantCulture`.
- Optional GitHub Releases update checking (manual click or opt-in `CheckGitHubUpdatesOnStartup`, default `false`) verifies SHA-256 checksums before full-folder overwrite and restart. Legacy publisher-server update/feedback endpoints remain empty in source builds by default, so there is zero outbound network traffic unless you check or opt in.
- Before sharing screenshots or exported reports, review process names, file paths, and device identifiers.

## Key Configuration (`%AppData%\DiskIoStats\settings.json`)

| Key | Default | Description |
| --- | --- | --- |
| `Language` | `"System"` | `"System"`, `"zh-CN"`, or `"en-US"`. Chinese systems use `zh-CN`; non-Chinese systems use `en-US`. Requires restart after saving. |
| `Theme` | `"System"` | `"System"`, `"Light"`, or `"Dark"`. Applied immediately on save. |
| `SampleIntervalSeconds` | `1` | Physical/volume sampling interval (`1`, `5`, `10`, or `30` seconds). |
| `ProcessSampleIntervalSeconds` | `5` | App ranking sampling interval in seconds. |
| `CsvExportEnabled` | `false` | Enables rolling live CSV export for logical volumes. |
| `ActualDiskAttribution.Enabled` | `false` | Enables optional ETW attribution (requires UAC). |
| `Smart.Enabled` | `false` | Enables optional read-only SMART corroboration (requires UAC). |
| `CheckGitHubUpdatesOnStartup` | `false` | Optional startup check against GitHub Releases (defaults to `false`; manual check is always available under **Settings → General → About**). |
| `MinuteRetentionDays` | `90` | Retention for minute-level records (`14`–`365` days). |

## Project Structure

- `src/DiskIoStats/` — Main WPF application (`asInvoker`), including `Collector/`, `Stats/`, `Anomaly/`, `History/`, `Localization/`, `Ipc/`, `Support/`, `Export/`, `Tray/`, `Config/`, `ViewModels/`, `Views/`, and `Themes/`.
- `src/DiskIoStats.Attribution.Contracts/` — Shared IPC contracts (no external dependencies).
- `src/DiskIoStats.Attribution.Core/` — ETW attribution core.
- `src/DiskIoStats.TraceHost/` — On-demand elevated helper process (`requireAdministrator`) for ETW and read-only SMART.
- `tests/DiskIoStats.Tests/` — MSTest unit and integration tests.

## License

[MIT](LICENSE)
