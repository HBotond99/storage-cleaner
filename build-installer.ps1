<#
.SYNOPSIS
    Builds dist\StorageCleaner-Setup-<version>.exe: one file that installs Storage Cleaner on any 64-bit Windows 11 PC.

.DESCRIPTION
    1. Publishes the app self-contained (no .NET or Windows App SDK needed on the target PC).
    2. Publishes the setup program without a payload; that copy becomes Uninstall.exe inside the app folder.
    3. Zips the app (with Uninstall.exe) and publishes the setup program again with the zip embedded.
#>
param([string]$Configuration = "Release")
$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$art = Join-Path $root "artifacts"
$app = Join-Path $art "publish"
$setupProj = Join-Path $root "installer\StorageCleaner.Setup\StorageCleaner.Setup.csproj"

function Invoke-Dotnet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args -join ' ') failed with exit code $LASTEXITCODE" }
}

$setupArgs = @("-c", $Configuration, "-r", "win-x64", "--self-contained", "true", "-p:PublishSingleFile=true",
               "-p:EnableCompressionInSingleFile=true", "-p:IncludeNativeLibrariesForSelfExtract=true", "-nologo", "-v", "q",
               # Trim unused framework code (partial mode keeps all of WinForms itself); COM is used for shortcuts.
               "-p:PublishTrimmed=true", "-p:TrimMode=partial", "-p:_SuppressWinFormsTrimError=true", "-p:BuiltInComInteropSupport=true")

Write-Host "1/4 Publishing Storage Cleaner..."
if (Test-Path $app) { Remove-Item $app -Recurse -Force }
Invoke-Dotnet publish (Join-Path $root "src\StorageCleaner.App") -c $Configuration -r win-x64 --self-contained true -p:Platform=x64 -o $app -nologo -v q

Write-Host "2/4 Building the uninstaller..."
$un = Join-Path $art "uninstaller"
if (Test-Path $un) { Remove-Item $un -Recurse -Force }
Invoke-Dotnet publish $setupProj @setupArgs "-p:PayloadZip=" -o $un
Copy-Item (Join-Path $un "StorageCleaner-Setup.exe") (Join-Path $app "Uninstall.exe")

Write-Host "3/4 Packing..."
$zip = Join-Path $art "payload.zip"
if (Test-Path $zip) { Remove-Item $zip }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($app, $zip, [System.IO.Compression.CompressionLevel]::Optimal, $false)

Write-Host "4/4 Building the setup..."
$out = Join-Path $art "setup"
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
# Clear the setup project's intermediate output so the new zip is embedded (not a cached build without it).
$setupDir = Split-Path $setupProj
foreach ($d in "bin", "obj") { if (Test-Path (Join-Path $setupDir $d)) { Remove-Item (Join-Path $setupDir $d) -Recurse -Force } }
Invoke-Dotnet publish $setupProj @setupArgs "-p:PayloadZip=$zip" -o $out

$version = (Get-Item (Join-Path $app "StorageCleaner.exe")).VersionInfo.ProductVersion -replace '\+.*$', ''
$dist = Join-Path $root "dist"
New-Item -ItemType Directory $dist -Force | Out-Null
$final = Join-Path $dist "StorageCleaner-Setup-$version.exe"
Copy-Item (Join-Path $out "StorageCleaner-Setup.exe") $final -Force
$mb = [math]::Round((Get-Item $final).Length / 1MB)
Write-Host "Done: $final ($mb MB)"
