[CmdletBinding()]
param([string]$OutputDirectory)

$ErrorActionPreference = 'Stop'
$projectDirectory = Split-Path -Parent $PSScriptRoot
$local = Join-Path $projectDirectory '.local'
$version = (Get-Content -LiteralPath (Join-Path $projectDirectory 'VERSION') -Raw).Trim()
if ($version -notmatch '^\d+\.\d+$') {
    throw 'VERSION must contain major.minor.'
}
if (!$OutputDirectory) {
    $OutputDirectory = Join-Path $local "release/v$version"
}
$output = (New-Item -ItemType Directory -Path $OutputDirectory -Force).FullName
$desktopZip = Join-Path $output 'SavePop-windows-x64.zip'
$extensionZip = Join-Path $output 'SavePop-edge-extension.zip'
if ((Test-Path -LiteralPath $desktopZip) -or (Test-Path -LiteralPath $extensionZip)) {
    throw 'A release archive already exists in that directory. Choose another output directory.'
}

$portableSdk = Join-Path $local 'dotnet\dotnet.exe'
$dotnet = if (Test-Path -LiteralPath $portableSdk) {
    $portableSdk
} else {
    (Get-Command dotnet -CommandType Application -ErrorAction Stop).Source
}
$scratch = Join-Path $local ("release-package-" + [Guid]::NewGuid().ToString('N'))
$publish = (New-Item -ItemType Directory -Path (Join-Path $scratch 'publish') -Force).FullName
$package = (New-Item -ItemType Directory -Path (Join-Path $scratch 'desktop') -Force).FullName
$settings = @{
    DOTNET_CLI_HOME = Join-Path $local 'dotnet-home'
    DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    DOTNET_NOLOGO = '1'
    APPDATA = Join-Path $local 'build-appdata'
    AppHostDotNetSearch = 'AppRelative;EnvironmentVariable;Global'
    AppHostRelativeDotNet = '../dotnet'
}
$previous = @{}

function Assert-X64Executable([string]$Path) {
    $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($Path))
    try {
        $reader.BaseStream.Position = 0x3C
        $header = $reader.ReadInt32()
        $reader.BaseStream.Position = $header
        if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne 0x8664) {
            throw 'Build the Windows x64 package using the x64 .NET 10 SDK on Windows.'
        }
    } finally {
        $reader.Dispose()
    }
}

try {
    foreach ($name in $settings.Keys) {
        $previous[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
        [Environment]::SetEnvironmentVariable($name, $settings[$name], 'Process')
    }
    if ((& $dotnet --version) -notmatch '^10\.') {
        throw '.NET 10 SDK is required.'
    }
    foreach ($component in 'LuoDian.App', 'LuoDian.Host') {
        $project = Join-Path $projectDirectory "src/$component/$component.csproj"
        & $dotnet restore $project --configfile (Join-Path $PSScriptRoot 'NuGet.Config')
        if ($LASTEXITCODE -ne 0) { throw "Restore failed for $component." }
        & $dotnet publish $project -c Release --no-self-contained --no-restore -o $publish
        if ($LASTEXITCODE -ne 0) { throw "Publish failed for $component." }
        Assert-X64Executable (Join-Path $publish "$component.exe")
    }

    $files = 'LuoDian.App.exe', 'LuoDian.App.dll', 'LuoDian.App.deps.json', 'LuoDian.App.runtimeconfig.json',
        'LuoDian.Host.exe', 'LuoDian.Host.dll', 'LuoDian.Host.deps.json', 'LuoDian.Host.runtimeconfig.json',
        'LuoDian.Core.dll', 'LuoDian.Protocol.dll', 'apply-update.ps1'
    foreach ($file in $files) {
        Copy-Item -LiteralPath (Join-Path $publish $file) -Destination $package
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'register-edge.ps1') -Destination $package

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($package, $desktopZip)
    [IO.Compression.ZipFile]::CreateFromDirectory((Join-Path $projectDirectory 'extension'), $extensionZip)
    Get-FileHash -LiteralPath $desktopZip,$extensionZip -Algorithm SHA256
} finally {
    foreach ($name in $previous.Keys) {
        [Environment]::SetEnvironmentVariable($name, $previous[$name], 'Process')
    }
    if ((Split-Path -Parent $scratch) -eq $local -and
        (Split-Path -Leaf $scratch) -match '^release-package-[a-f0-9]{32}$' -and
        (Test-Path -LiteralPath $scratch)) {
        Remove-Item -LiteralPath $scratch -Recurse -Force
    }
}
