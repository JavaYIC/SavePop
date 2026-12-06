[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [switch]$SelfContained
)

$ErrorActionPreference = 'Stop'
$projectDirectory = Split-Path -Parent $PSScriptRoot
$buildDirectory = Join-Path $projectDirectory '.local'
$appDirectory = Join-Path $buildDirectory 'app'
$localSdk = Join-Path $buildDirectory 'dotnet\dotnet.exe'

$dotnet = if (Test-Path -LiteralPath $localSdk -PathType Leaf) {
    $localSdk
} elseif ($env:DOTNET_ROOT -and (Test-Path -LiteralPath (Join-Path $env:DOTNET_ROOT 'dotnet.exe'))) {
    Join-Path $env:DOTNET_ROOT 'dotnet.exe'
} else {
    (Get-Command dotnet -CommandType Application -ErrorAction Stop).Source
}

$env:DOTNET_CLI_HOME = Join-Path $buildDirectory 'dotnet-home'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
if (!$env:NUGET_PACKAGES) {
    $env:NUGET_PACKAGES = Join-Path $buildDirectory 'nuget'
}

$appNames = 'LuoDian.App', 'LuoDian.Host'
foreach ($appName in $appNames) {
    $publishedExecutable = Join-Path $appDirectory "$appName.exe"
    if (Get-Process -Name $appName -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -ieq $publishedExecutable }) {
        throw "Close $appName before rebuilding its published executable."
    }
}

$publishSettings = @('--no-self-contained')
$restoreSettings = @()
$previousAppData = $env:APPDATA
$previousRelativeRuntime = $env:AppHostRelativeDotNet
$previousSelfContained = $env:SelfContained
if ($SelfContained) {
    $publishSettings = @('--self-contained', '-r', 'win-x64')
    $restoreSettings = @('-r', 'win-x64')
    $env:SelfContained = 'true'
} elseif ($dotnet -ieq $localSdk) {
    # A registered host must also start when Edge did not inherit DOTNET_ROOT.
    $env:AppHostRelativeDotNet = '../dotnet'
}

Push-Location -LiteralPath $projectDirectory
try {
    # Keep NuGet's restore settings in the project-local build directory.
    $env:APPDATA = Join-Path $buildDirectory 'build-appdata'
    New-Item -Path $env:APPDATA -ItemType Directory -Force | Out-Null
    $sdkVersion = & $dotnet --version
    if ($LASTEXITCODE -ne 0 -or $sdkVersion -notmatch '^10\.') {
        throw "A .NET 10 SDK is required. Install it at $localSdk or put it on PATH."
    }

    foreach ($appName in $appNames) {
        $project = Join-Path $projectDirectory "src\$appName\$appName.csproj"
        & $dotnet restore $project --configfile (Join-Path $PSScriptRoot 'NuGet.Config') @restoreSettings
        if ($LASTEXITCODE -ne 0) {
            throw "Restoring $appName failed."
        }

        & $dotnet publish $project --no-restore -c $Configuration -o $appDirectory @publishSettings
        if ($LASTEXITCODE -ne 0) {
            throw "Publishing $appName failed."
        }
    }
} finally {
    Pop-Location
    $env:APPDATA = $previousAppData
    $env:AppHostRelativeDotNet = $previousRelativeRuntime
    $env:SelfContained = $previousSelfContained
}

Write-Output "Desktop executable: $(Join-Path $appDirectory 'LuoDian.App.exe')"
Write-Output "Edge bridge: $(Join-Path $appDirectory 'LuoDian.Host.exe')"
