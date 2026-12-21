param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$Version = "",
    [switch]$RequireSigning
)

$ErrorActionPreference = "Stop"

$repoRoot = [IO.Path]::GetFullPath((Resolve-Path (Join-Path $PSScriptRoot "..")).Path)
if ($Runtime -notmatch '^win-(x64|x86|arm64)$') {
    throw "Unsupported runtime '$Runtime'. Expected win-x64, win-x86, or win-arm64."
}

if ([string]::IsNullOrWhiteSpace($Version) -and $env:GITHUB_REF_NAME -match '^v(.+)$') {
    $Version = $Matches[1]
}
if (-not [string]::IsNullOrWhiteSpace($Version) -and
    $Version -notmatch '^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$') {
    throw "Invalid version '$Version'. Expected a semantic version such as 4.0.0 or 4.1.0-beta.1."
}

$artifactsRoot = [IO.Path]::GetFullPath((Join-Path $repoRoot "artifacts"))
$publishDir = [IO.Path]::GetFullPath((Join-Path $artifactsRoot "publish\$Runtime"))
$releaseDir = [IO.Path]::GetFullPath((Join-Path $artifactsRoot "release"))
$zipPath = Join-Path $releaseDir "wsr-windows-sound-recorder-$Runtime.zip"
$checksumPath = "$zipPath.sha256"
$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if (-not $dotnet) {
    $dotnet = "C:\Program Files\dotnet\dotnet.exe"
}
if (-not (Test-Path $dotnet)) {
    throw "dotnet SDK was not found. Install .NET 8 SDK or add dotnet to PATH."
}

$expectedPrefix = $artifactsRoot.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
if (-not $publishDir.StartsWith($expectedPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing to clean publish path outside the repository artifacts directory: $publishDir"
}

if (Test-Path -LiteralPath $publishDir) {
    Remove-Item -LiteralPath $publishDir -Recurse -Force
}

New-Item -ItemType Directory -Force -Path $publishDir, $releaseDir | Out-Null

$publishArguments = @(
    "publish",
    (Join-Path $repoRoot "src\WSR.Windows\WSR.Windows.csproj"),
    "--configuration", $Configuration,
    "--runtime", $Runtime,
    "--self-contained", "true",
    "--output", $publishDir
)
if (-not [string]::IsNullOrWhiteSpace($Version)) {
    $publishArguments += "-p:Version=$Version"
}

& $dotnet @publishArguments
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

$workerProject = Join-Path $repoRoot "src\WSR.Worker\WSR.Worker.csproj"
if (Test-Path -LiteralPath $workerProject -PathType Leaf) {
    $workerPublishArguments = @(
        "publish",
        $workerProject,
        "--configuration", $Configuration,
        "--runtime", $Runtime,
        "--self-contained", "true",
        "--output", $publishDir
    )
    if (-not [string]::IsNullOrWhiteSpace($Version)) {
        $workerPublishArguments += "-p:Version=$Version"
    }

    & $dotnet @workerPublishArguments
    if ($LASTEXITCODE -ne 0) {
        throw "WSR.Worker publish failed with exit code $LASTEXITCODE."
    }
}

# Mark portable ZIP distributions explicitly so in-app Velopack auto-updates
# never collide with portable or WinGet-managed installations.
"portable" | Set-Content -LiteralPath (Join-Path $publishDir ".wsr-portable") -Encoding Ascii

$requiredFiles = @("WSR.Windows.exe", "WSR.Windows.dll", "hostfxr.dll", "coreclr.dll")
foreach ($fileName in $requiredFiles) {
    $requiredPath = Join-Path $publishDir $fileName
    if (-not (Test-Path -LiteralPath $requiredPath -PathType Leaf)) {
        throw "Self-contained publish validation failed: missing $fileName."
    }
}

$signingCertificateBase64 = $env:WSR_SIGNING_CERTIFICATE_BASE64
if (-not [string]::IsNullOrWhiteSpace($signingCertificateBase64)) {
    if ([string]::IsNullOrWhiteSpace($env:WSR_SIGNING_CERTIFICATE_PASSWORD)) {
        throw "WSR_SIGNING_CERTIFICATE_PASSWORD is required when a signing certificate is supplied."
    }

    $signTool = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if (-not $signTool) {
        $windowsKitsRoot = Join-Path ${env:ProgramFiles(x86)} "Windows Kits\10\bin"
        $signTool = Get-ChildItem -LiteralPath $windowsKitsRoot -Filter signtool.exe -Recurse -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match '\\x64\\signtool\.exe$' } |
            Sort-Object FullName -Descending |
            Select-Object -First 1
    }
    if (-not $signTool) {
        throw "signtool.exe was not found, but release signing was requested."
    }
    $signToolPath = if ($signTool -is [IO.FileInfo]) {
        $signTool.FullName
    } elseif (-not [string]::IsNullOrWhiteSpace($signTool.Source)) {
        $signTool.Source
    } else {
        $signTool.Path
    }
    if ([string]::IsNullOrWhiteSpace($signToolPath) -or -not (Test-Path -LiteralPath $signToolPath -PathType Leaf)) {
        throw "signtool.exe was resolved but its executable path is invalid."
    }

    $certificatePath = Join-Path ([IO.Path]::GetTempPath()) "wsr-signing-$([Guid]::NewGuid().ToString('N')).pfx"
    try {
        [IO.File]::WriteAllBytes($certificatePath, [Convert]::FromBase64String($signingCertificateBase64))
        $timestampUrl = if ([string]::IsNullOrWhiteSpace($env:WSR_SIGNING_TIMESTAMP_URL)) {
            "http://timestamp.digicert.com"
        } else {
            $env:WSR_SIGNING_TIMESTAMP_URL
        }
        $ownedBinaries = @(Get-ChildItem -LiteralPath $publishDir -File |
            Where-Object { $_.Name -match '^WSR\..*\.(exe|dll)$' } |
            Select-Object -ExpandProperty FullName)
        if ($ownedBinaries.Count -eq 0) {
            throw "No WSR owned binaries were found to sign in '$publishDir'."
        }
        foreach ($binaryPath in $ownedBinaries) {
            & $signToolPath sign /fd SHA256 /td SHA256 /tr $timestampUrl /f $certificatePath /p $env:WSR_SIGNING_CERTIFICATE_PASSWORD $binaryPath
            if ($LASTEXITCODE -ne 0) {
                throw "Authenticode signing failed for '$([IO.Path]::GetFileName($binaryPath))' with exit code $LASTEXITCODE."
            }
            & $signToolPath verify /pa $binaryPath
            if ($LASTEXITCODE -ne 0) {
                throw "Authenticode verification failed for '$([IO.Path]::GetFileName($binaryPath))' with exit code $LASTEXITCODE."
            }
        }
    } finally {
        if (Test-Path -LiteralPath $certificatePath) {
            Remove-Item -LiteralPath $certificatePath -Force
        }
    }
} elseif ($RequireSigning) {
    throw "Release signing was required (-RequireSigning), but WSR_SIGNING_CERTIFICATE_BASE64 is not set."
} else {
    Write-Warning "No signing certificate was supplied; the portable application will be unsigned."
}

if (Test-Path -LiteralPath $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}
if (Test-Path -LiteralPath $checksumPath) {
    Remove-Item -LiteralPath $checksumPath -Force
}

Compress-Archive -Path (Join-Path $publishDir "*") -DestinationPath $zipPath -CompressionLevel Optimal
$hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
"$hash  $([IO.Path]::GetFileName($zipPath))" | Set-Content -LiteralPath $checksumPath -Encoding Ascii

Write-Host "Created $zipPath"
Write-Host "Created $checksumPath"

$issScript = Join-Path $repoRoot "installer\wsr-setup.iss"
$iscc = (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source
if (-not $iscc) {
    $candidateIscc = @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
    ) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    if ($candidateIscc) { $iscc = $candidateIscc }
}

if ($iscc -and (Test-Path -LiteralPath $issScript -PathType Leaf) -and $Runtime -eq "win-x64") {
    $installerVersion = if ([string]::IsNullOrWhiteSpace($Version)) { "5.3.0" } else { $Version }
    & $iscc "/DAppVersion=$installerVersion" "/DPublishDir=$publishDir" "/DOutputDir=$releaseDir" $issScript
    if ($LASTEXITCODE -ne 0) {
        throw "Inno Setup compilation failed with exit code $LASTEXITCODE."
    }
    Write-Host "Created Inno Setup installer in $releaseDir"
}

if (-not [string]::IsNullOrWhiteSpace($Version)) {
    Write-Host "Published application version $Version"
}
