#requires -Version 7.2
function Test-Sector09Draft {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]$Draft,
        [Parameter(Mandatory)][string]$Version,
        [Parameter(Mandatory)][string]$ManifestSha256,
        [Parameter(Mandatory)][string]$ManifestPath
    )
    $ErrorActionPreference = 'Stop'
    if ($Version -cnotmatch '^(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})$' -or
        $ManifestSha256 -notmatch '^[0-9a-f]{64}$' -or !$Draft.draft -or $Draft.prerelease -or
        $Draft.tag_name -cne "game-v$Version" -or !$Draft.body -or $Draft.id -le 0) { throw 'Invalid draft identity.' }
    $manifest = Get-Item -LiteralPath $ManifestPath
    if ($manifest.Length -le 0 -or $manifest.Length -gt 262144 -or
        (Get-FileHash -LiteralPath $manifest.FullName -Algorithm SHA256).Hash -ne $ManifestSha256) {
        throw 'The downloaded manifest differs from the reviewed file.'
    }
    $game = Get-Content -LiteralPath $manifest.FullName -Raw | ConvertFrom-Json
    if ($game.version -cne $Version -or $game.schema -ne 1 -or $game.platform -cne 'win-x64' -or
        $game.exe -cne 'SECTOR09.exe' -or $game.parts.Count -lt 1 -or $game.parts.Count -gt 900) { throw 'Unexpected game.' }
    $expected = @(@{name='sector09-win-x64.json'; bytes=$manifest.Length; sha256=$ManifestSha256})
    $index = 0
    foreach ($part in $game.parts) {
        $index++
        if ($part.name -cne ('sector09-{0}-win-x64.zip.part{1:d3}' -f $Version,$index) -or
            $part.bytes -le 0 -or $part.bytes -gt 1800000000 -or $part.sha256 -notmatch '^[0-9a-f]{64}$') {
            throw 'Invalid part definition.'
        }
        $expected += $part
    }
    if ($Draft.assets.Count -ne $expected.Count) { throw 'Unexpected asset count.' }
    foreach ($spec in $expected) {
        $found = @($Draft.assets | Where-Object name -CEQ $spec.name)
        if ($found.Count -ne 1 -or $found[0].state -cne 'uploaded' -or $found[0].size -ne $spec.bytes -or
            $found[0].digest -ne "sha256:$($spec.sha256)") { throw "Missing or altered asset $($spec.name)." }
    }
    Write-Host "Verified $($expected.Count) assets for game-v$Version."
}
