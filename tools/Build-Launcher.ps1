#requires -Version 7.2
[CmdletBinding()]
param(
    [ValidatePattern('^(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})$')]
    [string]$Version = '1.0.0',
    [switch]$LargeTest,
    [switch]$Diagnostics
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or ![Environment]::Is64BitProcess) { throw 'Use PowerShell 7 x64 on Windows.' }
$repo = Split-Path $PSScriptRoot -Parent
$dest = Join-Path $repo "artifacts\launcher-v$Version"
$run = Join-Path $repo ('artifacts\checks-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
$null = New-Item -Path $run -ItemType Directory
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
Push-Location -LiteralPath $repo
try {
    dotnet build Sector09.slnx --configuration Release "-p:Version=$Version"
    if ($LASTEXITCODE) { throw 'Build failed.' }
    $testArgs = @((Join-Path $run 'screens'))
    if ($LargeTest) { $testArgs += '--large' }
    & '.\tests\Launcher.Tests\bin\Release\net10.0-windows\Sector09.Tests.exe' @testArgs |
        Tee-Object -FilePath (Join-Path $run 'checks.log')
    if ($LASTEXITCODE) { throw 'Tests failed. Nothing will be published.' }
    $output = Join-Path $run 'single-file'
    $options = @('publish','src/Launcher/Launcher.csproj','--configuration','Release','--runtime','win-x64',
        '--self-contained','true','-p:PublishSingleFile=true','-p:IncludeNativeLibrariesForSelfExtract=true',
        '-p:EnableCompressionInSingleFile=true','-p:DebugType=none','-p:DebugSymbols=false',
        '-p:IncludeSourceRevisionInInformationalVersion=false',"-p:Version=$Version",'-o',$output)
    dotnet @options
    if ($LASTEXITCODE) { throw 'Publish failed.' }
    $exe = Join-Path $output 'Sector09.Launcher.exe'
    if (!(Test-Path -LiteralPath $exe -PathType Leaf) -or @(Get-ChildItem -LiteralPath $output -Force).Count -ne 1) {
        throw 'Unexpected files in the launcher output.'
    }
    if ((Get-Item -LiteralPath $exe).VersionInfo.ProductVersion -cne $Version) { throw 'Unexpected launcher version.' }
    $tool = Join-Path $repo 'tools\ReleaseTool\bin\Release\net10.0\Sector09.ReleaseTool.dll'
    $assemblies = @($exe,
        (Join-Path $repo 'src\Launcher\bin\Release\net10.0-windows\win-x64\Sector09.Launcher.dll'),
        (Join-Path $repo 'src\Launcher\bin\Release\net10.0-windows\win-x64\Sector09.Core.dll'))
    dotnet $tool scan @assemblies
    if ($LASTEXITCODE) { throw 'Check the release file for sensitive information.' }
    if ($Diagnostics) {
        $before = Get-Date
        $process = Start-Process -FilePath $exe -ArgumentList '--diagnostics' -WindowStyle Hidden -PassThru -Wait
        if ($process.ExitCode) { throw 'The standalone launcher did not start.' }
        $capture = Get-ChildItem -LiteralPath $env:TEMP -Filter 'Sector09-launcher-*' -Directory |
            Where-Object LastWriteTime -ge $before | Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if (!$capture) { throw 'No diagnostic output.' }
        foreach ($name in 'startup.json','startup.png') {
            Copy-Item -LiteralPath (Join-Path $capture.FullName $name) -Destination $run
        }
        if (!(Get-Content -LiteralPath (Join-Path $run 'startup.json') -Raw | ConvertFrom-Json).windowsX64) { throw 'Expected x64.' }
    }
    $digest = (Get-FileHash -Algorithm SHA256 -LiteralPath $exe).Hash.ToLowerInvariant()
    if (!(Test-Path -LiteralPath $dest)) { $null = New-Item -ItemType Directory -Path $dest }
    $installed = Join-Path $dest 'Sector09.Launcher.exe'
    if (Test-Path -LiteralPath $installed) {
        if ((Get-FileHash -LiteralPath $installed).Hash -ne $digest) { throw 'Version already built with different bytes. Use a new version or move your old output.' }
    } else {
        Copy-Item -LiteralPath $exe -Destination $installed
    }
    "$digest  Sector09.Launcher.exe" | Set-Content -LiteralPath "$installed.sha256" -Encoding ascii
    Write-Host "Windows x64 $Version   SHA256 $digest"
    Write-Host "Launcher $installed"
    Write-Host "Checks $run"
} finally { Pop-Location }
