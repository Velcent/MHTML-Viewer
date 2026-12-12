param(
	[int]$AppPid, [string]$Msi, [string]$Dir, [string]$Exe,
	[string]$Log, [string]$Result, [switch]$Passive, [switch]$Force
)
# 1. exe harus benar-benar tidak terkunci sebelum InstallValidate jalan
try { Wait-Process -Id $AppPid -Timeout 60 -ErrorAction Stop } catch { Start-Sleep -Seconds 3 }
$left = Get-Process -Name MHTMLViewer -ErrorAction SilentlyContinue
if ($left) { $left | ForEach-Object { $_.CloseMainWindow() | Out-Null }; Start-Sleep -Seconds 3 }

# 2. INSTALLFOLDER = lokasi app sekarang (tanpa trailing backslash, hindari \" )
$msiArgs = @('/i', "`"$Msi`"", "INSTALLFOLDER=`"$($Dir.TrimEnd('\'))`"", '/norestart', '/l*v', "`"$Log`"")
if ($Passive) { $msiArgs += '/passive' }
if ($Force)   { $msiArgs += @('REINSTALL=ALL', 'REINSTALLMODE=vomus') }
$proc = Start-Process msiexec.exe -ArgumentList $msiArgs -Wait -PassThru
$code = $proc.ExitCode

# 3. catat hasil nyata: exit code + versi exe yang benar-benar terpasang
$ver = (Get-Item -LiteralPath $Exe -ErrorAction SilentlyContinue).VersionInfo.FileVersion
[pscustomobject]@{ exitCode = $code; installDir = $Dir; exeVersion = $ver; log = $Log } |
	ConvertTo-Json -Compress | Set-Content -LiteralPath $Result -Encoding utf8

# 4. sukses -> jalankan lagi dari folder yang benar
if (($code -eq 0 -or $code -eq 3010) -and (Test-Path -LiteralPath $Exe)) {
	Start-Process -FilePath $Exe -WorkingDirectory $Dir
}