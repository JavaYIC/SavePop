[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$PayloadDirectory,
    [Parameter(Mandatory)] [string]$OutputPath
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $PayloadDirectory).Path
$allowed = 'app', 'dotnet', 'extension', 'licenses'
$prefix = $root.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
$directories = [Collections.Generic.List[string]]::new()
$files = [Collections.Generic.List[string]]::new()

function Read-Payload([string]$Directory) {
    foreach ($item in Get-ChildItem -LiteralPath $Directory -Force) {
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            !$item.FullName.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Unexpected file or redirected directory in the install payload: $($item.Name)"
        }
        $relative = $item.FullName.Substring($prefix.Length).Replace('/', '\')
        if ($relative -notmatch '^[a-zA-Z0-9 _.()+@\-\\]+$' -or $relative.Split('\')[0] -notin $allowed) {
            throw "Unexpected install payload path: $relative"
        }
        if ($item.PSIsContainer) {
            $directories.Add($relative)
            Read-Payload $item.FullName
        } else {
            $files.Add($relative)
        }
    }
}

Read-Payload $root
if ('app\SavePop.exe' -notin $files -or 'app\SavePop.dll' -notin $files -or
    'app\SavePop.Host.exe' -notin $files -or 'app\SavePop.Host.dll' -notin $files -or
    'app\SavePop.Core.dll' -notin $files -or 'app\SavePop.Protocol.dll' -notin $files -or
    'app\register-edge.ps1' -notin $files -or
    'dotnet\dotnet.exe' -notin $files -or 'extension\manifest.json' -notin $files -or
    'licenses\dotnet-LICENSE.txt' -notin $files) {
    throw 'The install payload does not contain the expected app, browser extension, runtime and licenses.'
}

$script = [Collections.Generic.List[string]]::new()
$script.Add('!macro VerifySavePopPayloadPaths')
foreach ($directory in $directories) {
    $script.Add(('  !insertmacro CheckDirectory "{0}"' -f $directory))
}
foreach ($file in $files) {
    $script.Add(('  !insertmacro CheckFile "{0}"' -f $file))
}
$script.Add('!macroend')
$script.Add('')
$script.Add('!macro DeleteSavePopFiles')
foreach ($file in $files) {
    $script.Add(('  Delete "$INSTDIR\{0}"' -f $file))
}
$script.Add('!macroend')
$script.Add('')
$script.Add('!macro RemoveSavePopDirectories')
foreach ($directory in $directories | Sort-Object Length -Descending) {
    $script.Add(('  RMDir "$INSTDIR\{0}"' -f $directory))
}
$script.Add('!macroend')
[IO.File]::WriteAllLines([IO.Path]::GetFullPath($OutputPath), $script, [Text.Encoding]::ASCII)
