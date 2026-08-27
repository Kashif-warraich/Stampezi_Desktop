<#
.SYNOPSIS
    Builds StampeziSetup.exe, uploads it to R2 and registers the release with the portal.

.DESCRIPTION
    Publishing a release does NOT roll it out. Shops stay on whatever they were targeted at
    until someone selects them in the portal (Releases -> this version -> Roll out -> tick
    the shops -> Apply) and points them at this build. That separation is deliberate: it is
    what lets a release go to two shops on Monday and the other ninety-eight on Wednesday.

    The 230 MB installer goes straight to R2 with a presigned PUT. It never passes through
    the Rails app, which is on a web dyno with neither the time nor the memory for it.

.EXAMPLE
    $env:STAMPEZI_PORTAL = "https://stampezi-portal.onrender.com"
    $env:ADMIN_TOKEN     = "..."
    .\tools\publish-release.ps1 -Notes "Adds automatic updates"
#>
[CmdletBinding()]
param(
    [string]$Portal = $env:STAMPEZI_PORTAL,
    [string]$AdminToken = $env:ADMIN_TOKEN,
    [string]$Notes = "",
    # For re-publishing an exe that is already built, or retrying a failed upload.
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'

if (-not $Portal)     { throw "Set -Portal or the STAMPEZI_PORTAL environment variable." }
if (-not $AdminToken) { throw "Set -AdminToken or the ADMIN_TOKEN environment variable." }

$root = Split-Path $PSScriptRoot -Parent
$propsPath = Join-Path $root 'Directory.Build.props'
$setupExe = Join-Path $root 'setup\StampeziSetup.exe'

# The single source of the version. Everything - the installer, the service that reports
# itself to the portal, the release row - comes from this one element.
$version = ([xml](Get-Content $propsPath)).Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Directory.Build.props has Version '$version'; the portal only accepts N.N.N."
}
Write-Host "Version $version" -ForegroundColor Cyan

if (-not $SkipBuild) {
    Write-Host "Building..." -ForegroundColor Cyan
    & dotnet publish (Join-Path $root 'Stampezi.Installer') -c Release
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }
}

if (-not (Test-Path $setupExe)) { throw "No installer at $setupExe." }

$size = (Get-Item $setupExe).Length
# Computed here, on the build machine. That is what makes it an end-to-end check: the shop
# verifies the bytes it downloaded against a digest taken before they ever left this PC.
$sha256 = (Get-FileHash $setupExe -Algorithm SHA256).Hash.ToLower()
Write-Host ("{0:N0} MB, sha256 {1}" -f ($size / 1MB), $sha256)

$headers = @{ Authorization = "Bearer $AdminToken" }

Write-Host "Reserving the release..." -ForegroundColor Cyan
$slot = Invoke-RestMethod -Method Post -Uri "$Portal/api/agent-releases" -Headers $headers `
    -ContentType 'application/json' `
    -Body (@{ version = $version; sha256 = $sha256; notes = $Notes } | ConvertTo-Json)

Write-Host "Uploading to $($slot.objectKey)..." -ForegroundColor Cyan
# curl.exe, not Invoke-WebRequest: the latter buffers the whole body in memory, and this
# body is 230 MB. curl.exe ships with Windows 10 and later.
& curl.exe --fail --silent --show-error --upload-file $setupExe $slot.presignedPutUrl
if ($LASTEXITCODE -ne 0) { throw "Upload to R2 failed (curl exit $LASTEXITCODE)." }

Write-Host "Publishing..." -ForegroundColor Cyan
$published = Invoke-RestMethod -Method Post -Uri "$Portal/api/agent-releases/$($slot.id)/publish" `
    -Headers $headers -ContentType 'application/json' -Body '{}'

Write-Host ""
Write-Host "Published $($published.version)." -ForegroundColor Green
if ($published.prunedCount -gt 0) {
    Write-Host "Pruned $($published.prunedCount) old build(s) from R2." -ForegroundColor Green
}
Write-Host ""
Write-Host "No shop will take it yet, and 'Shops on it' will read 0 until you roll it out." -ForegroundColor Yellow
Write-Host "In the portal: Releases -> $version -> Roll out -> tick the shops -> Apply." -ForegroundColor Yellow
