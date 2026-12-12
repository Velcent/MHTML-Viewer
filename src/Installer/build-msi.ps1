$ErrorActionPreference = "Stop"
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent

$csproj = Get-Content "$root\MHTMLViewer.csproj" -Raw
if ($csproj -match '<Version>([^<]+)</Version>') { $version = $Matches[1] }
else { throw "Set <Version>1.YYMM.DD.NN</Version> in MHTMLViewer.csproj first." }

$p = $version.Split('.')
$yy = [math]::Floor([int]$p[1] / 100)
$mm = [int]$p[1] % 100
$dd = [int]$p[2]
$nn = if ($p.Count -gt 3) { [int]$p[3] } else { 0 }
$msiVersion = "$($p[0]).$yy.$($mm * 1000 + $dd * 10 + $nn)"
Write-Host "App $version -> MSI $msiVersion"

dotnet publish "$root\MHTMLViewer.csproj" -c Release -f net11.0-windows -r win-x64 -o "$root\publish\win-x64"
dotnet build "$root\src\Installer\MHTMLViewer.wixproj" -c Release -p:ProductVersion=$msiVersion -p:PublishDir="$root\publish\win-x64"

$msi = Get-ChildItem "$root\src\Installer\bin\Release" -Recurse -Filter *.msi | Select-Object -First 1
Copy-Item $msi.FullName "$root\MHTML-Viewer.msi" -Force
Write-Host "Done: $root\MHTML-Viewer.msi  (upload as 'MHTML-Viewer.msi' to the GitHub release)"