[CmdletBinding()]
param(
    [string]$OutputDirectory,
    [string]$CompilerPath,
    [string]$RuntimeDirectory,
    [string]$ToolsDirectory,
    [string]$NodeExecutable,
    [string]$FfmpegReleaseDirectory,
    [switch]$IncludeQaInstaller
)

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$local = Join-Path $project '.local'
$installer = Join-Path $project 'installer'
$version = & (Join-Path $PSScriptRoot 'release-version.ps1')

if (!$CompilerPath) {
    $portable = Join-Path $local 'build-tools/nsis-3.13/Bin/makensis.exe'
    $CompilerPath = if (Test-Path -LiteralPath $portable -PathType Leaf) {
        $portable
    } else {
        (Get-Command makensis -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    }
}
$compiler = (Resolve-Path -LiteralPath $CompilerPath).Path
if (!$OutputDirectory) { $OutputDirectory = Join-Path $local "release/v$version" }
$output = (New-Item -ItemType Directory -Path $OutputDirectory -Force).FullName
$fileName = "SavePop-$version-windows-x64-setup.exe"
$destination = Join-Path $output $fileName
if (Test-Path -LiteralPath $destination) { throw 'The installer already exists. Choose another output directory.' }

# NSIS resolves runtime DLL paths against MAX_PATH, even for relative inputs.
$temp = (Get-Item -LiteralPath ([IO.Path]::GetTempPath())).FullName.TrimEnd('\')
$workRoot = if ($local.Length -gt 80 -and $temp.Length -lt $local.Length) { $temp } else { $local }
$work = Join-Path $workRoot ("installer-build-" + [Guid]::NewGuid().ToString('N'))
$packages = Join-Path $work 'packages'
$payload = (New-Item -ItemType Directory -Path (Join-Path $work 'payload') -Force).FullName
$completed = $false
try {
    & (Join-Path $PSScriptRoot 'package-release.ps1') -OutputDirectory $packages
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory((Join-Path $packages 'SavePop-windows-x64.zip'), (Join-Path $payload 'app'))
    $fileVersion = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $payload 'app/LuoDian.App.dll')).Version
    [IO.Compression.ZipFile]::ExtractToDirectory((Join-Path $packages 'SavePop-edge-extension.zip'), (Join-Path $payload 'extension'))
    $options = @{PayloadDirectory = $payload}
    if ($RuntimeDirectory) { $options.RuntimeDirectory = $RuntimeDirectory }
    if ($ToolsDirectory) { $options.ToolsDirectory = $ToolsDirectory }
    if ($NodeExecutable) { $options.NodeExecutable = $NodeExecutable }
    if ($FfmpegReleaseDirectory) { $options.FfmpegReleaseDirectory = $FfmpegReleaseDirectory }
    & (Join-Path $PSScriptRoot 'stage-installer-dependencies.ps1') @options

    $manifest = Join-Path $work 'payload.nsh'
    & (Join-Path $installer 'New-PayloadManifest.ps1') -PayloadDirectory $payload -OutputPath $manifest
    $script = Join-Path $installer 'SavePop.nsi'
    $icon = Join-Path $project 'src/LuoDian.App/Assets/SavePop.ico'
    $defines = @("/DPAYLOAD_DIR=$payload", "/DPAYLOAD_MANIFEST=$manifest", "/DSAVEPOP_VERSION=$version",
        "/DSAVEPOP_FILE_VERSION=$fileVersion", "/DAPP_ICON=$icon")
    $built = Join-Path $work $fileName
    & $compiler /V2 /INPUTCHARSET UTF8 @defines "/DOUTPUT_FILE=$built" $script
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $built -PathType Leaf)) {
        throw 'NSIS did not produce the SavePop installer.'
    }
    [IO.File]::Move($built, $destination)
    Get-FileHash -LiteralPath $destination -Algorithm SHA256

    if ($IncludeQaInstaller) {
        $qa = Join-Path $work "SavePop-$version-qa-setup.exe"
        & $compiler /V2 /INPUTCHARSET UTF8 @defines /DQA_NO_INTEGRATION "/DOUTPUT_FILE=$qa" $script
        if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $qa -PathType Leaf)) {
            throw 'NSIS did not produce the isolated test installer.'
        }
        Write-Output "Isolated test installer: $qa"
    }
    $completed = $true
} finally {
    if ($completed -and !$IncludeQaInstaller -and
        (Split-Path -Parent $work) -eq $workRoot -and
        (Split-Path -Leaf $work) -match '^installer-build-[a-f0-9]{32}$' -and
        (Test-Path -LiteralPath $work -PathType Container) -and
        !((Get-Item -LiteralPath $work -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $work -Recurse -Force
    }
}
