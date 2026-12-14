# Builds a remoteflash installer with Inno Setup.
# Expects the Avalonia client to be published to build/win-release/app and the
# native service to exist in build/win-release/bin. Assembles a clean
# build/win-release/stage directory first so a previous build cannot leak old
# files (for example the removed Qt client) into the installer.
# Usage: powershell -File tools/installer/build_installer.ps1 [-Hash abc1234]
# Prints the installer path on success so CI can attach it as an artifact.
param(
  [string]$Hash = "",
  [string]$AppDir = "",
  [string]$NativeBinDir = "",
  [string]$StageDir = "",
  [string]$VCRedistPath = ""
)

$ErrorActionPreference = "Stop"
$root = Resolve-Path "$PSScriptRoot\..\.."

if (-not $AppDir) { $AppDir = Join-Path $root "build\win-release\app" }
if (-not $NativeBinDir) { $NativeBinDir = Join-Path $root "build\win-release\bin" }
if (-not $StageDir) { $StageDir = Join-Path $root "build\win-release\stage" }
if (-not $VCRedistPath) { $VCRedistPath = Join-Path $NativeBinDir "vc_redist.x64.exe" }

# The installer is only as good as the directory it packages. Check the files
# the client loads at runtime before spending time on Inno Setup.
$required = @(
  "remoteflash.exe",
  "remoteflash_ffi.dll",
  "remoteflash_host.exe",
  "uv.dll",
  "libsodium.dll",
  "spdlog.dll",
  "fmt.dll",
  "libvpl.dll"
)
$missing = @($required | Where-Object { -not (Test-Path -LiteralPath (Join-Path $AppDir $_)) })
if ($missing.Count -gt 0) {
  throw "published client is incomplete in '$AppDir'; missing: $($missing -join ', '). Run dotnet publish first."
}
foreach ($pattern in @("avcodec-*.dll", "avutil-*.dll")) {
  if (-not (Get-ChildItem -LiteralPath $AppDir -Filter $pattern -File -ErrorAction SilentlyContinue)) {
    throw "published client is incomplete in '$AppDir'; no $pattern found."
  }
}
if (-not (Test-Path -LiteralPath (Join-Path $NativeBinDir "remoteflash_service.exe"))) {
  throw "remoteflash_service.exe not found in '$NativeBinDir'; build the C++ targets first."
}

if (-not $Hash) {
  $Hash = git -C $root rev-parse --short HEAD 2>$null
  if (-not $Hash) { $Hash = "local" }
}

# Release CI sets REMOTEFLASH_RELEASE_VERSION; local builds use the fallback
# version in the root CMakeLists.txt, matching CMake and the .NET build.
$Version = "$env:REMOTEFLASH_RELEASE_VERSION".Trim().TrimStart('v')
if (-not $Version) {
  $match = Select-String -Path "$root\CMakeLists.txt" -Pattern '^set\(REMOTEFLASH_FALLBACK_VERSION (\d+\.\d+\.\d+)\)' | Select-Object -First 1
  if (-not $match) { throw "cannot read REMOTEFLASH_FALLBACK_VERSION from CMakeLists.txt" }
  $Version = $match.Matches[0].Groups[1].Value
}
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "invalid release version '$Version'" }

# Rebuild the stage from scratch: publishing does not remove files that the
# current project no longer produces.
if (Test-Path -LiteralPath $StageDir) {
  Remove-Item -LiteralPath $StageDir -Recurse -Force
}
New-Item -ItemType Directory -Path $StageDir | Out-Null
Copy-Item -Path (Join-Path $AppDir "*") -Destination $StageDir -Recurse -Force
Copy-Item -LiteralPath (Join-Path $NativeBinDir "remoteflash_service.exe") -Destination $StageDir
if (Test-Path -LiteralPath $VCRedistPath) {
  Copy-Item -LiteralPath $VCRedistPath -Destination $StageDir
}

$outputBase = "remoteflash-$Version-setup"

$iscc = "C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
if (-not (Test-Path $iscc)) {
  throw "Inno Setup 6 not found at '$iscc'. Install from https://jrsoftware.org/isdl.php"
}

& $iscc /DBuildHash=$Hash /DAppVersion=$Version "/DBinDir=$StageDir" "$PSScriptRoot\remoteflash.iss" | Out-Host
if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE" }

$setup = Get-Item "$PSScriptRoot\Output\$outputBase.exe"
$sha = (Get-FileHash $setup -Algorithm SHA256).Hash.ToLower()
Set-Content -Path "$($setup.FullName).sha256" -Value "$sha  $($setup.Name)" -Encoding ASCII -NoNewline
Write-Host "version:   $Version"
Write-Host "stage:     $StageDir"
Write-Host "installer: $($setup.FullName)"
Write-Host "sha256:    $sha"

# Only the path goes to the pipeline; the log lines above stay on the host.
Write-Output $setup.FullName
