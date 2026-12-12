$ErrorActionPreference = "Stop"
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent

$csproj = Get-Content "$root\MHTMLViewer.csproj" -Raw
if ($csproj -match '<Version>([^<]+)</Version>') { $version = $Matches[1] }
else { throw "Set <Version>1.YYMM.DD.NN</Version> in MHTMLViewer.csproj first." }

$p = $version.Split('.')
if ($p.Count -ne 3) { throw "Version harus <major>.<yy>.<mmddnn>, contoh 2.26.12121" }
foreach ($n in $p) { if ($n -notmatch '^\d+$') { throw "Versi harus numerik: $version" } }
if ([int]$p[0] -gt 255 -or [int]$p[1] -gt 255 -or [int]$p[2] -gt 65535) { throw "Versi MSI di luar batas 255.255.65535" }
$msiVersion = $version   # dipakai apa adanya, sinkron dengan tag & AssemblyVersion
Write-Host "App $version -> MSI $msiVersion"

dotnet publish "$root\MHTMLViewer.csproj" -c Release -f net11.0-windows -r win-x64 -o "$root\publish\win-x64"
dotnet build "$root\src\Installer\MHTMLViewer.wixproj" -c Release -p:ProductVersion=$msiVersion -p:PublishDir="$root\publish\win-x64"

$msi = Get-ChildItem "$root\src\Installer\bin\Release" -Recurse -Filter *.msi | Select-Object -First 1
Copy-Item $msi.FullName "$root\MHTML-Viewer.msi" -Force
Write-Host "Done: $root\MHTML-Viewer.msi  (upload as 'MHTML-Viewer.msi' to the GitHub release)"