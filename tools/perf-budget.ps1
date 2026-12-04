# IT-Desk – Performance-Budget prüfen (Native-AOT-Build, Windows)
#
#   pwsh tools/perf-budget.ps1 -PublishDir publish [-MaxSizeMB 60] [-MaxStartSeconds 0.5] [-MaxIdleMB 80] [-Runs 3] [-SkipLaunch]
#
# Messmethode wie in docs/MESSUNGEN.md:
#   - Größe: alle Dateien des Publish-Ordners ohne Debug-Symbole (*.pdb, *.dbg), unkomprimiert, in MiB.
#   - Kaltstart: Zeit vom Prozessstart bis das Hauptfenster existiert (MainWindowHandle), Software-Rendering
#     (ITDESK_RENDER=software, CI-Runner haben keine GPU). Median aus mehreren Läufen.
#   - RAM im Leerlauf: Working Set 5 s nach Erscheinen des Fensters (Software-Rendering), Maximum der Läufe.
# Startet das Fenster nicht (kein Desktop, z. B. Dienst-Sitzung), gelten Start/RAM als „nicht messbar“: Warnung statt Fehler.
# Achtung lokal: Die App startet mit dem eigenen Benutzerprofil (Einstellungen, zuletzt geöffnete Datenquellen).
# Ergebnis: Tabelle auf der Konsole und – in GitHub Actions – in der Job-Zusammenfassung. Exit-Code 1 bei Überschreitung.

param(
    [Parameter(Mandatory = $true)][string]$PublishDir,
    [double]$MaxSizeMB = 60,
    [double]$MaxStartSeconds = 0.5,
    [double]$MaxIdleMB = 80,
    [int]$Runs = 3,
    [switch]$SkipLaunch
)

$ErrorActionPreference = 'Stop'
$exe = Join-Path $PublishDir 'ITDesk.exe'
if (-not (Test-Path $exe)) { throw "ITDesk.exe nicht gefunden in $PublishDir" }

$rows = [System.Collections.Generic.List[object]]::new()
$failed = $false

function Add-Row([string]$name, [string]$value, [string]$budget, [string]$state) {
    $rows.Add([pscustomobject]@{ Messung = $name; Wert = $value; Budget = $budget; Ergebnis = $state })
}

# ---- Größe ----
$files = Get-ChildItem $PublishDir -Recurse -File | Where-Object { $_.Extension -notin '.pdb', '.dbg' }
$sizeMB = ($files | Measure-Object Length -Sum).Sum / 1MB
$ok = $sizeMB -lt $MaxSizeMB
if (-not $ok) { $failed = $true }
Add-Row 'Installation (unkomprimiert)' ('{0:N1} MiB' -f $sizeMB) ('< {0} MiB' -f $MaxSizeMB) ($(if ($ok) { 'OK' } else { 'ÜBERSCHRITTEN' }))
$top = $files | Sort-Object Length -Descending | Select-Object -First 6 |
    ForEach-Object { '{0} {1:N1} MiB' -f $_.FullName.Substring((Resolve-Path $PublishDir).Path.Length).TrimStart('\', '/'), ($_.Length / 1MB) }

# ---- Start und Leerlauf ----
if ($SkipLaunch) {
    Add-Row 'Kaltstart' '–' ('< {0} s' -f $MaxStartSeconds) 'übersprungen'
    Add-Row 'RAM im Leerlauf' '–' ('< {0} MiB' -f $MaxIdleMB) 'übersprungen'
}
else {
    $starts = @(); $workingSets = @(); $private = @()
    for ($i = 1; $i -le $Runs; $i++) {
        $psi = [System.Diagnostics.ProcessStartInfo]::new($exe)
        $psi.UseShellExecute = $false
        $psi.WorkingDirectory = $PublishDir
        $psi.Environment['ITDESK_RENDER'] = 'software'
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $p = [System.Diagnostics.Process]::Start($psi)
        try {
            $shown = $false
            while ($sw.Elapsed.TotalSeconds -lt 20 -and -not $p.HasExited) {
                $p.Refresh()
                if ($p.MainWindowHandle -ne [IntPtr]::Zero) { $shown = $true; break }
                Start-Sleep -Milliseconds 5
            }
            $sw.Stop()
            if (-not $shown) {
                Write-Warning "Lauf ${i}: kein Fenster erschienen (Prozess beendet: $($p.HasExited))."
                continue
            }
            $starts += $sw.Elapsed.TotalSeconds
            Start-Sleep -Seconds 5
            $p.Refresh()
            $workingSets += $p.WorkingSet64 / 1MB
            $private += $p.PrivateMemorySize64 / 1MB
        }
        finally {
            # Nur den selbst gestarteten Prozess beenden.
            if (-not $p.HasExited) { $p.Kill(); $p.WaitForExit(5000) | Out-Null }
        }
    }

    if ($starts.Count -eq 0) {
        Add-Row 'Kaltstart' 'nicht messbar' ('< {0} s' -f $MaxStartSeconds) 'Warnung (kein Fenster)'
        Add-Row 'RAM im Leerlauf' 'nicht messbar' ('< {0} MiB' -f $MaxIdleMB) 'Warnung (kein Fenster)'
    }
    else {
        $median = ($starts | Sort-Object)[[int][math]::Floor(($starts.Count - 1) / 2)]
        $ok = $median -lt $MaxStartSeconds
        if (-not $ok) { $failed = $true }
        Add-Row 'Kaltstart (Fenster sichtbar, Median)' ('{0:N3} s ({1})' -f $median, (($starts | ForEach-Object { '{0:N3}' -f $_ }) -join ' / ')) ('< {0} s' -f $MaxStartSeconds) ($(if ($ok) { 'OK' } else { 'ÜBERSCHRITTEN' }))

        $ws = ($workingSets | Measure-Object -Maximum).Maximum
        $pb = ($private | Measure-Object -Maximum).Maximum
        $ok = $ws -lt $MaxIdleMB
        if (-not $ok) { $failed = $true }
        Add-Row 'RAM im Leerlauf (Working Set, Software)' ('{0:N1} MiB (privat {1:N1} MiB)' -f $ws, $pb) ('< {0} MiB' -f $MaxIdleMB) ($(if ($ok) { 'OK' } else { 'ÜBERSCHRITTEN' }))
    }
}

$rows | Format-Table -AutoSize | Out-String | Write-Host
Write-Host "Größte Dateien:"; $top | ForEach-Object { Write-Host "  $_" }

if ($env:GITHUB_STEP_SUMMARY) {
    $md = @('## Performance-Budget (Native AOT, win-x64)', '', '| Messung | Wert | Budget | Ergebnis |', '|---|---|---|---|')
    $md += $rows | ForEach-Object { "| $($_.Messung) | $($_.Wert) | $($_.Budget) | $($_.Ergebnis) |" }
    $md += @('', 'Größte Dateien:', '') + ($top | ForEach-Object { "- $_" })
    $md -join "`n" | Out-File $env:GITHUB_STEP_SUMMARY -Append -Encoding utf8
}

if ($failed) { Write-Host "Performance-Budget überschritten."; exit 1 }
Write-Host "Performance-Budget eingehalten."
