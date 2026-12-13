#Requires -RunAsAdministrator
<#
  IT-Desk Backup-Dienst als Windows-Dienst installieren. Anleitung: docs/wiki/Backup-Dienst.md

    .\install-windows.ps1 [-Exe <Pfad zu itdesk-backup-service.exe>]

  Der Dienst läuft als „Lokales System“. Für Ziele auf einer Netzwerkfreigabe (\\nas\sicherung) braucht das
  Computerkonto (DOMÄNE\RECHNER$) dort Schreibrechte – oder der Dienst läuft unter einem eigenen Dienstkonto:
    sc.exe config ITDeskBackup obj= "DOMÄNE\svc-itdesk-backup" password= "…"
#>
param([string]$Exe = (Join-Path $PSScriptRoot 'itdesk-backup-service.exe'))

$ErrorActionPreference = 'Stop'
if (-not (Test-Path $Exe)) { throw "Programmdatei nicht gefunden: $Exe" }

$dir = Join-Path $env:ProgramFiles 'IT-Desk Backup'

# Einstellungsordner: Hat ihn ein normaler Benutzer vorab angelegt, gehört er ihm und er könnte z. B. einen eigenen
# Zugangsschlüssel hineinlegen. Dann nicht installieren (der Dienst selbst startet so ebenfalls nicht).
$dataDir = Join-Path $env:ProgramData 'IT-Desk Backup'
if (Test-Path $dataDir) {
    $owner = (Get-Acl $dataDir).GetOwner([System.Security.Principal.SecurityIdentifier]).Value
    if ($owner -notin 'S-1-5-18', 'S-1-5-32-544') {
        throw "Der Ordner $dataDir gehört nicht den Administratoren. Prüf seinen Inhalt, lösch ihn und starte das Skript erneut."
    }
}
$target = Join-Path $dir 'itdesk-backup-service.exe'
New-Item -ItemType Directory -Force $dir | Out-Null

$service = Get-Service -Name ITDeskBackup -ErrorAction SilentlyContinue
if ($service -and $service.Status -eq 'Running') { Stop-Service ITDeskBackup }
Copy-Item $Exe $target -Force

if (-not $service) {
    New-Service -Name ITDeskBackup -DisplayName 'IT-Desk Backup' `
        -Description 'Sichert IT-Desk-Team-Datenbanken nach Zeitplan und meldet Fehler an IT-Desk. Weboberfläche: http://localhost:8765' `
        -BinaryPathName "`"$target`"" -StartupType Automatic | Out-Null
    # Bei Absturz nach einer Minute neu starten.
    sc.exe failure ITDeskBackup reset= 86400 actions= restart/60000/restart/60000/restart/60000 | Out-Null
}
Start-Service ITDeskBackup

$tokenFile = Join-Path $env:ProgramData 'IT-Desk Backup\token'
for ($i = 0; $i -lt 15 -and -not (Test-Path $tokenFile); $i++) { Start-Sleep -Seconds 1 }

Write-Host ''
Write-Host 'IT-Desk Backup-Dienst läuft.'
Write-Host '  Weboberfläche:    http://localhost:8765 (nur auf diesem Rechner)'
Write-Host "  Anmelden:         `"$target`" --open   (als Administrator; öffnet die Seite angemeldet)"
Write-Host '  Einstellungen:    %ProgramData%\IT-Desk Backup (nur SYSTEM und Administratoren)'
Write-Host ''
# Öffnet den Browser gleich angemeldet (Anmeldelink, gilt 5 Minuten und nur einmal).
& $target --open
