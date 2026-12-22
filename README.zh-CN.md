# DiskIoStats · Windows 磁盘读写监控与 SSD 写入量统计

[English](README.md) | 中文

[![Latest Release](https://img.shields.io/github/v/release/NanokoChn/DiskIoStats?include_prereleases&label=release)](https://github.com/NanokoChn/DiskIoStats/releases)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0078D4)](https://github.com/NanokoChn/DiskIoStats/releases)
[![License: MIT](https://img.shields.io/github/license/NanokoChn/DiskIoStats)](LICENSE)

免费开源、轻量便携的 Windows 10/11 磁盘/硬盘读写监控工具，常驻系统托盘。帮助你实时查看物理盘读写速度、SSD 累计写入量、后台高读写程序排行、异常提醒与历史记录，低开销运行，不额外拖慢硬盘。

![DiskIoStats Windows 磁盘读写监控主界面，显示物理盘实时读写速度、趋势图与高读写应用排行](docs/screenshots/overview.png)

*使用模拟演示数据渲染的应用界面截图（英文界面，软件内置中英双语），不含真实设备或应用信息。*

## 功能

- **物理盘实时读写监控（Windows）**：显示各物理盘的实时读/写/总速度、60 点趋势图，以及本次运行、最近 1 小时、当天的累计读写量；数据源为 Windows `PhysicalDisk` 累积计数器差分（排除 `_Total`）。
- **应用与进程读写排行**：按应用聚合排序，支持搜索、仅看活跃、会话内隐藏、60 秒走势图、按 PID 展开实例和可执行文件路径查看，快速定位后台频繁读写硬盘的程序。
- **异常读写提醒**：支持短时大量（Burst）、持续高速（Sustained High）和低速长时（Low Sustained）三类检测，提供全局/按盘/按应用规则，以及确认、本次忽略、暂停 1 小时、永久信任操作；采用中性提示措辞，不制造焦虑。
- **历史记录与日报周报**：基于 SQLite（WAL）本地持久化，支持按分钟回放、应用趋势、日报/周报汇总、热力图以及 CSV/JSON 导出。
- **中英双语界面**：内置英文（`en-US`）与简体中文（`zh-CN`），默认跟随系统（中文系统使用 `zh-CN`，非中文系统使用 `en-US`）；在设置中切换保存后重启生效，语言包内嵌于主程序集（无卫星目录）。
- **可选 ETW 文件 I/O 归因**：按目标卷排查应用的文件读写请求来源，通过独立辅助进程 `DiskIoStats.TraceHost.exe` 按需请求 UAC 授权，默认关闭。
- **可选只读 SMART 佐证与 SSD 磨损告警**：展示通电时长、SSD 磨损/健康百分比与累计读写计数，支持磨损阈值告警和与 OS 侧统计的对账校验，默认关闭。
- **桌面集成**：单实例运行、托盘菜单显示当前写入最高程序、可配置采样周期（1 / 5 / 10 / 30 秒）、浅色/暗色/跟随系统主题以及可选开机自启。

> **范围说明**：DiskIoStats 专注磁盘读写监控，**不做**垃圾清理、杀毒、坏道修复、温度看板或系统优化。

![DiskIoStats 历史日报界面，显示物理盘累计读写总量、覆盖天数与每日读写条形图](docs/screenshots/daily-report.png)

*使用模拟物理盘数据渲染的历史日报界面截图。*

## 下载便携版

前往 [GitHub Releases](https://github.com/NanokoChn/DiskIoStats/releases) 下载最新的 Windows 10/11 x64 便携版压缩包（每个版本均附带 `.sha256` 校验文件）。

- **基础监控**：解压后直接运行自包含的 `DiskIoStats.exe`，无需预装 .NET 运行时。
- **启用 ETW 归因或 SMART**：请保留**完整解压目录**，确保 `DiskIoStats.TraceHost.exe` 及其依赖与主程序同目录，并在目标机安装 .NET 8 Desktop Runtime x64。两项功能仅在手动开启时弹出 UAC。
- **覆盖升级**：请先在系统托盘右键「退出」彻底关闭程序，再解压新版本覆盖**整个目录**（不要只替换 `DiskIoStats.exe`）。

## 数据来源说明

各数据源保持独立口径与标注，不跨层相加：

| 层级 | 数据源 | 用途 |
| --- | --- | --- |
| 物理盘 I/O（Windows） | `PhysicalDisk` 计数器 | 主统计：实时读写速度、分段累计、趋势图与物理盘报表 |
| 逻辑卷 I/O | `LogicalDisk` 计数器 | 旧卷参考、按盘符规则与可选实时 CSV 日志 |
| 进程 I/O | `GetProcessIoCounters` | 应用排行近似定位（可能包含网络、管道等非磁盘 I/O） |
| 文件请求（ETW） | Kernel FileIO 跟踪 | 可选按目标卷归因（含页缓存请求；每窗口 Top-N） |
| SMART 佐证 | 只读 SMART 快照 | 可选 SSD 磨损告警与设备计数对账校验 |

## 常见问题（FAQ）

### 怎么看 Windows 下是哪个软件在频繁读写硬盘？
打开「应用排行」即可按写入速度、近 1 小时写入或总速度排序（基于 Windows `GetProcessIoCounters`）。由于进程 I/O 可能包含网络或管道流量，如需进一步排查写入到某块目标卷的文件请求，可在「设置 → 性能」中开启可选的 **ETW 精准归因**。

### 和任务管理器、资源监视器有什么区别？
系统自带的任务管理器与资源监视器只能看瞬时状态。DiskIoStats 常驻托盘，自动记录本次/近 1 小时/当天/按日累计的硬盘读写量，支持按分钟历史回放、持续异常提醒和可选的 SMART 磨损对账，即使读写高峰过去几小时或几天也能回溯排查。

### 常驻后台会不会增加 SSD 写入和磨损？
程序按低侵入原则设计：实时 CSV 日志默认关闭，后台采样周期可调（1 / 5 / 10 / 30 秒），历史数据以聚合方式写入本地 SQLite（WAL），不会持续逐条落盘。

### 需要管理员权限吗？
不需要。基础物理盘监控、应用排行、异常提醒与历史报表均以普通权限运行（`asInvoker`）。仅在你主动开启可选的 ETW 归因或只读 SMART 佐证时，独立的 `DiskIoStats.TraceHost.exe` 辅助进程才会触发 UAC。

## 从源码运行

在装有 .NET 8 SDK 的 Windows x64 上，从仓库根目录执行：

```powershell
dotnet build DiskIoStats.sln -c Debug -p:RestoreLockedMode=true
dotnet run --project src/DiskIoStats -c Debug --no-build
```

构建后运行测试：

```powershell
dotnet test DiskIoStats.sln -c Debug --no-build
```

## 构建便携版

```powershell
dotnet restore DiskIoStats.sln --locked-mode
dotnet publish src/DiskIoStats -c Release -r win-x64 --no-restore
```

产物位于 `src/DiskIoStats/bin/Release/net8.0-windows/win-x64/publish/`。语言包已内嵌于主程序集，不生成卫星目录。

## 数据与权限

- 设置、SQLite 历史（`history.db`）和滚动日志均保存在本地 `%AppData%\DiskIoStats\`。
- 实时 CSV 日志默认关闭，避免工具自身产生额外写盘。
- 导出 CSV 的表头和建议文件名随界面语言切换，数值与 ISO 8601 时间始终使用 `CultureInfo.InvariantCulture`。
- 可选通过 GitHub Releases 直连检查更新（手动点击，或开启默认关闭的 `CheckGitHubUpdatesOnStartup`），经 SHA-256 校验后整目录备份覆盖并自动重启；旧版发布服务器地址默认为空，不点击且未开启开关时零出站网络请求。
- 分享截图或导出文件前，请检查其中的进程名、文件路径和设备标识。

## 常用配置（`%AppData%\DiskIoStats\settings.json`）

| 配置项 | 默认值 | 说明 |
| --- | --- | --- |
| `Language` | `"System"` | `"System"`、`"zh-CN"` 或 `"en-US"`。中文系统用 `zh-CN`，非中文系统用 `en-US`；保存后重启生效。 |
| `Theme` | `"System"` | `"System"`、`"Light"` 或 `"Dark"`，保存后即时生效。 |
| `SampleIntervalSeconds` | `1` | 物理盘/逻辑卷采样周期（`1` / `5` / `10` / `30` 秒）。 |
| `ProcessSampleIntervalSeconds` | `5` | 应用排行采样周期（秒）。 |
| `CsvExportEnabled` | `false` | 是否开启逻辑卷实时 CSV 滚动日志。 |
| `ActualDiskAttribution.Enabled` | `false` | 是否开启可选 ETW 归因（需 UAC）。 |
| `Smart.Enabled` | `false` | 是否开启可选只读 SMART 佐证（需 UAC）。 |
| `CheckGitHubUpdatesOnStartup` | `false` | 是否在启动时直连 GitHub Releases 检查更新（默认 `false`；手动检查始终在 **设置 → 常规 → 关于本软件** 可用）。 |
| `MinuteRetentionDays` | `90` | 分钟明细保留天数（`14`–`365` 天）。 |

## 项目结构

- `src/DiskIoStats/` — 主 WPF 应用（`asInvoker`），含 `Collector/`、`Stats/`、`Anomaly/`、`History/`、`Localization/`、`Ipc/`、`Support/`、`Export/`、`Tray/`、`Config/`、`ViewModels/`、`Views/`、`Themes/`。
- `src/DiskIoStats.Attribution.Contracts/` — 跨进程 IPC 契约（无外部依赖）。
- `src/DiskIoStats.Attribution.Core/` — ETW 归因核心。
- `src/DiskIoStats.TraceHost/` — 按需提权辅助进程（`requireAdministrator`），负责 ETW 与只读 SMART。
- `tests/DiskIoStats.Tests/` — MSTest 单元与集成测试。

## 许可证

[MIT](LICENSE)
