[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidateRange(1, 2147483647)] [int]$ParentPid,
    [Parameter(Mandatory)] [string]$InstallDirectory,
    [Parameter(Mandatory)] [string]$StagingDirectory
)

$ErrorActionPreference = 'Stop'
$files = @(
    'LuoDian.App.exe'
    'LuoDian.App.dll'
    'LuoDian.App.deps.json'
    'LuoDian.App.runtimeconfig.json'
    'LuoDian.Host.exe'
    'LuoDian.Host.dll'
    'LuoDian.Host.deps.json'
    'LuoDian.Host.runtimeconfig.json'
    'LuoDian.Core.dll'
    'LuoDian.Protocol.dll'
    'apply-update.ps1'
)

function Get-AbsolutePath([string]$Path) {
    if ($Path -notmatch '^[a-zA-Z]:[\\/]') {
        throw 'The updater requires an absolute local path.'
    }
    $full = [IO.Path]::GetFullPath($Path)
    if ($full -eq [IO.Path]::GetPathRoot($full)) {
        return $full
    }
    return $full.TrimEnd('\', '/')
}

function Assert-RegularItem([string]$Path, [bool]$IsDirectory) {
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.PSIsContainer -ne $IsDirectory -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected update file or directory at $Path"
    }
}

function Enter-UpdateMutex([Threading.Mutex]$Mutex, [int]$Milliseconds) {
    try {
        return $Mutex.WaitOne($Milliseconds)
    } catch [Threading.AbandonedMutexException] {
        return $true
    }
}

function Get-UpdateFileHash([string]$Path) {
    # Windows PowerShell can run without the optional Utility module on PATH.
    $algorithm = [Security.Cryptography.SHA256]::Create()
    try {
        $stream = [IO.File]::OpenRead($Path)
        try {
            return [Convert]::ToBase64String($algorithm.ComputeHash($stream))
        } finally {
            $stream.Dispose()
        }
    } finally {
        $algorithm.Dispose()
    }
}

function Remove-TemporaryFiles([string]$Directory, [string[]]$Names) {
    # Remove only the updater's own known scratch files.
    if (!$Directory -or ![IO.Directory]::Exists($Directory)) { return }
    try {
        Assert-RegularItem $Directory $true
        foreach ($name in $Names) {
            [IO.File]::Delete((Join-Path $Directory $name))
        }
        [IO.Directory]::Delete($Directory, $false)
    } catch {
        # An open or unexpected file may remain for later cleanup.
    }
}

$updaterLock = $null
$desktopLock = $null
$ownsUpdater = $false
$ownsDesktop = $false
$parentExited = $false
$sentReady = $false
$completed = $false
$rollbackFailed = $false
$parentProcess = $null
$newProcess = $null
$logFile = $null
$scratch = $null
$incoming = $null
$backup = $null
$changed = [Collections.Generic.List[string]]::new()
$existing = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)

try {
    $install = Get-AbsolutePath $InstallDirectory
    $payload = Get-AbsolutePath $StagingDirectory
    $stage = [IO.Path]::GetDirectoryName($payload)
    $tempRoot = Get-AbsolutePath ([IO.Path]::GetTempPath())
    if ($stage -ne (Get-AbsolutePath $PSScriptRoot) -or
        [IO.Path]::GetFileName($payload) -ne 'payload' -or
        [IO.Path]::GetDirectoryName($stage) -ne $tempRoot -or
        ![IO.Path]::GetFileName($stage).StartsWith('SavePop-update-', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Invalid SavePop updater staging directory.'
    }
    Assert-RegularItem $stage $true
    Assert-RegularItem $payload $true
    Assert-RegularItem $install $true
    $logFile = Join-Path $stage 'update-error.log'
    $ready = Join-Path $payload 'ready'
    $appReady = Join-Path $payload 'app-ready'
    if ((Test-Path -LiteralPath $ready) -or (Test-Path -LiteralPath $appReady)) {
        throw 'This update has already been started.'
    }
    $app = Join-Path $install 'LuoDian.App.exe'
    $parentProcess = [Diagnostics.Process]::GetProcessById($ParentPid)
    $null = $parentProcess.Handle
    if ($parentProcess.MainModule.FileName -ne $app) {
        throw 'The update request did not come from this SavePop installation.'
    }

    $updaterLock = [Threading.Mutex]::new($false, 'Local\LuoDian.Update.v1')
    $ownsUpdater = Enter-UpdateMutex $updaterLock 0
    if (!$ownsUpdater) { throw 'SavePop update already running.' }
    foreach ($name in $files) {
        Assert-RegularItem (Join-Path $payload $name) $false
    }
    $expectedVersion = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $payload 'LuoDian.App.dll')).Version

    [IO.File]::WriteAllText($ready, 'ready')
    $sentReady = $true
    if (!$parentProcess.WaitForExit(60000)) {
        throw 'SavePop did not exit before the update timed out.'
    }
    $parentExited = $true

    # The app uses this same mutex. A browser request cannot start it halfway through the swap.
    $desktopLock = [Threading.Mutex]::new($false, 'Local\LuoDian.Desktop.v1')
    $ownsDesktop = Enter-UpdateMutex $desktopLock 5000
    if (!$ownsDesktop) { throw 'SavePop restarted before the update could begin.' }

    # Keep replacement files on the install volume so File.Replace is atomic.
    $scratch = Join-Path $install ('.savepop-update-' + [Guid]::NewGuid().ToString('N'))
    $incoming = Join-Path $scratch 'incoming'
    $backup = Join-Path $scratch 'backup'
    $null = [IO.Directory]::CreateDirectory($incoming)
    $null = [IO.Directory]::CreateDirectory($backup)
    foreach ($name in $files) {
        $target = Join-Path $install $name
        [IO.File]::Copy((Join-Path $payload $name), (Join-Path $incoming $name))
        if (Test-Path -LiteralPath $target) {
            Assert-RegularItem $target $false
            [IO.File]::Copy($target, (Join-Path $backup $name))
            $null = $existing.Add($name)
        }
    }
    foreach ($name in $files) {
        $target = Join-Path $install $name
        $source = Join-Path $incoming $name
        $changed.Add($name)
        if ($existing.Contains($name)) {
            [IO.File]::Replace($source, $target, [NullString]::Value)
        } else {
            [IO.File]::Move($source, $target)
        }
    }
    $desktopLock.ReleaseMutex()
    $ownsDesktop = $false

    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $app
    $start.WorkingDirectory = $install
    $start.UseShellExecute = $false
    $start.EnvironmentVariables['SAVEPOP_UPDATE_READY_FILE'] = $appReady
    $newProcess = [Diagnostics.Process]::Start($start)
    if ($null -eq $newProcess) { throw 'SavePop could not be restarted.' }
    $startupWait = [Diagnostics.Stopwatch]::StartNew()
    while (!$newProcess.HasExited -and $startupWait.Elapsed.TotalSeconds -lt 20) {
        $reportedVersion = $null
        if ([IO.File]::Exists($appReady)) {
            # The app may be in the middle of writing the marker.
            try { $reportedVersion = [IO.File]::ReadAllText($appReady).Trim() } catch { }
        }
        if ($reportedVersion -eq $expectedVersion.ToString() -and !$newProcess.HasExited) {
            $completed = $true
            break
        }
        Start-Sleep -Milliseconds 150
    }
    if (!$completed) { throw 'The updated SavePop did not confirm startup.' }
    # Only touch the Windows Apps entry when this exact installation owns it.
    try {
        $root = [IO.Path]::GetDirectoryName($install)
        $owner = Join-Path $root '.savepop-install'
        $key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\SavePop'
        if ([IO.Path]::GetFileName($install) -eq 'app' -and [IO.File]::Exists($owner) -and
            [IO.File]::ReadAllText($owner).Trim() -ceq 'SavePop installer v1' -and
            (Get-ItemProperty -LiteralPath $key -Name InstallLocation).InstallLocation -eq $root) {
            $parts = if ($expectedVersion.Build -gt 0) { 3 } else { 2 }
            Set-ItemProperty -LiteralPath $key -Name DisplayVersion -Value $expectedVersion.ToString($parts)
        }
    } catch {
        Write-Warning 'SavePop started successfully but the Windows Apps version could not be refreshed.'
    }
} catch {
    $failure = $_.Exception.Message
    if ($newProcess -and !$newProcess.HasExited) {
        try {
            if (!$newProcess.CloseMainWindow() -or !$newProcess.WaitForExit(2000)) {
                $newProcess.Kill()
                if (!$newProcess.WaitForExit(3000)) { throw 'The updated process is still running.' }
            }
        } catch {
            $rollbackFailed = $true
            $failure += [Environment]::NewLine + $_.Exception.Message
        }
    }
    if ($changed.Count -gt 0 -and !$rollbackFailed) {
        try {
            if (!$ownsDesktop) { $ownsDesktop = Enter-UpdateMutex $desktopLock 5000 }
            if (!$ownsDesktop) { throw 'SavePop is still using the app files.' }
            for ($i = $changed.Count - 1; $i -ge 0; $i--) {
                $name = $changed[$i]
                $target = Join-Path $install $name
                try {
                    if ($existing.Contains($name)) {
                        $original = Join-Path $backup $name
                        if ([IO.File]::Exists($target)) {
                            # A failed swap can leave the old file unchanged but still locked.
                            $targetHash = Get-UpdateFileHash $target
                            if ($targetHash -cne (Get-UpdateFileHash $original)) {
                                [IO.File]::Replace($original, $target, [NullString]::Value)
                            }
                        } else {
                            [IO.File]::Move($original, $target)
                        }
                    } else {
                        [IO.File]::Delete($target)
                    }
                } catch {
                    $rollbackFailed = $true
                    $failure += [Environment]::NewLine + "Rollback $name - $($_.Exception.Message)"
                }
            }
        } catch {
            $rollbackFailed = $true
            $failure += [Environment]::NewLine + "Rollback: $($_.Exception.Message)"
        }
    }
    if ($rollbackFailed) {
        $failure += [Environment]::NewLine + "Backups: $backup"
    }
    if ($ownsDesktop) {
        $desktopLock.ReleaseMutex()
        $ownsDesktop = $false
    }
    if ($parentExited -and !$rollbackFailed) {
        try {
            Start-Process -FilePath $app -WorkingDirectory $install
        } catch {
            $failure += [Environment]::NewLine + $_.Exception.Message
        }
    }
    if ($logFile) {
        try { [IO.File]::WriteAllText($logFile, $failure) } catch { }
    }
    if ($sentReady) {
        $message = "更新未完成。$([Environment]::NewLine)$failure"
        if ($logFile) { $message += "$([Environment]::NewLine)$([Environment]::NewLine)日志 $logFile" }
        try {
            Add-Type -AssemblyName PresentationFramework
            $null = [Windows.MessageBox]::Show($message, 'SavePop', 'OK', 'Warning')
        } catch { }
    }
    Write-Error -Message $failure -ErrorAction Continue
} finally {
    if ($ownsDesktop) { $desktopLock.ReleaseMutex() }
    if ($desktopLock) { $desktopLock.Dispose() }
    if ($parentProcess) { $parentProcess.Dispose() }
    if ($newProcess) { $newProcess.Dispose() }
    if (!$rollbackFailed -and $scratch) {
        Remove-TemporaryFiles $incoming $files
        Remove-TemporaryFiles $backup $files
        Remove-TemporaryFiles $scratch @()
    }
    if ($completed) {
        Remove-TemporaryFiles $payload ($files + 'ready' + 'app-ready')
        Remove-TemporaryFiles $stage @('apply-update.ps1', 'update-error.log')
    }
    if ($ownsUpdater) { $updaterLock.ReleaseMutex() }
    if ($updaterLock) { $updaterLock.Dispose() }
}

if (!$completed) { exit 1 }
