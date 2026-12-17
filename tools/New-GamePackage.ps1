#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Build,
    [Parameter(Mandatory)][ValidatePattern('^(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})$')][string]$Version
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$source = (Resolve-Path -LiteralPath $Build).Path
$root = Split-Path $PSScriptRoot -Parent
$output = Join-Path $root "artifacts\game-v$Version"
$project = Join-Path $PSScriptRoot 'ReleaseTool\ReleaseTool.csproj'
dotnet run --project $project --configuration Release -- pack $source $Version $output
if ($LASTEXITCODE) { throw 'The build did not pass the release checks.' }
Write-Host "Review $output\inventory.local.json before creating a draft."
Write-Host "Only the files in $output\assets are part of the game release."
