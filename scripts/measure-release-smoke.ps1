param(
    [string]$ExePath = (Join-Path $PSScriptRoot '..\src\DiskIoStats\bin\Release\net8.0-windows\win-x64\publish\DiskIoStats.exe'),
    [int]$WarmupSeconds = 10,
    [int]$SampleSeconds = 60
)

$ErrorActionPreference = 'Stop'

$resolvedExe = Resolve-Path $ExePath
$existing = Get-Process -Name DiskIoStats -ErrorAction SilentlyContinue
if ($existing) {
    throw "DiskIoStats is already running. Close it before running this smoke test so the script does not target the wrong instance."
}

$csvPath = Join-Path $env:APPDATA 'DiskIoStats\logs\disk-io.csv'
$csvStartLength = if (Test-Path $csvPath) { (Get-Item $csvPath).Length } else { 0 }

$process = Start-Process -FilePath $resolvedExe -PassThru
try {
    Start-Sleep -Seconds $WarmupSeconds

    $process.Refresh()
    if ($process.HasExited) {
        throw "DiskIoStats exited during warmup with exit code $($process.ExitCode)."
    }

    $cpuStart = $process.CPU
    $wsStart = $process.WorkingSet64
    $privateStart = $process.PrivateMemorySize64

    Start-Sleep -Seconds $SampleSeconds

    $process.Refresh()
    if ($process.HasExited) {
        throw "DiskIoStats exited during sampling with exit code $($process.ExitCode)."
    }

    $cpuEnd = $process.CPU
    $wsEnd = $process.WorkingSet64
    $privateEnd = $process.PrivateMemorySize64
    $csvEndLength = if (Test-Path $csvPath) { (Get-Item $csvPath).Length } else { 0 }

    [pscustomobject]@{
        ExePath = $resolvedExe.Path
        ProcessId = $process.Id
        MainWindowTitle = $process.MainWindowTitle
        Responding = $process.Responding
        WarmupSeconds = $WarmupSeconds
        SampleSeconds = $SampleSeconds
        CpuDeltaSeconds = [math]::Round($cpuEnd - $cpuStart, 3)
        ApproxCpuPercentOneCore = [math]::Round((($cpuEnd - $cpuStart) / $SampleSeconds) * 100, 2)
        WorkingSetStartMB = [math]::Round($wsStart / 1MB, 2)
        WorkingSetEndMB = [math]::Round($wsEnd / 1MB, 2)
        PrivateMemoryStartMB = [math]::Round($privateStart / 1MB, 2)
        PrivateMemoryEndMB = [math]::Round($privateEnd / 1MB, 2)
        CsvPath = $csvPath
        CsvBytesWritten = $csvEndLength - $csvStartLength
    } | ConvertTo-Json
}
finally {
    $running = Get-Process -Id $process.Id -ErrorAction SilentlyContinue
    if ($running) {
        Stop-Process -Id $process.Id -Force
    }
}
