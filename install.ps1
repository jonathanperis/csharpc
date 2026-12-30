# Install a csharpc win-x64 or win-arm64 release from GitHub Releases.
# Downloads the zip + SHA256SUMS, verifies, extracts to %LOCALAPPDATA%\csharpc and
# adds that directory to the user PATH.
#
#   irm https://raw.githubusercontent.com/jonathanperis/csharpc/main/install.ps1 | iex
#   .\install.ps1 [-Version v0.2.0-alpha] [-VerifyAttestation]
#
# After install you still need LLVM-MinGW (clang + lld) on PATH; libLLVM-20.dll is bundled.
param(
    [string]$Version = "",
    [string]$Repo = "jonathanperis/csharpc",
    [string]$InstallDir = "",
    [switch]$VerifyAttestation
)

$ErrorActionPreference = "Stop"
if ($Repo -notmatch '^[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$') {
    throw "invalid repository '$Repo'"
}
$requireAttestation = $VerifyAttestation -or ($env:CSHARPC_REQUIRE_ATTESTATION -eq "1")
if ($requireAttestation) {
    if ($env:CSHARPC_SKIP_ATTESTATION -eq "1") {
        throw "-VerifyAttestation / CSHARPC_REQUIRE_ATTESTATION=1 conflicts with CSHARPC_SKIP_ATTESTATION=1"
    }
    if (-not (Get-Command gh -ErrorAction SilentlyContinue)) {
        throw "-VerifyAttestation requires the GitHub CLI ('gh') on PATH"
    }
    & gh auth status *> $null
    if ($LASTEXITCODE -ne 0) {
        throw "-VerifyAttestation requires an authenticated 'gh' session (run 'gh auth login')"
    }
}
try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12 -bor [Net.SecurityProtocolType]::Tls13
} catch {
}
if (-not $InstallDir) {
    $InstallDir = Join-Path $env:LOCALAPPDATA "csharpc"
}

$rid = switch ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture) {
    "X64" { "win-x64" }
    "Arm64" { "win-arm64" }
    default { throw "csharpc requires x64 or ARM64 Windows" }
}
$api = "https://api.github.com/repos/$Repo/releases"
if (-not $Version) {
    $releases = Invoke-RestMethod -Uri $api -Headers @{ "User-Agent" = "csharpc-install" }
    if (-not $releases -or $releases.Count -eq 0) { throw "no releases found at $Repo" }
    # The newest v* release, not the rolling latest-main build.
    $release = $releases | Where-Object { $_.tag_name -like "v*" } | Select-Object -First 1
    if (-not $release) { throw "no v* release found at $Repo" }
    $tag = $release.tag_name
} else {
    $tag = $Version
    if (-not $tag.StartsWith("v")) { $tag = "v$tag" }
}
if ($tag -notmatch '^v[0-9]+\.[0-9]+\.[0-9]+([.-][A-Za-z0-9.-]+)?$') {
    throw "invalid release tag '$tag'"
}
$ver = $tag.TrimStart("v")
$base = "https://github.com/$Repo/releases/download/$tag"
$tmpdir = Join-Path ([System.IO.Path]::GetTempPath()) ("csharpc-install-" + [guid]::NewGuid().ToString("n"))
New-Item -ItemType Directory -Path $tmpdir | Out-Null
try {
    $sums = Join-Path $tmpdir "SHA256SUMS"
    Invoke-WebRequest -Uri "$base/SHA256SUMS" -OutFile $sums -UseBasicParsing
    $sumsLines = Get-Content $sums

    $asset = "csharpc-$ver-$rid.zip"
    $pattern = '^\s*([0-9a-fA-F]{64})\s+\*?' + [regex]::Escape($asset) + '\s*$'
    $matchLine = ($sumsLines | Where-Object { $_ -match $pattern } | Select-Object -First 1)
    if (-not $matchLine -and $rid -eq "win-arm64") {
        Write-Warning "install.ps1: $tag has no win-arm64 archive in SHA256SUMS; falling back to win-x64"
        $rid = "win-x64"
        $asset = "csharpc-$ver-$rid.zip"
        $pattern = '^\s*([0-9a-fA-F]{64})\s+\*?' + [regex]::Escape($asset) + '\s*$'
        $matchLine = ($sumsLines | Where-Object { $_ -match $pattern } | Select-Object -First 1)
    }
    if (-not $matchLine) { throw "SHA256SUMS has no entry for $asset" }

    Write-Host "install.ps1: downloading $asset ($tag)"
    $zip = Join-Path $tmpdir $asset
    Invoke-WebRequest -Uri "$base/$asset" -OutFile $zip -UseBasicParsing
    $null = $matchLine -match $pattern
    $expectedHash = $Matches[1].ToLowerInvariant()
    $actualHash = (Get-FileHash -Algorithm SHA256 -Path $zip).Hash.ToLowerInvariant()
    if ($expectedHash -ne $actualHash) {
        throw "checksum mismatch for $asset (expected $expectedHash, got $actualHash)"
    }

    if ($requireAttestation) {
        Write-Host "install.ps1: verifying GitHub build provenance attestation (required)"
        & gh attestation verify $zip --repo $Repo
        if ($LASTEXITCODE -ne 0) { throw "attestation verification failed for $asset" }
    } elseif (($env:CSHARPC_SKIP_ATTESTATION -ne "1") -and (Get-Command gh -ErrorAction SilentlyContinue)) {
        & gh auth status *> $null
        if ($LASTEXITCODE -eq 0) {
            Write-Host "install.ps1: verifying GitHub build provenance attestation"
            & gh attestation verify $zip --repo $Repo
            if ($LASTEXITCODE -ne 0) { throw "attestation verification failed for $asset" }
        } else {
            Write-Warning "install.ps1: gh is not authenticated; skipping Sigstore attestation check"
        }
    }

    # Extract to a staging directory before replacing any existing install.
    $extract = Join-Path $tmpdir "extract"
    New-Item -ItemType Directory -Path $extract | Out-Null
    Expand-Archive -Path $zip -DestinationPath $extract
    $bundle = Get-ChildItem -Directory $extract | Where-Object { $_.Name -like "csharpc-*" } | Select-Object -First 1
    if (-not $bundle) { throw "archive had no csharpc-* directory" }
    if (-not ((Test-Path (Join-Path $bundle.FullName "csharpc.exe")) -and (Test-Path (Join-Path $bundle.FullName "corelib")))) {
        throw "archive did not contain expected csharpc layout"
    }

    # Replace only a previous csharpc install (or an empty directory), never an arbitrary -InstallDir.
    $parent = Split-Path -Parent $InstallDir
    if ($parent -and -not (Test-Path $parent)) { New-Item -ItemType Directory -Path $parent | Out-Null }
    $backup = ""
    if (Test-Path $InstallDir) {
        $previous = (Test-Path (Join-Path $InstallDir "csharpc.exe")) -and (Test-Path (Join-Path $InstallDir "corelib"))
        $empty = -not (Get-ChildItem -Force $InstallDir | Select-Object -First 1)
        if (-not ($previous -or $empty)) { throw "$InstallDir exists and is not a csharpc install; choose another -InstallDir" }
        $backup = "$InstallDir.bak.$PID"
        Move-Item -Path $InstallDir -Destination $backup
    }
    try {
        Move-Item -Path $bundle.FullName -Destination $InstallDir
    } catch {
        if ($backup -and (Test-Path $backup) -and -not (Test-Path $InstallDir)) {
            Move-Item -Path $backup -Destination $InstallDir
        }
        throw
    }
    if ($backup -and (Test-Path $backup)) { Remove-Item -Recurse -Force $backup }

    $userPath = [Environment]::GetEnvironmentVariable("Path", "User")
    if ($userPath -notlike "*$InstallDir*") {
        [Environment]::SetEnvironmentVariable("Path", "$InstallDir;$userPath", "User")
        $env:Path = "$InstallDir;$env:Path"
    }

    Write-Host "install.ps1: installed $tag to $InstallDir"
    Write-Host "install.ps1: note: install LLVM-MinGW and put its bin\ on PATH (clang + lld). libLLVM is bundled."
    Write-Host "install.ps1: done. Open a new shell and try: csharpc hello.cs -o hello"
}
finally {
    Remove-Item -Recurse -Force $tmpdir -ErrorAction SilentlyContinue
}
