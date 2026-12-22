namespace DiskIoStats.Support;

internal sealed record UpdateApplyPlan(
    int ParentPid,
    string AppDir,
    string PayloadDir,
    string BackupDir,
    string ExePath,
    string ExpectedExeName,
    string LogPath,
    string StagingDir,
    int WaitTimeoutSeconds = 30,
    bool SkipRelaunch = false)
{
    public string BuildScriptContent() => UpdateApplyScriptBuilder.BuildScriptContent();
}

/// <summary>
/// 生成纯 ASCII 的独立覆盖重启脚本(PowerShell 5.1)。外部路径只经 plan.json 传入,
/// 不拼接进脚本文本,避免任意代码注入与代码页乱码。
/// </summary>
internal static class UpdateApplyScriptBuilder
{
    public static string BuildScriptContent()
    {
        return ScriptTemplate;
    }

    private const string ScriptTemplate = """
param([Parameter(Mandatory=$true)][string]$PlanPath)

$ErrorActionPreference = 'Stop'

try {
    $planText = [System.IO.File]::ReadAllText($PlanPath, [System.Text.Encoding]::UTF8)
    $plan = $planText | ConvertFrom-Json
} catch {
    try {
        $fallbackLog = $PlanPath + '.log'
        [System.IO.File]::AppendAllText($fallbackLog, "Failed to read plan: " + $_.Exception.Message + "`r`n")
    } catch { }
    exit 10
}

function Write-PlanLog {
    param([string]$Message)
    try {
        $logPath = [string]$plan.logPath
        if ([string]::IsNullOrWhiteSpace($logPath)) { return }
        $logDir = [System.IO.Path]::GetDirectoryName($logPath)
        if (-not [string]::IsNullOrWhiteSpace($logDir) -and -not [System.IO.Directory]::Exists($logDir)) {
            [System.IO.Directory]::CreateDirectory($logDir) | Out-Null
        }
        $line = "[{0}] {1}`r`n" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Message
        $utf8 = New-Object System.Text.UTF8Encoding($false)
        [System.IO.File]::AppendAllText($logPath, $line, $utf8)
    } catch { }
}

function Normalize-DirPath {
    param([string]$PathValue)
    if ([string]::IsNullOrWhiteSpace($PathValue)) { return '' }
    $full = [System.IO.Path]::GetFullPath($PathValue)
    return $full.TrimEnd('\')
}

function Test-ProcessAlive {
    param([int]$ProcessId)
    try {
        $proc = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
        if ($null -eq $proc) { return $false }
        try { return (-not $proc.HasExited) } catch { return $false }
    } catch {
        return $false
    }
}

function Copy-Tree {
    param(
        [string]$Source,
        [string]$Destination,
        [string[]]$ExcludeDirs,
        [int]$MaxAttempts,
        [int]$RetryDelayMs,
        [bool]$ContinueOnError
    )
    $srcFull = Normalize-DirPath $Source
    $dstFull = Normalize-DirPath $Destination
    if (-not [System.IO.Directory]::Exists($srcFull)) {
        throw "Source directory does not exist: $srcFull"
    }
    [System.IO.Directory]::CreateDirectory($dstFull) | Out-Null

    foreach ($file in [System.IO.Directory]::GetFiles($srcFull)) {
        $destFile = [System.IO.Path]::Combine($dstFull, [System.IO.Path]::GetFileName($file))
        Copy-FileWithRetry -SourceFile $file -DestFile $destFile -MaxAttempts $MaxAttempts -RetryDelayMs $RetryDelayMs -ContinueOnError $ContinueOnError
    }

    foreach ($dir in [System.IO.Directory]::GetDirectories($srcFull)) {
        $dirFull = Normalize-DirPath $dir
        $skip = $false
        foreach ($excluded in $ExcludeDirs) {
            if ([string]::IsNullOrWhiteSpace($excluded)) { continue }
            $ex = Normalize-DirPath $excluded
            if ($dirFull.Equals($ex, [System.StringComparison]::OrdinalIgnoreCase) -or
                $dirFull.StartsWith($ex + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
                $skip = $true
                break
            }
        }
        if ($skip) { continue }
        $childDest = [System.IO.Path]::Combine($dstFull, [System.IO.Path]::GetFileName($dirFull))
        Copy-Tree -Source $dirFull -Destination $childDest -ExcludeDirs $ExcludeDirs -MaxAttempts $MaxAttempts -RetryDelayMs $RetryDelayMs -ContinueOnError $ContinueOnError
    }
}

function Copy-FileWithRetry {
    param(
        [string]$SourceFile,
        [string]$DestFile,
        [int]$MaxAttempts,
        [int]$RetryDelayMs,
        [bool]$ContinueOnError
    )
    if ($MaxAttempts -lt 1) { $MaxAttempts = 1 }
    $lastError = $null
    for ($attempt = 0; $attempt -lt $MaxAttempts; $attempt++) {
        try {
            $destDir = [System.IO.Path]::GetDirectoryName($DestFile)
            if (-not [string]::IsNullOrWhiteSpace($destDir) -and -not [System.IO.Directory]::Exists($destDir)) {
                [System.IO.Directory]::CreateDirectory($destDir) | Out-Null
            }
            [System.IO.File]::Copy($SourceFile, $DestFile, $true)
            return $true
        } catch {
            $lastError = $_
            if ($attempt + 1 -lt $MaxAttempts) {
                Start-Sleep -Milliseconds $RetryDelayMs
            }
        }
    }
    if ($ContinueOnError) {
        Write-PlanLog ("Copy failed (ignored): " + $SourceFile + " -> " + $DestFile + " : " + $lastError.Exception.Message)
        return $false
    }
    throw $lastError
}

function Remove-ExtraEntries {
    param(
        [string]$AppDir,
        [string]$BackupDir,
        [string[]]$ExcludeDirs
    )
    $appFull = Normalize-DirPath $AppDir
    $backupFull = Normalize-DirPath $BackupDir
    foreach ($file in [System.IO.Directory]::GetFiles($appFull)) {
        $name = [System.IO.Path]::GetFileName($file)
        $backupFile = [System.IO.Path]::Combine($backupFull, $name)
        if (-not [System.IO.File]::Exists($backupFile)) {
            try {
                [System.IO.File]::Delete($file)
                Write-PlanLog ("Rollback removed extra file: " + $file)
            } catch {
                Write-PlanLog ("Rollback could not remove file: " + $file + " : " + $_.Exception.Message)
            }
        }
    }
    foreach ($dir in [System.IO.Directory]::GetDirectories($appFull)) {
        $dirFull = Normalize-DirPath $dir
        $skip = $false
        foreach ($excluded in $ExcludeDirs) {
            if ([string]::IsNullOrWhiteSpace($excluded)) { continue }
            $ex = Normalize-DirPath $excluded
            if ($dirFull.Equals($ex, [System.StringComparison]::OrdinalIgnoreCase) -or
                $dirFull.StartsWith($ex + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
                $skip = $true
                break
            }
        }
        if ($skip) { continue }
        $name = [System.IO.Path]::GetFileName($dirFull)
        $backupSub = [System.IO.Path]::Combine($backupFull, $name)
        if ([System.IO.Directory]::Exists($backupSub)) {
            Remove-ExtraEntries -AppDir $dirFull -BackupDir $backupSub -ExcludeDirs $ExcludeDirs
        } else {
            try {
                [System.IO.Directory]::Delete($dirFull, $true)
                Write-PlanLog ("Rollback removed extra directory: " + $dirFull)
            } catch {
                Write-PlanLog ("Rollback could not remove directory: " + $dirFull + " : " + $_.Exception.Message)
            }
        }
    }
}

try {
    $parentPid = [int]$plan.parentPid
    $waitTimeout = 30
    if ($null -ne $plan.waitTimeoutSeconds) { $waitTimeout = [int]$plan.waitTimeoutSeconds }
    if ($waitTimeout -lt 1) { $waitTimeout = 1 }
    $deadline = (Get-Date).AddSeconds($waitTimeout)
    while (Test-ProcessAlive -ProcessId $parentPid) {
        if ((Get-Date) -ge $deadline) {
            Write-PlanLog ("Parent process " + $parentPid + " did not exit within " + $waitTimeout + " seconds.")
            exit 20
        }
        Start-Sleep -Milliseconds 100
    }

    $appDir = Normalize-DirPath ([string]$plan.appDir)
    $payloadDir = Normalize-DirPath ([string]$plan.payloadDir)
    $backupDir = Normalize-DirPath ([string]$plan.backupDir)
    $stagingDir = Normalize-DirPath ([string]$plan.stagingDir)
    $exePath = [System.IO.Path]::GetFullPath([string]$plan.exePath)
    $expectedExeName = [string]$plan.expectedExeName
    $skipRelaunch = $false
    if ($null -ne $plan.skipRelaunch) { $skipRelaunch = [bool]$plan.skipRelaunch }

    if (-not [System.IO.Directory]::Exists($appDir)) {
        Write-PlanLog ("App directory missing: " + $appDir)
        exit 40
    }
    if (-not [System.IO.Directory]::Exists($payloadDir)) {
        Write-PlanLog ("Payload directory missing: " + $payloadDir)
        exit 41
    }
    $payloadExe = Join-Path $payloadDir $expectedExeName
    if (-not [System.IO.File]::Exists($payloadExe)) {
        Write-PlanLog ("Payload executable missing: " + $payloadExe)
        exit 42
    }

    $appPrefix = $appDir + '\'
    $traceDeadline = (Get-Date).AddSeconds(10)
    while ($true) {
        $traceProcs = @()
        try {
            $traceProcs = @(Get-Process -Name 'DiskIoStats.TraceHost' -ErrorAction SilentlyContinue)
        } catch { $traceProcs = @() }
        $alive = @()
        foreach ($proc in $traceProcs) {
            $procPath = $null
            try { $procPath = $proc.Path } catch { $procPath = $null }
            if ([string]::IsNullOrWhiteSpace($procPath)) {
                try {
                    $cimProc = Get-CimInstance Win32_Process -Filter ("ProcessId=" + $proc.Id) -ErrorAction SilentlyContinue
                    if ($null -ne $cimProc) { $procPath = [string]$cimProc.ExecutablePath }
                } catch {
                    $procPath = $null
                }
            }
            if (-not [string]::IsNullOrWhiteSpace($procPath) -and
                $procPath.StartsWith($appPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
                $alive += $proc
            }
        }
        if ($alive.Count -eq 0) { break }
        if ((Get-Date) -ge $traceDeadline) {
            foreach ($proc in $alive) {
                try { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue } catch { }
            }
            Start-Sleep -Milliseconds 500
            $stillAlive = @()
            foreach ($proc in $alive) {
                if (Test-ProcessAlive -ProcessId $proc.Id) { $stillAlive += $proc }
            }
            if ($stillAlive.Count -gt 0) {
                Write-PlanLog "TraceHost process is still running; aborting update without modifying app directory."
                exit 30
            }
            break
        }
        Start-Sleep -Milliseconds 250
    }

    if ([System.IO.Directory]::Exists($backupDir)) {
        try { Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction Stop } catch { }
    }
    try {
        [System.IO.Directory]::CreateDirectory($backupDir) | Out-Null
        Copy-Tree -Source $appDir -Destination $backupDir -ExcludeDirs @($backupDir, $stagingDir) -MaxAttempts 3 -RetryDelayMs 200 -ContinueOnError $false
    } catch {
        Write-PlanLog ("Backup failed: " + $_.Exception.Message)
        try { if ([System.IO.Directory]::Exists($backupDir)) { Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction Stop } } catch { }
        exit 50
    }

    try {
        Copy-Tree -Source $payloadDir -Destination $appDir -ExcludeDirs @($backupDir, $stagingDir) -MaxAttempts 11 -RetryDelayMs 500 -ContinueOnError $false
    } catch {
        Write-PlanLog ("Overwrite failed: " + $_.Exception.Message)
        try {
            Remove-ExtraEntries -AppDir $appDir -BackupDir $backupDir -ExcludeDirs @($backupDir, $stagingDir)
        } catch {
            Write-PlanLog ("Rollback cleanup warning: " + $_.Exception.Message)
        }
        try {
            Copy-Tree -Source $backupDir -Destination $appDir -ExcludeDirs @($backupDir, $stagingDir) -MaxAttempts 3 -RetryDelayMs 200 -ContinueOnError $true
        } catch {
            Write-PlanLog ("Rollback failed: " + $_.Exception.Message)
        }
        if (-not $skipRelaunch -and [System.IO.File]::Exists($exePath)) {
            try {
                Start-Process -FilePath $exePath -WorkingDirectory $appDir | Out-Null
            } catch {
                Write-PlanLog ("Relaunch after rollback failed: " + $_.Exception.Message)
            }
        }
        exit 60
    }

    try { if ([System.IO.Directory]::Exists($backupDir)) { Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction Stop } } catch { }
    try { if ([System.IO.Directory]::Exists($payloadDir)) { Remove-Item -LiteralPath $payloadDir -Recurse -Force -ErrorAction Stop } } catch { }
    try { if ([System.IO.Directory]::Exists($stagingDir)) { Remove-Item -LiteralPath $stagingDir -Recurse -Force -ErrorAction Stop } } catch { }

    if ($skipRelaunch) {
        Write-PlanLog "Update applied; relaunch skipped."
        exit 0
    }

    try {
        Start-Process -FilePath $exePath -WorkingDirectory $appDir | Out-Null
    } catch {
        Write-PlanLog ("Relaunch failed: " + $_.Exception.Message)
        exit 70
    }
    Write-PlanLog "Update applied and relaunched."
    exit 0
} catch {
    Write-PlanLog ("Unexpected error: " + $_.Exception.Message)
    exit 90
}
""";
}
