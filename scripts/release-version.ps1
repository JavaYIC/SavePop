[CmdletBinding()]
param([switch]$PreparePush)

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$versionPath = Join-Path $project 'VERSION'
$manifestPath = Join-Path $project 'extension/manifest.json'

function Read-SavePopVersion([string]$Value) {
    if ($Value -notmatch '^(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})(?:\.[1-9][0-9]{0,4})?$' -or
        ($Value.Split('.') | Where-Object { [int]$_ -gt 65534 })) {
        throw 'Expected major.minor or major.minor.patch with components up to 65534.'
    }
    return [version]$Value
}

$current = Read-SavePopVersion ([IO.File]::ReadAllText($versionPath).Trim())
$manifest = [IO.File]::ReadAllText($manifestPath)
if (($manifest | ConvertFrom-Json).version -cne $current.ToString()) {
    throw 'VERSION and the Edge extension version must agree.'
}
if (!$PreparePush) { return $current.ToString() }

# Always derive the patch from the published branch, including when retrying a failed push.
$remote = git -C $project config --get branch.main.remote
if ($LASTEXITCODE -ne 0 -or $remote -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]*$') {
    throw 'Configure main to track the SavePop-Desktop repository first.'
}
foreach ($address in @((git -C $project remote get-url $remote), (git -C $project remote get-url --push $remote))) {
    if ($address -notmatch '^(https://github\.com/|git@github\.com:)JavaYIC/SavePop-Desktop(\.git)?$') {
        throw 'The main remote must be JavaYIC/SavePop-Desktop.'
    }
}
git -C $project fetch --no-tags $remote refs/heads/main
if ($LASTEXITCODE -ne 0) { throw 'Cannot fetch the published main branch.' }
git -C $project merge-base --is-ancestor FETCH_HEAD HEAD
if ($LASTEXITCODE -ne 0) { throw 'Reconcile local history with the published main branch first.' }
$published = git -C $project show FETCH_HEAD:VERSION
if ($LASTEXITCODE -ne 0) { throw 'Cannot read the published version.' }
$baseVersion = Read-SavePopVersion $published
$next = Read-SavePopVersion "$($baseVersion.ToString(2)).$([Math]::Max(0, $baseVersion.Build) + 1)"
if ($current -eq $next) { return $next.ToString() }
if ($current -ne $baseVersion) { throw 'Unexpected local version. Check VERSION before pushing.' }
$field = [regex]('(?m)^([ \t]*"version"\s*:\s*")' + [regex]::Escape($current.ToString()) + '"')
if ($field.Matches($manifest).Count -ne 1) { throw 'Expected one extension version field.' }
$updated = $field.Replace($manifest, '${1}' + $next.ToString() + '"')
$utf8 = [Text.UTF8Encoding]::new($false)
[IO.File]::WriteAllText($manifestPath, $updated, $utf8)
try {
    [IO.File]::WriteAllText($versionPath, $next.ToString() + [char]10, $utf8)
} catch {
    [IO.File]::WriteAllText($manifestPath, $manifest, $utf8)
    throw
}
return $next.ToString()
