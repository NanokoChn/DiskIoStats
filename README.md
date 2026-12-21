# DiskIoStats

English | [中文](README.zh-CN.md)

A lightweight, low-overhead Windows desktop utility for monitoring real-time disk read/write activity, cumulative I/O volume, high-I/O applications, and anomaly events. It runs quietly in the system tray to help you spot unusual disk activity and investigate likely sources without adding unnecessary disk load.

![DiskIoStats overview showing real-time read/write speeds, trends, and cumulative totals across physical disks](docs/screenshots/overview.png)

*Rendered from the application UI using synthetic demo data (no personal device or application information).*

## Features

- **Physical disk monitoring (Windows)**: Live read, write, and total throughput, 60-point trend charts, and cumulative totals for three windows (since start, last 1 hour, and today), sourced from Windows `PhysicalDisk` cumulative counter deltas (excluding `_Total`).
- **Process I/O ranking & details**: Aggregated by application with sorting, search, active-only filter, hidden-app suppression, 60-second sparklines/trend charts, per-PID breakdowns, and executable path inspection.
- **Anomaly detection**: Detects Burst, Sustained High, and Low Sustained activity with global, per-disk, and per-application rules. Supports acknowledge, ignore once, snooze 1 hour, and permanent trust actions using neutral, non-alarmist wording.
- **History & reports**: SQLite (WAL) persistence with minute-level Replay, App Trends, Daily & Weekly summaries, heatmaps, and CSV/JSON exports.
- **Multi-language UI**: Built-in English (`en-US`) and Simplified Chinese (`zh-CN`). Defaults to `System` (Chinese locales use `zh-CN`; all other locales use `en-US`). Switching languages takes effect after restart.
- **Optional ETW attribution**: Attributes file read/write requests to target volumes via an independent, on-demand elevated helper (`DiskIoStats.TraceHost.exe`). Disabled by default.
- **Optional read-only SMART corroboration**: Displays power-on hours, SSD wear percentage, and cumulative counters alongside disk monitoring, with SSD wear threshold alerts and device-counter reconciliation. Disabled by default.
- **Desktop integration**: Single-instance execution, system tray menu with top-writer summary, configurable sampling intervals (1 / 5 / 10 / 30 s), light/dark/system themes, and optional start-with-Windows.

> **Scope note**: DiskIoStats does **not** perform disk cleanup, antivirus scanning, bad-sector scanning, temperature dashboards, or system optimization.

![History daily report showing cumulative physical disk read/write totals, coverage days, and daily bar charts](docs/screenshots/daily-report.png)

*History daily report rendered from the application UI using synthetic physical disk data.*

## Data Sources

Each data source keeps its own label and is never summed across layers:

| Layer | Source | Purpose |
| --- | --- | --- |
| Physical Disk I/O (Windows) | `PhysicalDisk` counters | Primary real-time metrics, totals, charts, and physical reports |
| Logical Volume I/O | `LogicalDisk` counters | Legacy volume reference, per-drive rules, and live CSV logging |
| Process I/O | `GetProcessIoCounters` | Approximate app ranking (includes non-disk I/O such as network/pipes) |
| File Requests (ETW) | Kernel FileIO trace | Optional per-volume attribution (includes page-cache requests; top-N per window) |
| SMART Corroboration | Read-only SMART snapshots | Optional SSD wear alerts and device-counter reconciliation |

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

Output is generated in `src/DiskIoStats/bin/Release/net8.0-windows/win-x64/publish/`.

- **Basic monitoring**: The self-contained single-file `DiskIoStats.exe` runs standalone without pre-installing .NET. Language packs are embedded directly in the main assembly (no satellite folders).
- **ETW attribution or SMART**: Keep the full publish folder so `DiskIoStats.TraceHost.exe` and its dependencies remain alongside `DiskIoStats.exe`, and ensure the target machine has the .NET 8 Desktop Runtime (x64). Both features prompt for UAC only when explicitly enabled.
- **Upgrading**: Exit the running instance from the system tray menu first, then extract the new release archive over the **entire folder** (do not replace only `DiskIoStats.exe`).

## Data, Permissions & Privacy

- Settings, SQLite history (`history.db`), and rolling logs are stored locally under `%AppData%\DiskIoStats\`.
- Live CSV export is disabled by default to avoid extra disk writes.
- Exported CSV headers and suggested filenames follow the active UI language; numeric values and ISO 8601 timestamps always use `CultureInfo.InvariantCulture`.
- Update-check and feedback endpoints are empty in source builds by default, resulting in zero outbound network traffic.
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
| `MinuteRetentionDays` | `90` | Retention for minute-level records (`14`–`365` days). |

## Project Structure

- `src/DiskIoStats/` — Main WPF application (`asInvoker`), including `Collector/`, `Stats/`, `Anomaly/`, `History/`, `Localization/`, `Ipc/`, `Support/`, `Export/`, `Tray/`, `Config/`, `ViewModels/`, `Views/`, and `Themes/`.
- `src/DiskIoStats.Attribution.Contracts/` — Shared IPC contracts (no external dependencies).
- `src/DiskIoStats.Attribution.Core/` — ETW attribution core.
- `src/DiskIoStats.TraceHost/` — On-demand elevated helper process (`requireAdministrator`) for ETW and read-only SMART.
- `tests/DiskIoStats.Tests/` — MSTest unit and integration tests.

## License

[MIT](LICENSE)
