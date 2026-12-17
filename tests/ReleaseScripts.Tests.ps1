#requires -Version 7.2
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$tools = Join-Path $repo 'tools'
. (Join-Path $tools 'Test-ReleaseAssets.ps1')
$all = @(Get-ChildItem -LiteralPath $tools,$PSScriptRoot -File -Filter '*.ps1')
foreach ($script in $all) {
    $errors = $null
    $null = [System.Management.Automation.Language.Parser]::ParseFile($script.FullName,[ref]$null,[ref]$errors)
    if ($errors.Count) { throw $errors[0].Message }
}
$checks = [IO.Directory]::CreateDirectory((Join-Path $repo ('artifacts\release-tests-' + [guid]::NewGuid().ToString('N')))).FullName
$file = Join-Path $checks 'sector09-win-x64.json'
$partName = 'sector09-1.2.3-win-x64.zip.part001'
$hash = 'f' * 64
$fixture = @{
    schema = 1; platform = 'win-x64'; version = '1.2.3'; exe = 'SECTOR09.exe'; exeSha256 = $hash
    archiveBytes = 12; archiveSha256 = $hash; installedBytes = 42; fileCount = 5
    parts = @(@{ name = $partName; bytes = 12; sha256 = $hash })
}
$fixture | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $file -Encoding utf8NoBOM
$sha = (Get-FileHash -LiteralPath $file).Hash
$draft = [pscustomobject]@{
    id = 42; tag_name = 'game-v1.2.3'; draft = $true; prerelease = $false; body = 'Offline script test'
    assets = @(
        @{name = 'sector09-win-x64.json'; size = (Get-Item $file).Length; state = 'uploaded'; digest = "sha256:$sha"}
        @{name = $partName; size = 12; state = 'uploaded'; digest = "sha256:$hash"}
    )
}
function Test-ReviewCase([object]$data) {
    Test-Sector09Draft -Draft $data -Version '1.2.3' -ManifestSha256 $sha -ManifestPath $file
}
Test-ReviewCase $draft
$tool = Join-Path $tools 'ReleaseTool\bin\Release\net10.0\Sector09.ReleaseTool.dll'
dotnet $tool manifest $file
if ($LASTEXITCODE) { throw 'CLI did not accept a valid contract.' }
$mutations = @(
    { param($d) $d.draft = $false },
    { param($d) $d.prerelease = $true },
    { param($d) $d.tag_name = 'launcher-v1.2.3' },
    { param($d) $d.assets[0].digest = 'sha256:0' },
    { param($d) $d.assets[1].size = 500 },
    { param($d) $d.assets[1].state = 'new' },
    { param($d) $d.assets[1].name = 'notes.txt' },
    { param($d) $d.assets += $d.assets[1] },
    { param($d) $d.assets = @($d.assets[0]) }
)
foreach ($change in $mutations) {
    $invalid = $draft | ConvertTo-Json -Depth 8 | ConvertFrom-Json
    & $change $invalid
    $rejected = $false
    try { Test-ReviewCase $invalid } catch { $rejected = $true }
    if (!$rejected) { throw "Draft gate failed to reject a mutation $change" }
}
Add-Content -LiteralPath $file -Value ' '
$rejected = $false
try { Test-ReviewCase $draft } catch { $rejected = $true }
if (!$rejected) { throw 'Manifest mutation not detected.' }
Write-Host "PASS $($all.Count) parsed scripts and 11 offline draft cases."
