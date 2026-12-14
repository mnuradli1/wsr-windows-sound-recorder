param(
    [Parameter(Mandatory = $true)]
    [string]$Version,
    [string]$Runtime = "win-x64",
    [string]$PackageIdentifier = "mnuradli1.WSR",
    [string]$RepositoryOwner = "mnuradli1",
    [string]$RepositoryName = "wsr-windows-sound-recorder",
    [string]$ZipPath = "",
    [string]$ChecksumPath = "",
    [string]$OutputDirectory = "",
    [string]$ArchivePath = "",
    [string]$License = "MIT",
    [string]$LicenseUrl = "",
    [string]$ManifestVersion = "1.10.0",
    [switch]$SkipWingetValidation
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version 3.0

$repoRoot = [IO.Path]::GetFullPath((Resolve-Path (Join-Path $PSScriptRoot "..")).Path)

if ($Version -match '^v(?=\d)') {
    $Version = $Version.Substring(1)
}
if ($Version -notmatch '^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$') {
    throw "Invalid version '$Version'. Expected a semantic version such as 4.0.0 or 4.1.0-beta.1."
}
if ($ManifestVersion -notmatch '^\d+\.\d+\.\d+$') {
    throw "Invalid WinGet manifest schema version '$ManifestVersion'."
}
if ($PackageIdentifier.Length -gt 128 -or
    $PackageIdentifier -notmatch '^[A-Za-z0-9][A-Za-z0-9_-]*(?:\.[A-Za-z0-9][A-Za-z0-9_-]*)+$') {
    throw "Invalid package identifier '$PackageIdentifier'. Expected at least two dot-separated alphanumeric segments."
}
if ($RepositoryOwner -notmatch '^[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?$') {
    throw "Invalid GitHub repository owner '$RepositoryOwner'."
}
if ($RepositoryName -notmatch '^[A-Za-z0-9._-]+$') {
    throw "Invalid GitHub repository name '$RepositoryName'."
}
if ([string]::IsNullOrWhiteSpace($License)) {
    throw "License cannot be empty. Use the repository's declared license or an explicit value such as Proprietary."
}

$architecture = switch ($Runtime) {
    "win-x64" { "x64" }
    "win-x86" { "x86" }
    "win-arm64" { "arm64" }
    default { throw "Unsupported runtime '$Runtime'. Expected win-x64, win-x86, or win-arm64." }
}

function Resolve-RepositoryPath {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path
    )

    if ([IO.Path]::IsPathRooted($Path)) {
        return [IO.Path]::GetFullPath($Path)
    }

    return [IO.Path]::GetFullPath((Join-Path $repoRoot $Path))
}

function ConvertTo-YamlScalar {
    param(
        [AllowEmptyString()]
        [string]$Value
    )

    return "'" + $Value.Replace("'", "''") + "'"
}

function Write-Utf8NoBom {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path,
        [Parameter(Mandatory = $true)]
        [AllowEmptyString()]
        [string[]]$Lines
    )

    $content = ($Lines -join "`n") + "`n"
    [IO.File]::WriteAllText($Path, $content, [Text.UTF8Encoding]::new($false))
}

if ([string]::IsNullOrWhiteSpace($ZipPath)) {
    $ZipPath = Join-Path $repoRoot "artifacts\release\wsr-windows-sound-recorder-$Runtime.zip"
} else {
    $ZipPath = Resolve-RepositoryPath $ZipPath
}
if ([string]::IsNullOrWhiteSpace($ChecksumPath)) {
    $ChecksumPath = "$ZipPath.sha256"
} else {
    $ChecksumPath = Resolve-RepositoryPath $ChecksumPath
}
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $repoRoot "artifacts\release\winget"
} else {
    $OutputDirectory = Resolve-RepositoryPath $OutputDirectory
}
if ([string]::IsNullOrWhiteSpace($ArchivePath)) {
    $ArchivePath = Join-Path (Split-Path $OutputDirectory -Parent) "winget-manifests-$Version.zip"
} else {
    $ArchivePath = Resolve-RepositoryPath $ArchivePath
}

if (-not (Test-Path -LiteralPath $ZipPath -PathType Leaf)) {
    throw "Portable release ZIP was not found: $ZipPath"
}
if (-not (Test-Path -LiteralPath $ChecksumPath -PathType Leaf)) {
    throw "Portable release checksum was not found: $ChecksumPath"
}
if ([IO.Path]::GetFullPath($ArchivePath).StartsWith(
        [IO.Path]::GetFullPath($OutputDirectory).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar,
        [StringComparison]::OrdinalIgnoreCase)) {
    throw "ArchivePath must be outside OutputDirectory so it cannot include itself."
}

$checksumLines = @(Get-Content -LiteralPath $ChecksumPath | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
if ($checksumLines.Count -ne 1 -or
    $checksumLines[0].Trim() -notmatch '^(?<hash>[0-9A-Fa-f]{64})(?:\s+\*?(?<file>.+))?$') {
    throw "Checksum file must contain exactly one SHA-256 line in '<hash> [filename]' format: $ChecksumPath"
}
$declaredHash = $Matches.hash.ToUpperInvariant()
$declaredFileName = $Matches.file
if (-not [string]::IsNullOrWhiteSpace($declaredFileName) -and
    $declaredFileName.Trim() -ne [IO.Path]::GetFileName($ZipPath)) {
    throw "Checksum file names '$($declaredFileName.Trim())', but the selected ZIP is '$([IO.Path]::GetFileName($ZipPath))'."
}

$actualHash = (Get-FileHash -LiteralPath $ZipPath -Algorithm SHA256).Hash.ToUpperInvariant()
if ($actualHash -ne $declaredHash) {
    throw "Portable ZIP checksum mismatch. Expected $declaredHash but calculated $actualHash."
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
$requiredArchiveEntries = @("WSR.Windows.exe", "WSR.Windows.dll", "hostfxr.dll", "coreclr.dll")
$zip = [IO.Compression.ZipFile]::OpenRead($ZipPath)
try {
    $entriesByName = @{}
    foreach ($entry in $zip.Entries) {
        $entryName = $entry.FullName.Replace('\', '/')
        if ($entryName.StartsWith('/') -or
            $entryName -match '^[A-Za-z]:' -or
            $entryName -match '(^|/)\.\.(/|$)') {
            throw "Portable ZIP contains an unsafe entry path: $($entry.FullName)"
        }
        if ($entriesByName.ContainsKey($entryName)) {
            throw "Portable ZIP contains a duplicate entry path: $entryName"
        }
        $entriesByName[$entryName] = $entry
    }

    foreach ($entryName in $requiredArchiveEntries) {
        if (-not $entriesByName.ContainsKey($entryName) -or $entriesByName[$entryName].Length -le 0) {
            throw "Portable ZIP validation failed: missing or empty root entry '$entryName'."
        }
    }
} finally {
    $zip.Dispose()
}

$identifierSegments = $PackageIdentifier.Split('.')
$publisherSegment = $identifierSegments[0]
$partition = $publisherSegment.Substring(0, 1).ToLowerInvariant()
$manifestDirectory = Join-Path $OutputDirectory "manifests"
$manifestDirectory = Join-Path $manifestDirectory $partition
foreach ($segment in $identifierSegments) {
    $manifestDirectory = Join-Path $manifestDirectory $segment
}
$manifestDirectory = Join-Path $manifestDirectory $Version
New-Item -ItemType Directory -Force -Path $manifestDirectory | Out-Null

$packageIdYaml = ConvertTo-YamlScalar $PackageIdentifier
$versionYaml = ConvertTo-YamlScalar $Version
$manifestVersionYaml = ConvertTo-YamlScalar $ManifestVersion
$repositoryUrl = "https://github.com/$RepositoryOwner/$RepositoryName"
if ([string]::IsNullOrWhiteSpace($LicenseUrl) -and (Test-Path -LiteralPath (Join-Path $repoRoot "LICENSE") -PathType Leaf)) {
    $LicenseUrl = "$repositoryUrl/blob/main/LICENSE"
}
$releaseTag = "v$Version"
$assetName = [IO.Path]::GetFileName($ZipPath)
$installerUrl = "$repositoryUrl/releases/download/$releaseTag/$assetName"
$publisher = $RepositoryOwner

$versionFile = Join-Path $manifestDirectory "$PackageIdentifier.yaml"
$localeFile = Join-Path $manifestDirectory "$PackageIdentifier.locale.en-US.yaml"
$installerFile = Join-Path $manifestDirectory "$PackageIdentifier.installer.yaml"

$versionLines = @(
    "# yaml-language-server: `$schema=https://aka.ms/winget-manifest.version.$ManifestVersion.schema.json",
    "",
    "PackageIdentifier: $packageIdYaml",
    "PackageVersion: $versionYaml",
    "DefaultLocale: 'en-US'",
    "ManifestType: 'version'",
    "ManifestVersion: $manifestVersionYaml"
)

$localeLines = @(
    "# yaml-language-server: `$schema=https://aka.ms/winget-manifest.defaultLocale.$ManifestVersion.schema.json",
    "",
    "PackageIdentifier: $packageIdYaml",
    "PackageVersion: $versionYaml",
    "PackageLocale: 'en-US'",
    "Publisher: $(ConvertTo-YamlScalar $publisher)",
    "PublisherUrl: $(ConvertTo-YamlScalar "https://github.com/$RepositoryOwner")",
    "PublisherSupportUrl: $(ConvertTo-YamlScalar "$repositoryUrl/issues")",
    "PackageName: 'WSR Windows Sound Recorder'",
    "PackageUrl: $(ConvertTo-YamlScalar $repositoryUrl)",
    "License: $(ConvertTo-YamlScalar $License)"
)
if (-not [string]::IsNullOrWhiteSpace($LicenseUrl)) {
    $localeLines += "LicenseUrl: $(ConvertTo-YamlScalar $LicenseUrl)"
}
$localeLines += @(
    "ShortDescription: 'Local-first Windows recorder for microphone and system audio.'",
    "Description: 'Record microphone and system audio, review recordings locally, and optionally transcribe or summarize them with an AI provider.'",
    "Tags:",
    "- 'audio'",
    "- 'meeting'",
    "- 'recorder'",
    "- 'speech-to-text'",
    "- 'transcription'",
    "ReleaseNotesUrl: $(ConvertTo-YamlScalar "$repositoryUrl/releases/tag/$releaseTag")",
    "ManifestType: 'defaultLocale'",
    "ManifestVersion: $manifestVersionYaml"
)

$installerLines = @(
    "# yaml-language-server: `$schema=https://aka.ms/winget-manifest.installer.$ManifestVersion.schema.json",
    "",
    "PackageIdentifier: $packageIdYaml",
    "PackageVersion: $versionYaml",
    "Platform:",
    "- 'Windows.Desktop'",
    "InstallerType: 'zip'",
    "NestedInstallerType: 'portable'",
    "UpgradeBehavior: 'install'",
    "Commands:",
    "- 'wsr'",
    "Installers:",
    "- Architecture: $(ConvertTo-YamlScalar $architecture)",
    "  NestedInstallerFiles:",
    "  - RelativeFilePath: 'WSR.Windows.exe'",
    "    PortableCommandAlias: 'wsr'",
    "  InstallerUrl: $(ConvertTo-YamlScalar $installerUrl)",
    "  InstallerSha256: $actualHash",
    "ManifestType: 'installer'",
    "ManifestVersion: $manifestVersionYaml"
)

Write-Utf8NoBom -Path $versionFile -Lines $versionLines
Write-Utf8NoBom -Path $localeFile -Lines $localeLines
Write-Utf8NoBom -Path $installerFile -Lines $installerLines

$manifestFiles = @($versionFile, $localeFile, $installerFile)
foreach ($manifestFile in $manifestFiles) {
    if (-not (Test-Path -LiteralPath $manifestFile -PathType Leaf) -or
        (Get-Item -LiteralPath $manifestFile).Length -le 0) {
        throw "Failed to create WinGet manifest: $manifestFile"
    }
}

if (-not $SkipWingetValidation) {
    $winget = Get-Command winget -ErrorAction SilentlyContinue
    if ($winget) {
        & $winget.Source validate --manifest $manifestDirectory --disable-interactivity
        if ($LASTEXITCODE -ne 0) {
            throw "winget validate failed with exit code $LASTEXITCODE."
        }
    } else {
        Write-Warning "winget was not found; structural, archive, and checksum validation completed, but official manifest validation was skipped."
    }
}

$archiveParent = Split-Path $ArchivePath -Parent
New-Item -ItemType Directory -Force -Path $archiveParent | Out-Null
if (Test-Path -LiteralPath $ArchivePath) {
    Remove-Item -LiteralPath $ArchivePath -Force
}

$outputPrefix = [IO.Path]::GetFullPath($OutputDirectory).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
$archiveStream = [IO.File]::Open($ArchivePath, [IO.FileMode]::CreateNew)
try {
    $manifestArchive = [IO.Compression.ZipArchive]::new($archiveStream, [IO.Compression.ZipArchiveMode]::Create, $false)
    try {
        foreach ($manifestFile in $manifestFiles) {
            $fullManifestPath = [IO.Path]::GetFullPath($manifestFile)
            if (-not $fullManifestPath.StartsWith($outputPrefix, [StringComparison]::OrdinalIgnoreCase)) {
                throw "Refusing to archive a manifest outside OutputDirectory: $fullManifestPath"
            }
            $relativePath = $fullManifestPath.Substring($outputPrefix.Length).Replace('\', '/')
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $manifestArchive,
                $fullManifestPath,
                $relativePath,
                [IO.Compression.CompressionLevel]::Optimal) | Out-Null
        }
    } finally {
        $manifestArchive.Dispose()
    }
} finally {
    $archiveStream.Dispose()
}

Write-Host "Validated portable ZIP SHA-256: $actualHash"
Write-Host "Created WinGet manifest directory: $manifestDirectory"
Write-Host "Created WinGet manifest archive: $ArchivePath"
