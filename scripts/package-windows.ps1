param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64"
)

$ErrorActionPreference = "Stop"

$repoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
$publishDir = Join-Path $repoRoot "artifacts\publish\$Runtime"
$releaseDir = Join-Path $repoRoot "artifacts\release"
$zipPath = Join-Path $releaseDir "wsr-windows-sound-recorder-$Runtime.zip"
$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if (-not $dotnet) {
    $dotnet = "C:\Program Files\dotnet\dotnet.exe"
}
if (-not (Test-Path $dotnet)) {
    throw "dotnet SDK was not found. Install .NET 8 SDK or add dotnet to PATH."
}

New-Item -ItemType Directory -Force -Path $publishDir, $releaseDir | Out-Null

& $dotnet publish (Join-Path $repoRoot "src\WSR.Windows\WSR.Windows.csproj") `
    --configuration $Configuration `
    --runtime $Runtime `
    --self-contained false `
    --output $publishDir

if (Test-Path $zipPath) {
    Remove-Item $zipPath -Force
}

Compress-Archive -Path (Join-Path $publishDir "*") -DestinationPath $zipPath
Write-Host "Created $zipPath"
