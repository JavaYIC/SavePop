[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $PayloadDirectory,
    [string] $RuntimeDirectory,
    [string] $ToolsDirectory,
    [string] $NodeExecutable,
    [string] $FfmpegReleaseDirectory
)

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$archives = Join-Path $project '.local/archives'
if (!$RuntimeDirectory) { $RuntimeDirectory = Join-Path $project '.local/dotnet' }
if (!$ToolsDirectory) { $ToolsDirectory = Join-Path $project '.local/app/tools' }
if (!$FfmpegReleaseDirectory) {
    $FfmpegReleaseDirectory = Join-Path $archives 'ffmpeg/ffmpeg-9.1-essentials_build'
}
if (!$NodeExecutable) {
    $bundledNode = Join-Path $ToolsDirectory 'node.exe'
    $cachedNode = Join-Path $archives 'node-v24.24.0-win-x64.exe'
    $NodeExecutable = if (Test-Path -LiteralPath $cachedNode -PathType Leaf) {
        $cachedNode
    } elseif (Test-Path -LiteralPath $bundledNode -PathType Leaf) {
        $bundledNode
    } else {
        (Get-Command node.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    }
}

$payload = (Resolve-Path -LiteralPath $PayloadDirectory).Path
$runtime = (Resolve-Path -LiteralPath $RuntimeDirectory).Path
$tools = (Resolve-Path -LiteralPath $ToolsDirectory).Path
$ffmpegRelease = (Resolve-Path -LiteralPath $FfmpegReleaseDirectory).Path

function Assert-PinnedFile([string] $Path, [string] $Sha256) {
    if (!(Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "Required installer input is missing: $Path"
    }
    $actual = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
    if ($actual -ine $Sha256) {
        throw "Installer input does not match the pinned release: $Path"
    }
}

function Assert-X64Executable([string] $Path) {
    $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($Path))
    try {
        $reader.BaseStream.Position = 0x3C
        $reader.BaseStream.Position = $reader.ReadInt32()
        if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne 0x8664) {
            throw "Installer requires x64 Windows binaries: $Path"
        }
    } finally {
        $reader.Dispose()
    }
}

function Get-LicenceText([string] $Name, [uri] $Source, [string] $Sha256) {
    $path = Join-Path $cache $Name
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) {
        $temporary = "$path.$([Guid]::NewGuid().ToString('N')).tmp"
        try {
            Invoke-WebRequest -Uri $Source -OutFile $temporary -TimeoutSec 30
            Assert-PinnedFile $temporary $Sha256
            [IO.File]::Move($temporary, $path)
        } finally {
            if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
        }
    }
    Assert-PinnedFile $path $Sha256
    return $path
}

$toolFiles = @(
    @{ Name = 'yt-dlp.exe'; Path = Join-Path $tools 'yt-dlp.exe'
       Sha256 = '622ED48023CAC1DAA52A3BF3A6AC38F03514DE214B5F0FA069389FD0F6D17E5C' }
    @{ Name = 'ffmpeg.exe'; Path = Join-Path $tools 'ffmpeg.exe'
       Sha256 = 'ED8F66CB877087A96F5BBB40A2944F0E764F2AD8870D5CB647360D912E62BC07' }
    @{ Name = 'ffprobe.exe'; Path = Join-Path $tools 'ffprobe.exe'
       Sha256 = 'DF0199F606FAA88E9AD192732A7C3987ACFB647663534C297772E17730611A08' }
    @{ Name = 'node.exe'; Path = (Resolve-Path -LiteralPath $NodeExecutable).Path
       Sha256 = '48D1892809AC34D21AED7B21B3FBF6D6A4273B34A6637215E02F2D8FCEFCB38E' }
)
foreach ($tool in $toolFiles) {
    Assert-PinnedFile $tool.Path $tool.Sha256
}

# Package one coherent Windows Desktop runtime, without the SDK or ASP.NET runtime.
$dotnetExe = Join-Path $runtime 'dotnet.exe'
Assert-X64Executable $dotnetExe
$families = 'host/fxr', 'shared/Microsoft.NETCore.App', 'shared/Microsoft.WindowsDesktop.App'
$version = Get-ChildItem -LiteralPath (Join-Path $runtime 'shared/Microsoft.WindowsDesktop.App') -Directory |
    Where-Object { $_.Name -match '^10\.[0-9]+\.[0-9]+$' } |
    Sort-Object -Property @{ Expression = { [version]$_.Name }; Descending = $true } |
    Where-Object {
        $candidate = $_.Name
        $missing = $families | Where-Object {
            !(Test-Path -LiteralPath (Join-Path (Join-Path $runtime $_) $candidate) -PathType Container)
        }
        !$missing
    } | Select-Object -First 1 -ExpandProperty Name
if (!$version) { throw 'A matching Windows x64 .NET 10 Desktop Runtime, Core Runtime and hostfxr are required.' }
if ([version]$version -lt [version]'10.0.16') {
    throw 'Use a patched .NET 10 Desktop Runtime (10.0.16 or newer) for the offline installer.'
}
Assert-X64Executable (Join-Path $runtime "host/fxr/$version/hostfxr.dll")
Assert-X64Executable (Join-Path $runtime "shared/Microsoft.NETCore.App/$version/coreclr.dll")
if (!(Test-Path -LiteralPath (Join-Path $runtime "shared/Microsoft.WindowsDesktop.App/$version/PresentationFramework.dll"))) {
    throw 'PresentationFramework.dll is missing from the Windows Desktop runtime.'
}
foreach ($name in 'LICENSE.txt', 'ThirdPartyNotices.txt') {
    if (!(Test-Path -LiteralPath (Join-Path $runtime $name) -PathType Leaf)) {
        throw "The .NET runtime distribution must include $name."
    }
}

$gpl = Join-Path $ffmpegRelease 'LICENSE'
$ffmpegReadme = Join-Path $ffmpegRelease 'README.txt'
Assert-PinnedFile $gpl '8CEB4B9EE5ADEDDE47B31E975C1D90C73AD27B6B165A1DCD80C7C545EB65B903'
Assert-PinnedFile $ffmpegReadme '693A04EB542211FCEB84169B073578311C0FED751D716FF90806E0818C71E780'
$cache = (New-Item -ItemType Directory -Path (Join-Path $archives 'installer-notices') -Force).FullName
$noticeDownloads = @(
    @{
        Name = 'nodejs-v24.24.0-LICENSE.txt'; Destination = 'Node.js-LICENSE.txt'
        Source = 'https://raw.githubusercontent.com/nodejs/node/v24.24.0/LICENSE'
        Sha256 = '0D3371E921EA91519C5FB046F169EB2FB3AC3A9CEE53D06A7E87604425DC491B'
    }
    @{
        Name = 'yt-dlp-2026.11.23-LICENSE.txt'; Destination = 'yt-dlp-LICENSE.txt'
        Source = 'https://raw.githubusercontent.com/yt-dlp/yt-dlp/2026.11.23/LICENSE'
        Sha256 = '7E12E5DF4BAE12CB21581BA157CED20E1986A0508DD10D0E8A4AB9A4CF94E85C'
    }
    @{
        Name = 'yt-dlp-2026.11.23-THIRD_PARTY_LICENSES.txt'; Destination = 'yt-dlp-THIRD_PARTY_LICENSES.txt'
        Source = 'https://raw.githubusercontent.com/yt-dlp/yt-dlp/2026.11.23/THIRD_PARTY_LICENSES.txt'
        Sha256 = '510233B06AB5222B087D3384AC82EE3F369FDE9991FB71E08175D88B72383584'
    }
)
$licenseFiles = @{
    'dotnet-LICENSE.txt' = Join-Path $runtime 'LICENSE.txt'
    'dotnet-ThirdPartyNotices.txt' = Join-Path $runtime 'ThirdPartyNotices.txt'
    'GPL-3.0.txt' = $gpl
    'FFmpeg-README.txt' = $ffmpegReadme
    'THIRD-PARTY.md' = Join-Path $project 'installer/notices/THIRD-PARTY.md'
}
foreach ($notice in $noticeDownloads) {
    $licenseFiles[$notice.Destination] = Get-LicenceText $notice.Name $notice.Source $notice.Sha256
}

$stagedRuntime = Join-Path $payload 'dotnet'
$stagedTools = Join-Path $payload 'app/tools'
$licenses = Join-Path $payload 'licenses'
foreach ($directory in $stagedRuntime, $stagedTools, $licenses) {
    if ((Test-Path -LiteralPath $directory) -and (Get-ChildItem -LiteralPath $directory -Force)) {
        throw "Installer dependency staging requires an empty directory: $directory"
    }
    $null = New-Item -ItemType Directory -Path $directory -Force
}

Copy-Item -LiteralPath $dotnetExe -Destination $stagedRuntime
foreach ($family in $families) {
    $destination = (New-Item -ItemType Directory -Path (Join-Path $stagedRuntime $family)).FullName
    Copy-Item -LiteralPath (Join-Path (Join-Path $runtime $family) $version) -Destination $destination -Recurse
}
foreach ($tool in $toolFiles) {
    Copy-Item -LiteralPath $tool.Path -Destination (Join-Path $stagedTools $tool.Name)
}
foreach ($name in $licenseFiles.Keys) {
    Copy-Item -LiteralPath $licenseFiles[$name] -Destination (Join-Path $licenses $name)
}
Copy-Item -LiteralPath (Join-Path $runtime 'LICENSE.txt'),(Join-Path $runtime 'ThirdPartyNotices.txt') -Destination $stagedRuntime

[ordered]@{
    WindowsDesktopRuntime = $version
    RuntimeComponents = $families
    Tools = @($toolFiles | ForEach-Object {
        [ordered]@{ Name = $_.Name; Sha256 = $_.Sha256.ToLowerInvariant() }
    })
} | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $licenses 'bundled-components.json') -Encoding UTF8
Write-Output "Staged .NET Desktop Runtime $version, yt-dlp, FFmpeg, ffprobe and Node.js with third-party notices."
