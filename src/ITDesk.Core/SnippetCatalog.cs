namespace ITDesk.Core;

/// <summary>Eintrag im eingebauten Makro-Katalog.</summary>
/// <param name="AppendEnter">
/// Nur bei rein lesenden Befehlen ohne Platzhalter. Was etwas ändert, neu startet oder einen Platzhalter enthält, wird nur
/// eingetippt – Enter drückst du selbst.
/// </param>
public sealed record CatalogSnippet(string Name, string Text, bool AppendEnter)
{
    /// <summary>Als eigenen, frei änderbaren Baustein übernehmen (neue ID).</summary>
    public CommandSnippet ToSnippet() => new() { Name = Name, Text = Text, AppendEnter = AppendEnter };
}

public sealed record CatalogGroup(string Name, IReadOnlyList<CatalogSnippet> Items);

/// <summary>
/// Eingebauter Katalog der wichtigsten Befehle je System. Daraus übernimmt man unter Werkzeuge → Befehlsbausteine
/// die Bausteine, die man sehen will. Keine Zugangsdaten, keine zerstörerischen Befehle mit automatischem Enter.
/// </summary>
public static class SnippetCatalog
{
    // R = lesend, sofort ausführen; T = nur eintippen (ändert etwas oder hat Platzhalter).
    private static CatalogSnippet R(string name, string text) => new(name, text, true);
    private static CatalogSnippet T(string name, string text) => new(name, text, false);

    public static IReadOnlyList<CatalogGroup> Groups { get; } =
    [
        new("Linux",
        [
            R("Systemüberblick", "uname -a && uptime && cat /etc/os-release | head -4"),
            R("Speicherplatz", "df -hT -x tmpfs -x devtmpfs"),
            R("Arbeitsspeicher", "free -h"),
            R("Größte Ordner hier", "du -xh --max-depth=1 . 2>/dev/null | sort -h | tail -15"),
            R("Prozesse nach CPU", "ps aux --sort=-%cpu | head -15"),
            R("Prozesse nach RAM", "ps aux --sort=-%mem | head -15"),
            R("Offene Ports", "sudo ss -tulpen"),
            R("Fehlgeschlagene Dienste", "systemctl --failed"),
            R("Fehler seit dem Start", "journalctl -b -p err --no-pager | tail -50"),
            T("Log eines Dienstes", "journalctl -u <dienst> -n 100 --no-pager"),
            T("Dienst neu starten", "sudo systemctl restart <dienst>"),
            R("Letzte Anmeldungen", "last -n 20"),
            R("IP-Adressen", "ip -br addr"),
            R("Routen", "ip route"),
            T("Neustart", "sudo reboot"),
        ]),
        new("Debian / Ubuntu",
        [
            R("Paketlisten aktualisieren", "sudo apt update"),
            R("Verfügbare Updates", "apt list --upgradable"),
            T("Updates installieren", "sudo apt upgrade"),
            T("Paket installieren", "sudo apt install <paket>"),
            R("Neustart nötig?", "[ -f /var/run/reboot-required ] && cat /var/run/reboot-required.pkgs || echo 'Kein Neustart nötig'"),
            R("Firewall (ufw)", "sudo ufw status verbose"),
            R("Automatische Updates", "systemctl status unattended-upgrades --no-pager"),
            R("Ubuntu-Version", "lsb_release -a"),
        ]),
        new("RHEL / Rocky / Alma",
        [
            R("Verfügbare Updates", "sudo dnf check-update"),
            T("Updates installieren", "sudo dnf upgrade"),
            T("Paket installieren", "sudo dnf install <paket>"),
            R("Neustart nötig?", "sudo dnf needs-restarting -r"),
            R("Firewall (firewalld)", "sudo firewall-cmd --list-all"),
            R("SELinux-Status", "getenforce && sestatus"),
            R("SELinux-Ablehnungen", "sudo ausearch -m avc -ts recent"),
            R("Abonnement", "sudo subscription-manager status"),
        ]),
        new("Windows / PowerShell",
        [
            R("Systemüberblick", "Get-ComputerInfo -Property OsName,OsVersion,CsName,OsLastBootUpTime,CsTotalPhysicalMemory"),
            R("Speicherplatz", "Get-Volume | Where-Object DriveLetter | Sort-Object DriveLetter | Format-Table -AutoSize"),
            R("Laufende Dienste (automatisch, gestoppt)", "Get-Service | Where-Object { $_.StartType -eq 'Automatic' -and $_.Status -ne 'Running' }"),
            R("Prozesse nach CPU", "Get-Process | Sort-Object CPU -Descending | Select-Object -First 15"),
            R("Letzte Systemfehler", "Get-WinEvent -LogName System -MaxEvents 30 | Where-Object LevelDisplayName -in 'Fehler','Error','Kritisch','Critical'"),
            R("IP-Konfiguration", "Get-NetIPConfiguration"),
            T("Port testen", "Test-NetConnection <host> -Port <port>"),
            R("Installierte Updates", "Get-HotFix | Sort-Object InstalledOn -Descending | Select-Object -First 15"),
            R("Angemeldete Benutzer", "quser"),
            T("Dienst neu starten", "Restart-Service -Name <dienst>"),
            T("Neustart", "Restart-Computer"),
        ]),
        new("Cisco IOS",
        [
            R("Schnittstellen kurz", "show ip interface brief"),
            R("Schnittstellen-Status", "show interfaces status"),
            R("VLANs", "show vlan brief"),
            R("MAC-Tabelle", "show mac address-table"),
            R("Nachbarn (CDP)", "show cdp neighbors"),
            R("Nachbarn (LLDP)", "show lldp neighbors"),
            R("Routing-Tabelle", "show ip route"),
            R("Log", "show logging | include %"),
            R("Version und Laufzeit", "show version | include uptime|Version"),
            R("Laufende Konfiguration", "terminal length 0\nshow running-config"),
            T("Konfiguration speichern", "write memory"),
            T("Neustart", "reload"),
        ]),
        new("Aruba AOS-CX",
        [
            R("Schnittstellen kurz", "show interface brief"),
            R("VLANs", "show vlan"),
            R("MAC-Tabelle", "show mac-address-table"),
            R("Nachbarn (LLDP)", "show lldp neighbor-info"),
            R("Log", "show logging -r"),
            R("Version", "show version"),
            R("Laufende Konfiguration", "show running-config"),
            T("Konfiguration speichern", "write memory"),
        ]),
        new("Juniper Junos",
        [
            R("Schnittstellen kurz", "show interfaces terse"),
            R("Routing-Tabelle", "show route"),
            R("Nachbarn (LLDP)", "show lldp neighbors"),
            R("Alarme", "show system alarms"),
            R("Log", "show log messages | last 50"),
            R("Konfiguration (set-Befehle)", "show configuration | display set | no-more"),
            T("Änderungen prüfen und übernehmen", "commit check\ncommit confirmed 5"),
        ]),
        new("MikroTik RouterOS",
        [
            R("Schnittstellen", "/interface print"),
            R("IP-Adressen", "/ip address print"),
            R("Routen", "/ip route print"),
            R("Ressourcen", "/system resource print"),
            R("Log", "/log print where topics~\"error|warning\""),
            R("Konfiguration exportieren (Bildschirm)", "/export terse"),
            T("Neustart", "/system reboot"),
        ]),
        new("FortiGate",
        [
            R("Systemstatus", "get system status"),
            R("Schnittstellen", "get system interface physical"),
            R("Routing-Tabelle", "get router info routing-table all"),
            R("Sitzungen zählen", "get system session status"),
            R("VPN-Tunnel", "get vpn ipsec tunnel summary"),
            R("Ressourcen", "get system performance status"),
            T("Paketmitschnitt", "diagnose sniffer packet any 'host <ip>' 4 20"),
        ]),
        new("Docker",
        [
            R("Laufende Container", "docker ps --format 'table {{.Names}}\\t{{.Status}}\\t{{.Ports}}'"),
            R("Alle Container", "docker ps -a"),
            R("Ressourcen", "docker stats --no-stream"),
            T("Log eines Containers", "docker logs --tail 100 -f <container>"),
            R("Compose-Status", "docker compose ps"),
            T("Compose aktualisieren", "docker compose pull && docker compose up -d"),
            R("Speicher belegt", "docker system df"),
            T("Aufräumen (ungenutzte Images)", "docker image prune"),
        ]),
        new("Kubernetes",
        [
            R("Knoten", "kubectl get nodes -o wide"),
            R("Pods mit Problemen", "kubectl get pods -A | grep -vE 'Running|Completed'"),
            R("Alle Pods", "kubectl get pods -A -o wide"),
            R("Ereignisse", "kubectl get events -A --sort-by=.lastTimestamp | tail -30"),
            T("Pod beschreiben", "kubectl describe pod <pod> -n <namespace>"),
            T("Pod-Log", "kubectl logs <pod> -n <namespace> --tail=100"),
            R("Auslastung", "kubectl top nodes"),
        ]),
        new("Netzwerk-Diagnose",
        [
            T("Ping", "ping -c 4 <host>"),
            T("Traceroute", "traceroute <host>"),
            T("DNS-Abfrage", "dig +short <name>"),
            T("Port prüfen", "nc -zv <host> <port>"),
            T("TLS-Zertifikat ansehen", "openssl s_client -connect <host>:443 -servername <host> </dev/null 2>/dev/null | openssl x509 -noout -subject -issuer -dates"),
            R("Öffentliche IP", "curl -s https://ifconfig.me; echo"),
            R("ARP-Tabelle", "ip neigh"),
        ]),
    ];
}
