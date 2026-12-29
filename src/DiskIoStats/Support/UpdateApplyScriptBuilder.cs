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

# Validate that a directory to delete is safe: non-empty, not a drive root, not the
# app directory, not an ancestor of the app directory, and strictly inside stagingDir
# (or equal to stagingDir itself only when AllowStagingRoot is explicitly set).
function Test-SafeSubdirForDelete {
    param(
        [string]$TargetPath,
        [string]$StagingRoot,
        [string]$AppDir,
        [switch]$AllowStagingRoot
    )
    if ([string]::IsNullOrWhiteSpace($TargetPath)) { return $false }
    try {
        $targetFull = [System.IO.Path]::GetFullPath($TargetPath)
        $stagingFull = [System.IO.Path]::GetFullPath($StagingRoot)
        $appFull = [System.IO.Path]::GetFullPath($AppDir)
    } catch {
        return $false
    }
    $target = $targetFull.TrimEnd('\', '/')
    $staging = $stagingFull.TrimEnd('\', '/')
    $app = $appFull.TrimEnd('\', '/')
    if ([string]::IsNullOrEmpty($target) -or [string]::IsNullOrEmpty($staging) -or [string]::IsNullOrEmpty($app)) { return $false }
    # Reject drive roots such as C: or C:\.
    if ($target -match '^[A-Za-z]:$') { return $false }
    if ($target.Equals($app, [System.StringComparison]::OrdinalIgnoreCase)) { return $false }
    # Never delete a directory that is an ancestor of the app directory.
    if ($app.StartsWith($target + '\', [System.StringComparison]::OrdinalIgnoreCase)) { return $false }
    if ($target.Equals($staging, [System.StringComparison]::OrdinalIgnoreCase)) {
        if ($AllowStagingRoot.IsPresent) {
            if ($staging -match '^[A-Za-z]:$') { return $false }
            return $true
        }
        return $false
    }
    return $target.StartsWith($staging + '\', [System.StringComparison]::OrdinalIgnoreCase)
}

function Remove-SafeSubdir {
    param(
        [string]$TargetPath,
        [string]$StagingRoot,
        [string]$AppDir,
        [switch]$AllowStagingRoot
    )
    $safe = $false
    if ($AllowStagingRoot.IsPresent) {
        $safe = Test-SafeSubdirForDelete -TargetPath $TargetPath -StagingRoot $StagingRoot -AppDir $AppDir -AllowStagingRoot
    } else {
        $safe = Test-SafeSubdirForDelete -TargetPath $TargetPath -StagingRoot $StagingRoot -AppDir $AppDir
    }
    if (-not $safe) {
        Write-PlanLog ("Refusing to delete unsafe path: " + $TargetPath)
        return
    }
    try {
        if ([System.IO.Directory]::Exists($TargetPath)) {
            Remove-Item -LiteralPath $TargetPath -Recurse -Force -ErrorAction Stop
        }
    } catch {
        Write-PlanLog ("Cleanup failed for " + $TargetPath + " : " + $_.Exception.Message)
    }
}

function Test-ProcessAlive {
    param([int]$ProcessId)
    try {
        $proc = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
        if ($null -eq $proc) { return $false }
        # HasExited can throw Access denied for an elevated process; treat as alive (conservative).
        try { return (-not $proc.HasExited) } catch { return $true }
    } catch {
        return $false
    }
}

# Relaunch the original executable after a pre-apply failure so the app does not
# silently disappear. Never overrides the caller's exit code.
function Try-RelaunchOriginal {
    if ($skipRelaunch) { return }
    try {
        if ([System.IO.File]::Exists($exePath)) {
            Start-Process -FilePath $exePath -WorkingDirectory $appDir | Out-Null
            Write-PlanLog ("Relaunched original executable: " + $exePath)
        }
    } catch {
        Write-PlanLog ("Relaunch original failed: " + $_.Exception.Message)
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
    $hadErrors = $false
    $srcFull = Normalize-DirPath $Source
    $dstFull = Normalize-DirPath $Destination
    if (-not [System.IO.Directory]::Exists($srcFull)) {
        throw "Source directory does not exist: $srcFull"
    }
    [System.IO.Directory]::CreateDirectory($dstFull) | Out-Null

    foreach ($file in [System.IO.Directory]::GetFiles($srcFull)) {
        $destFile = [System.IO.Path]::Combine($dstFull, [System.IO.Path]::GetFileName($file))
        if (-not (Copy-FileWithRetry -SourceFile $file -DestFile $destFile -MaxAttempts $MaxAttempts -RetryDelayMs $RetryDelayMs -ContinueOnError $ContinueOnError)) {
            $hadErrors = $true
        }
    }

    foreach ($dir in [System.IO.Directory]::GetDirectories($srcFull)) {
        $dirFull = Normalize-DirPath $dir
        $skip = $false
        foreach ($excluded in $ExcludeDirs) {
            if ([string]::IsNullOrWhiteSpace($excluded)) { continue }
            $ex = Normalize-DirPath $excluded
            # If the current source already lives inside an excluded root (payload/backup
            # nested under stagingDir), that exclusion must not skip its own children.
            if ($srcFull.Equals($ex, [System.StringComparison]::OrdinalIgnoreCase) -or
                $srcFull.StartsWith($ex + '\', [System.StringComparison]::OrdinalIgnoreCase)) { continue }
            if ($dirFull.Equals($ex, [System.StringComparison]::OrdinalIgnoreCase) -or
                $dirFull.StartsWith($ex + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
                $skip = $true
                break
            }
        }
        if ($skip) { continue }
        $childDest = [System.IO.Path]::Combine($dstFull, [System.IO.Path]::GetFileName($dirFull))
        if (-not (Copy-Tree -Source $dirFull -Destination $childDest -ExcludeDirs $ExcludeDirs -MaxAttempts $MaxAttempts -RetryDelayMs $RetryDelayMs -ContinueOnError $ContinueOnError)) {
            $hadErrors = $true
        }
    }

    # Return $true only when every file and subdirectory copied without error.
    return (-not $hadErrors)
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
    $ok = $true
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
                $ok = $false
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
            if (-not (Remove-ExtraEntries -AppDir $dirFull -BackupDir $backupSub -ExcludeDirs $ExcludeDirs)) {
                $ok = $false
            }
        } else {
            try {
                [System.IO.Directory]::Delete($dirFull, $true)
                Write-PlanLog ("Rollback removed extra directory: " + $dirFull)
            } catch {
                $ok = $false
                Write-PlanLog ("Rollback could not remove directory: " + $dirFull + " : " + $_.Exception.Message)
            }
        }
    }
    return $ok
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
        Try-RelaunchOriginal
        exit 40
    }
    if (-not [System.IO.Directory]::Exists($payloadDir)) {
        Write-PlanLog ("Payload directory missing: " + $payloadDir)
        Try-RelaunchOriginal
        exit 41
    }
    $payloadExe = Join-Path $payloadDir $expectedExeName
    if (-not [System.IO.File]::Exists($payloadExe)) {
        Write-PlanLog ("Payload executable missing: " + $payloadExe)
        Try-RelaunchOriginal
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
            } elseif ([string]::IsNullOrWhiteSpace($procPath)) {
                # Elevated TraceHost path is unreadable for a non-elevated script
                # (Path and CIM ExecutablePath are both empty). Conservatively treat it as
                # alive during the 10s wait window so it can exit gracefully with the parent,
                # and only attempt Stop-Process after the deadline.
                $alive += $proc
            }
            # Non-empty path outside appPrefix belongs to another install: ignore it.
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
                Try-RelaunchOriginal
                exit 30
            }
            break
        }
        Start-Sleep -Milliseconds 250
    }

    Remove-SafeSubdir -TargetPath $backupDir -StagingRoot $stagingDir -AppDir $appDir
    try {
        [System.IO.Directory]::CreateDirectory($backupDir) | Out-Null
        $null = Copy-Tree -Source $appDir -Destination $backupDir -ExcludeDirs @($backupDir, $stagingDir) -MaxAttempts 3 -RetryDelayMs 200 -ContinueOnError $false
    } catch {
        Write-PlanLog ("Backup failed: " + $_.Exception.Message)
        Remove-SafeSubdir -TargetPath $backupDir -StagingRoot $stagingDir -AppDir $appDir
        Try-RelaunchOriginal
        exit 50
    }

    try {
        $null = Copy-Tree -Source $payloadDir -Destination $appDir -ExcludeDirs @($backupDir, $stagingDir) -MaxAttempts 11 -RetryDelayMs 500 -ContinueOnError $false
    } catch {
        Write-PlanLog ("Overwrite failed: " + $_.Exception.Message)
        $rollbackOk = $true
        try {
            if (-not (Remove-ExtraEntries -AppDir $appDir -BackupDir $backupDir -ExcludeDirs @($backupDir, $stagingDir))) {
                $rollbackOk = $false
                Write-PlanLog ("Rollback cleanup incomplete: extra entries could not be removed.")
            }
        } catch {
            $rollbackOk = $false
            Write-PlanLog ("Rollback cleanup warning: " + $_.Exception.Message)
        }
        try {
            if (-not (Copy-Tree -Source $backupDir -Destination $appDir -ExcludeDirs @($backupDir, $stagingDir) -MaxAttempts 3 -RetryDelayMs 200 -ContinueOnError $true)) {
                $rollbackOk = $false
                Write-PlanLog ("Rollback copy incomplete: one or more files failed to restore.")
            }
        } catch {
            $rollbackOk = $false
            Write-PlanLog ("Rollback failed: " + $_.Exception.Message)
        }
        if (-not $skipRelaunch -and [System.IO.File]::Exists($exePath)) {
            try {
                Start-Process -FilePath $exePath -WorkingDirectory $appDir | Out-Null
            } catch {
                Write-PlanLog ("Relaunch after rollback failed: " + $_.Exception.Message)
            }
        }
        # P2R-H2: only remove backupDir after a fully successful rollback; otherwise keep it
        # for manual recovery. Cleanup always goes through the safe-boundary helper.
        if ($rollbackOk) {
            Remove-SafeSubdir -TargetPath $backupDir -StagingRoot $stagingDir -AppDir $appDir
        } else {
            Write-PlanLog ("Rollback did not fully succeed; backup kept at: " + $backupDir)
        }
        Remove-SafeSubdir -TargetPath $payloadDir -StagingRoot $stagingDir -AppDir $appDir
        exit 60
    }

    Remove-SafeSubdir -TargetPath $backupDir -StagingRoot $stagingDir -AppDir $appDir
    Remove-SafeSubdir -TargetPath $payloadDir -StagingRoot $stagingDir -AppDir $appDir
    Remove-SafeSubdir -TargetPath $stagingDir -StagingRoot $stagingDir -AppDir $appDir -AllowStagingRoot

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
    Try-RelaunchOriginal
    exit 90
}
""";
}
