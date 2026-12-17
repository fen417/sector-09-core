#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})$')][string]$Version,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$ManifestSha256,
    [Parameter(Mandatory)][string]$Notes,
    [switch]$Reviewed,
    [switch]$UploadDraft
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repo = 'fen417/sector-09-core'
$tag = "game-v$Version"
$folder = Join-Path (Split-Path $PSScriptRoot -Parent) "artifacts\$tag"
$assets = Join-Path $folder 'assets'
$path = Join-Path $assets 'sector09-win-x64.json'
$notesFile = (Resolve-Path -LiteralPath $Notes).Path
if ([IO.Path]::GetExtension($notesFile) -notin '.txt','.md') { throw 'Use public notes in a txt or md file.' }
if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $ManifestSha256) { throw 'Manifest changed since review.' }
$project = Join-Path $PSScriptRoot 'ReleaseTool\ReleaseTool.csproj'
dotnet run --project $project --configuration Release -- verify $assets
if ($LASTEXITCODE) { throw 'Package verification failed.' }
dotnet run --project $project --configuration Release --no-build -- notes $notesFile
if ($LASTEXITCODE) { throw 'Notes verification failed.' }
$game = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
if ($game.version -cne $Version -or $game.exe -cne 'SECTOR09.exe') { throw 'Unexpected version or player name.' }
$inventory = @(Get-Content -LiteralPath (Join-Path $folder 'inventory.local.json') -Raw | ConvertFrom-Json)
if ($inventory.Count -ne $game.fileCount -or $inventory.path -cnotcontains 'SECTOR09.exe' -or
    $inventory.path -cnotcontains 'SECTOR09_Data/app.info' -or $inventory.path -cnotcontains 'Credits/Legacy-LICENSE.txt') {
    throw 'The reviewed inventory is incomplete.'
}
$allowed = @($path)
foreach ($part in $game.parts) { $allowed += (Join-Path $assets $part.name) }
Write-Host "$repo  $tag  $($allowed.Count) files  $ManifestSha256"
if (!$UploadDraft) { Write-Host 'Dry run. No network writes.'; return }
if (!$Reviewed) { throw 'Review the inventory, rights, scene list and Windows smoke test before uploading.' }
$env:GH_HOST = 'github.com'
$env:GH_PROMPT_DISABLED = '1'
$metadata = gh api "repos/$repo" | ConvertFrom-Json
if ($LASTEXITCODE -or $metadata.id -ne 1500320947 -or $metadata.full_name -cne $repo -or !$metadata.permissions.push) {
    throw 'No write access to this repository.'
}
$head = gh api "repos/$repo/commits/main" --jq .sha
if ($LASTEXITCODE -or $head -cnotmatch '^[0-9a-f]{40}$') { throw 'Cannot resolve main.' }
$arguments = @('release','create',$tag,'--repo',$repo,'--draft','--target',$head,'--title',"SECTOR 09 $Version",
    '--notes-file',$notesFile) + $allowed
gh @arguments
if ($LASTEXITCODE) { throw 'Inspect any partial draft before retrying. No release was promoted.' }
Write-Host "Created draft $tag. Verify its assets before using the publish-game workflow."
