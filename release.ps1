# Baut alles, was ein GitHub-Release braucht, in den Ordner "release". Lädt nichts hoch.
# Aufruf: powershell -ExecutionPolicy Bypass -File release.ps1
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
if ((Get-Content Version.cs -Raw -Encoding UTF8) -notmatch 'Nummer = "(\d+\.\d+\.\d+)"') { throw 'Version.cs enthält keine Nummer der Form 1.2.3' }
$version = $Matches[1]

if (Test-Path Netzschalter.exe) { try { Remove-Item Netzschalter.exe } catch { throw 'Netzschalter läuft noch. Bitte zuerst schließen.' } }
& "$PSScriptRoot\build.cmd"
if ($LASTEXITCODE -ne 0) { throw 'Der Bau ist fehlgeschlagen.' }

$info = (Get-Item Netzschalter.exe).VersionInfo
if ($info.FileVersion -ne "$version.0" -or $info.ProductName -ne 'Netzschalter') { throw 'Die EXE trägt die falsche Version.' }
# Die Testadresse darf nur in Testbauten stecken.
if ([Text.Encoding]::Unicode.GetString([IO.File]::ReadAllBytes("$PSScriptRoot\Netzschalter.exe")).Contains('NS_TESTSERVER') -or
    [Text.Encoding]::Unicode.GetString([IO.File]::ReadAllBytes("$PSScriptRoot\Netzschalter.exe"), 1, (Get-Item Netzschalter.exe).Length - 1).Contains('NS_TESTSERVER')) { throw 'Das ist ein Testbau.' }

if (Test-Path release) { Remove-Item release\Netzschalter.exe, release\SHA256SUMS -ErrorAction SilentlyContinue } else { $null = New-Item -ItemType Directory release }
Copy-Item Netzschalter.exe release\
$summe = (Get-FileHash release\Netzschalter.exe -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText("$PSScriptRoot\release\SHA256SUMS", "$summe  Netzschalter.exe`n")
"Fertig: release\Netzschalter.exe und release\SHA256SUMS für v$version"
