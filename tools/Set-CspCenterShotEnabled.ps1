param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('Enable', 'Disable')]
    [string]$Action
)

$ErrorActionPreference = 'Stop'
if (Get-Process -Name acs -ErrorAction SilentlyContinue) {
    throw 'Exit Assetto Corsa first: CSP can overwrite its app state while the game is running.'
}

$path = Join-Path $env:USERPROFILE 'Documents\Assetto Corsa\cfg\extension\state\imgui_settings.ini'
if (-not (Test-Path -LiteralPath $path)) {
    throw "CSP app state not found: $path"
}
$text = [IO.File]::ReadAllText($path)
$pattern = '(?ms)(^\[LUA_APPS\]\s*\r?\n)(.*?)(?=^\[|\z)'
$section = [regex]::Match($text, $pattern)
if (-not $section.Success) { throw 'The [LUA_APPS] section was not found; no changes made.' }
$active = [regex]::Match($section.Groups[2].Value, '(?m)^ACTIVE=([^\r\n]*)')
if (-not $active.Success) { throw 'The Lua app ACTIVE list was not found; no changes made.' }

$items = @($active.Groups[1].Value.Split(',') | Where-Object { $_ -and $_ -ne 'VRMirrorCenterShot' })
if ($Action -eq 'Enable') { $items += 'VRMirrorCenterShot' }
$newLine = 'ACTIVE=' + ($items -join ',')
$body = $section.Groups[2].Value
$newBody = $body.Substring(0, $active.Index) + $newLine + $body.Substring($active.Index + $active.Length)
$newText = $text.Substring(0, $section.Groups[2].Index) + $newBody + $text.Substring($section.Groups[2].Index + $body.Length)
if ($newText -ne $text) {
    $backup = "$path.vmt-backup-$(Get-Date -Format 'yyyyMMdd-HHmmss-fff')"
    Copy-Item -LiteralPath $path -Destination $backup
    [IO.File]::WriteAllText($path, $newText, (New-Object System.Text.UTF8Encoding $false))
    Write-Host "Backup: $backup"
}
Write-Host "CSP app $($Action.ToLower())d for the next AC session."
Write-Host 'This controls app activation, not the separate VR Mirror Tools process or its game hook.'
