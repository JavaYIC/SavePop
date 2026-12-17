[CmdletBinding(SupportsShouldProcess)]
param(
    [switch]$Unregister,
    [string]$AppDirectory,
    [string]$ExtensionDirectory,
    [string]$PreviousAppDirectory
)

$ErrorActionPreference = 'Stop'
$projectDirectory = Split-Path -Parent $PSScriptRoot
$portable = Test-Path -LiteralPath (Join-Path $PSScriptRoot 'SavePop.Host.exe') -PathType Leaf
if (!$AppDirectory) {
    $AppDirectory = if ($portable) { $PSScriptRoot } else { Join-Path $projectDirectory '.local\app' }
}
$appDirectory = [IO.Path]::GetFullPath($AppDirectory)
$hostName = 'com.savepop.download'
$hostExecutable = Join-Path $appDirectory 'SavePop.Host.exe'
$hostManifest = Join-Path $appDirectory "$hostName.json"
$registryRoot = 'Software\Microsoft\Edge\NativeMessagingHosts'
$registryPath = "$registryRoot\$hostName"

function Get-BridgeManifestPath([string]$KeyPath) {
    $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($KeyPath)
    if ($key) {
        try { return $key.GetValue('') } finally { $key.Dispose() }
    }
}

$registeredManifest = Get-BridgeManifestPath $registryPath
if ($null -ne $registeredManifest -and $registeredManifest -ine $hostManifest) {
    throw "This host is registered to another manifest. Keeping that registration."
}

# Already-loaded Edge workers can keep the previous host name until extension reload.
# Only migrate an alias that belongs to this installation. Fresh installs use one host.
$oldHost = 'com.luodian.download'
$oldKey = "$registryRoot\$oldHost"
$oldRegistration = Get-BridgeManifestPath $oldKey
$aliasManifest = Join-Path $appDirectory 'savepop-compat.json'
$ownedAliases = @($aliasManifest, (Join-Path $appDirectory "$oldHost.json"))
if ($PreviousAppDirectory -and !$Unregister) {
    $previous = [IO.Path]::GetFullPath($PreviousAppDirectory)
    $ownedAliases += Join-Path $previous "$oldHost.json"
    $ownedAliases += Join-Path $previous 'savepop-compat.json'
}
$migrateAlias = $oldRegistration -and $oldRegistration -in $ownedAliases

if ($Unregister) {
    if ($migrateAlias -and $PSCmdlet.ShouldProcess("HKCU\$oldKey", 'Unregister the previous SavePop bridge')) {
        [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKey($oldKey, $false)
    }
    if ($registeredManifest -ieq $hostManifest -and
        $PSCmdlet.ShouldProcess("HKCU\$registryPath", 'Unregister the SavePop bridge')) {
        [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKey($registryPath, $false)
        Write-Output 'SavePop bridge unregistered for this Windows user.'
    }
    return
}

if (!(Test-Path -LiteralPath $hostExecutable -PathType Leaf)) {
    throw 'SavePop.Host.exe was not built. Run scripts/build.ps1 first.'
}

if (!$ExtensionDirectory) {
    $ExtensionDirectory = Join-Path $projectDirectory 'extension'
}
$extensionPath = Join-Path $ExtensionDirectory 'manifest.json'
$extension = [IO.File]::ReadAllText($extensionPath, [Text.Encoding]::UTF8) | ConvertFrom-Json
$publicKey = [Convert]::FromBase64String($extension.key)
$sha256 = [Security.Cryptography.SHA256]::Create()
try {
    $digest = $sha256.ComputeHash($publicKey)
} finally {
    $sha256.Dispose()
}

# Chromium maps the first 128 bits of the public-key SHA-256 to letters a-p.
$characters = 'abcdefghijklmnop'
$idCharacters = foreach ($number in $digest[0..15]) {
    $characters[$number -shr 4]
    $characters[$number -band 15]
}
$extensionId = -join $idCharacters
$manifest = [ordered]@{
    name = $hostName
    description = 'SavePop desktop download bridge'
    path = $hostExecutable
    type = 'stdio'
    allowed_origins = @("chrome-extension://$extensionId/")
}

function Set-BridgeRegistration([string]$Name, [string]$ManifestPath, [string]$KeyPath) {
    $manifest.name = $Name
    $temporary = $ManifestPath + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    [IO.File]::WriteAllText($temporary, ($manifest | ConvertTo-Json), [Text.UTF8Encoding]::new($false))
    if ([IO.File]::Exists($ManifestPath)) {
        if ((Get-Item -LiteralPath $ManifestPath -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Refusing to replace a redirected manifest."
        }
        [IO.File]::Replace($temporary, $ManifestPath, [NullString]::Value)
    } else {
        [IO.File]::Move($temporary, $ManifestPath)
    }
    $key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($KeyPath)
    try {
        $key.SetValue('', $ManifestPath, [Microsoft.Win32.RegistryValueKind]::String)
    } finally {
        $key.Dispose()
    }
}

if ($PSCmdlet.ShouldProcess("HKCU\$registryPath", 'Register the SavePop bridge')) {
    Set-BridgeRegistration $hostName $hostManifest $registryPath
    if ($migrateAlias -and $PSCmdlet.ShouldProcess("HKCU\$oldKey", 'Keep loaded Edge extensions connected')) {
        Set-BridgeRegistration $oldHost $aliasManifest $oldKey
    }

    Write-Output "SavePop bridge registered for Edge extension $extensionId."
    Write-Output "Load the unpacked extension from $ExtensionDirectory"
}
