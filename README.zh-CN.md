# DiskIoStats · 磁盘读写统计

[English](README.md) | 中文

DiskIoStats 是一款面向 Windows 10 / 11 x64 的磁盘读写监控工具。它在系统托盘常驻，帮助你看清哪块磁盘正在忙、读写量何时升高，以及哪些应用值得进一步排查。

![DiskIoStats 概览，显示三块物理盘的实时读写、趋势和分段累计量](docs/screenshots/overview.png)

*使用模拟演示数据渲染的应用界面截图（英文界面），不含真实设备或应用信息。*

## 功能

- 查看各物理磁盘的实时读写速度、趋势，以及本次运行、最近一小时、当天的累计读写量。
- 查看应用 I/O 排行和异常事件，按分钟回放历史，按日或按周汇总，并导出 CSV 报表。
- 内置英文（`en-US`）与简体中文（`zh-CN`）双语界面，默认跟随系统（中文系统使用简体中文，非中文系统使用英文）；设置中切换保存后重启生效，语言包内嵌于主程序集（无卫星目录）。
- 可选启用 ETW 文件 I/O 归因，按目标卷排查应用活动；也可启用只读 SMART 佐证和磨损告警。两项功能均通过独立辅助进程请求 UAC 授权。

物理盘总量来自 Windows `PhysicalDisk` 性能计数器。默认应用排行基于进程 I/O，也可能包含网络、管道和其他设备活动。ETW 统计文件请求量，用于排查读写来源。应用排行与 ETW 归因的数值各有口径，物理盘总量以设备计数器为准。

![历史日报，显示物理盘累计读写量、覆盖天数和每日读写条形图](docs/screenshots/daily-report.png)

*使用模拟物理盘数据渲染的历史日报界面截图。*

## 从源码运行

在装有 .NET 8 SDK 的 Windows x64 上，从仓库根目录执行以下命令。

```powershell
dotnet build DiskIoStats.sln -c Debug -p:RestoreLockedMode=true
dotnet run --project src/DiskIoStats -c Debug --no-build
```

构建后可用 `dotnet test DiskIoStats.sln -c Debug --no-build` 运行测试。

## 构建便携版

```powershell
dotnet restore DiskIoStats.sln --locked-mode
dotnet publish src/DiskIoStats -c Release -r win-x64 --no-restore
```

产物在 `src/DiskIoStats/bin/Release/net8.0-windows/win-x64/publish/`。基础监控可直接运行自包含的 `DiskIoStats.exe`。使用 ETW 或 SMART 时，请保留完整发布目录，让 `DiskIoStats.TraceHost.exe` 及其依赖与主程序同目录，并在目标机安装 .NET 8 Desktop Runtime x64。覆盖升级前请先在托盘右键「退出」，再解压新版本覆盖**整个目录**。

## 数据与权限

设置、SQLite 历史和日志保存在 `%AppData%\DiskIoStats\`。实时 CSV 日志默认关闭。导出 CSV 的表头和建议文件名随界面语言切换，数值与 ISO 8601 时间始终使用 `InvariantCulture`。源码默认未配置更新和反馈服务地址，这两项功能不会发起网络请求。分享问题报告前，请检查截图和导出文件中的进程名、文件路径和设备标识。

## 许可证

[MIT](LICENSE)
