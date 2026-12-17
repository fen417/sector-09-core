#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})$')][string]$Version,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$ManifestSha256,
    [switch]$Publish
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. (Join-Path $PSScriptRoot 'Test-ReleaseAssets.ps1')
$repo = 'fen417/sector-09-core'
$tag = "game-v$Version"
$env:GH_HOST = 'github.com'
$env:GH_PROMPT_DISABLED = '1'
if ($Publish -and ($env:GITHUB_REPOSITORY -cne $repo -or $env:GITHUB_REPOSITORY_ID -ne '1500320947' -or
    $env:GITHUB_EVENT_NAME -cne 'workflow_dispatch' -or $env:GITHUB_REF -cne 'refs/heads/main')) {
    throw 'Use the manual publish workflow on main.'
}
$all = gh api "repos/$repo/releases?per_page=100" | ConvertFrom-Json
if ($LASTEXITCODE) { throw 'Unable to read releases.' }
$drafts = @($all | Where-Object tag_name -CEQ $tag)
if ($drafts.Count -ne 1 -or !$drafts[0].draft) { throw 'Expected one unpublished draft.' }
foreach ($published in $all) {
    if (!$published.draft -and !$published.prerelease -and $published.tag_name -cmatch '^game-v(\d+\.\d+\.\d+)$' -and
        [version]$Matches[1] -ge [version]$Version) { throw 'The version must be newer than all stable releases.' }
}
$draft = $drafts[0]
$manifestName = 'sector09-win-x64.json'
$item = @($draft.assets | Where-Object name -CEQ $manifestName)
if ($item.Count -ne 1 -or $item[0].size -gt 262144 -or $item[0].digest -ne "sha256:$ManifestSha256") {
    throw 'Draft is missing the reviewed manifest.'
}
$temp = [IO.Directory]::CreateTempSubdirectory('Sector09-review-').FullName
$file = Join-Path $temp $manifestName
gh release download $tag --repo $repo --pattern $manifestName --dir $temp
if ($LASTEXITCODE) { throw 'Unable to download draft manifest.' }
Test-Sector09Draft -Draft $draft -Version $Version -ManifestSha256 $ManifestSha256 -ManifestPath $file
$project = Join-Path $PSScriptRoot 'ReleaseTool\ReleaseTool.csproj'
dotnet run --project $project --configuration Release -- manifest $file
if ($LASTEXITCODE) { throw 'Invalid format.' }
if (!$Publish) { Write-Host 'Validation only. No changes.'; return }
$releasePath = "repos/$repo/releases/$($draft.id)"
$fresh = gh api $releasePath | ConvertFrom-Json
if ($LASTEXITCODE -or $fresh.body -cne $draft.body -or $fresh.target_commitish -cne $draft.target_commitish) {
    throw 'Draft changed during verification.'
}
Test-Sector09Draft -Draft $fresh -Version $Version -ManifestSha256 $ManifestSha256 -ManifestPath $file
gh api --method PATCH $releasePath -F draft=false -F prerelease=false -f make_latest=true --jq .html_url
if ($LASTEXITCODE) { throw 'Check the remote release before retrying.' }
$current = gh api "repos/$repo/releases/latest" --jq .tag_name
if ($LASTEXITCODE -or $current -cne $tag) { throw 'The published release could not be verified as latest.' }
