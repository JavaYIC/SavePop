[CmdletBinding(SupportsShouldProcess)]
param(
    [switch]$Unregister,
    [string]$AppDirectory,
    [string]$ExtensionDirectory
)

$ErrorActionPreference = 'Stop'
$projectDirectory = Split-Path -Parent $PSScriptRoot
$portable = Test-Path -LiteralPath (Join-Path $PSScriptRoot 'LuoDian.Host.exe') -PathType Leaf
if (!$AppDirectory) {
    $AppDirectory = if ($portable) { $PSScriptRoot } else { Join-Path $projectDirectory '.local\app' }
}
$appDirectory = [IO.Path]::GetFullPath($AppDirectory)
$hostName = 'com.luodian.download'
$hostExecutable = Join-Path $appDirectory 'LuoDian.Host.exe'
$hostManifest = Join-Path $appDirectory "$hostName.json"
$registryPath = "Software\Microsoft\Edge\NativeMessagingHosts\$hostName"

$registeredKey = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($registryPath)
$registeredManifest = $null
if ($registeredKey) {
    try {
        $registeredManifest = $registeredKey.GetValue('')
    } finally {
        $registeredKey.Dispose()
    }
}

if ($null -ne $registeredManifest -and $registeredManifest -ine $hostManifest) {
    throw "This host is registered to another manifest. Keeping that registration."
}

if ($Unregister) {
    if ($registeredManifest -ieq $hostManifest -and
        $PSCmdlet.ShouldProcess("HKCU\$registryPath", 'Unregister the SavePop bridge')) {
        [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKey($registryPath, $false)
        Write-Output 'SavePop bridge unregistered for this Windows user.'
    }
    return
}

if (!(Test-Path -LiteralPath $hostExecutable -PathType Leaf)) {
    throw 'LuoDian.Host.exe was not built. Run scripts/build.ps1 first.'
}

if (!$ExtensionDirectory) {
    $ExtensionDirectory = Join-Path $projectDirectory 'extension'
}
$extensionPath = Join-Path $ExtensionDirectory 'manifest.json'
$extension = Get-Content -LiteralPath $extensionPath -Raw | ConvertFrom-Json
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

if ($PSCmdlet.ShouldProcess("HKCU\$registryPath", 'Register the SavePop bridge')) {
    $json = $manifest | ConvertTo-Json
    [IO.File]::WriteAllText($hostManifest, $json, [Text.UTF8Encoding]::new($false))
    $key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($registryPath)
    try {
        $key.SetValue('', $hostManifest, [Microsoft.Win32.RegistryValueKind]::String)
    } finally {
        $key.Dispose()
    }

    Write-Output "SavePop bridge registered for Edge extension $extensionId."
    Write-Output "Load the unpacked extension from $ExtensionDirectory"
}
