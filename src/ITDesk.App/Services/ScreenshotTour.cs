#if DEBUG
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using ITDesk.App.ViewModels;
using ITDesk.Core;
using ITDesk.Data.Server;
using ITDesk.Protocols.Console;

namespace ITDesk.App.Services;

/// <summary>
/// Nur Debug-Builds: Screenshots für README und Website. Start mit der Demo-Datei und
/// <c>ITDESK_SCREENSHOTS=&lt;Zielordner&gt;</c> (dazu <c>ITDESK_PROFILE_DIR</c> auf einen leeren Ordner, damit das eigene
/// Profil unberührt bleibt). Die App öffnet die Ansichten selbst, speichert ihr eigenes Fenster als PNG und beendet sich.
/// Es wird nichts vom übrigen Bildschirm aufgenommen. Ablauf: docs/screenshots/README.md.
/// </summary>
public static class ScreenshotTour
{
    public static string? TargetDirectory => Environment.GetEnvironmentVariable("ITDESK_SCREENSHOTS") is { Length: > 0 } d ? d : null;

    /// <summary>Vor dem Start: Profil mit dunklem Design und dem Demo-Server als zweiter Datenquelle.</summary>
    public static void PrepareSettings()
    {
        var settings = AppSettings.Load();
        settings.Theme = "Dark";
        settings.AddSource(new ServerProfile("localhost", 55432, "itdesk", "admin", TlsMode.Disable).ToLocation());
        settings.Save();
    }

    public static async Task RunAsync(MainViewModel vm, Window window, Action exit)
    {
        var dir = TargetDirectory!;
        Directory.CreateDirectory(dir);
        try
        {
            window.WindowState = WindowState.Normal;
            window.Width = 1440;
            window.Height = 900;
            vm.SetThemeCommand.Execute("Dark");
            await Settle(1500);
            vm.StatusText = "Bereit";

            // Hauptfenster: Baum aufgeklappt, Übersicht der Datenquelle
            vm.ExpandAllCommand.Execute(null);
            vm.SelectedNode = null;
            await Shot(window, dir, "hauptfenster");

            // Details einer Sitzung
            if (Find(vm.Nodes, "ALPHA-DC01") is { } dc)
            {
                vm.SelectedNode = dc;
                await Shot(window, dir, "details");
                await Dialog(vm, window, dir, "eintrag-bearbeiten", () => vm.EditCommand.ExecuteAsync(null));
            }
            vm.SelectedNode = Find(vm.Nodes, "Alpha Hotel");
            await Dialog(vm, window, dir, "neuer-eintrag", () => vm.NewItemCommand.ExecuteAsync(null));

            // Terminal mit erfundener Sitzung (kein echter Server)
            var tab = new ConsoleTabViewModel(vm, null, "ALPHA-BACKUP", ConnectionType.Ssh, "root@192.0.2.20", () => new DemoTransport());
            vm.Tabs.Add(tab);
            vm.ApplyTerminalSettingsToTabs();
            vm.SelectedTab = tab;
            await tab.StartAsync();
            await Shot(window, dir, "terminal");
            vm.Tabs.Remove(tab);
            tab.Dispose();
            vm.SelectedTab = vm.Tabs.FirstOrDefault();

            await Dialog(vm, window, dir, "datenquellen", () => vm.ManageSourcesCommand.ExecuteAsync(null), 2500);
            await Dialog(vm, window, dir, "server-einrichten", () => vm.SetupServerCommand.ExecuteAsync(null));
            await Dialog(vm, window, dir, "willkommen", () => vm.RunWelcomeCommand.ExecuteAsync(null));
            await Dialog(vm, window, dir, "einstellungen-sicherheit", () => vm.OpenSettingsCommand.ExecuteAsync("security"));

            // Befehlsbausteine mit geöffnetem Katalog: erste Gruppen aufgeklappt, einige Bausteine angehakt
            await Dialog(vm, window, dir, "befehlskatalog", () => vm.ManageSnippetsCommand.ExecuteAsync(null), prepare: d =>
            {
                if (d is not SnippetsDialogViewModel snippets) return;
                snippets.OpenCatalogCommand.Execute(null);
                foreach (var group in snippets.CatalogGroups.Take(2)) group.IsExpanded = true;
                foreach (var item in snippets.CatalogGroups.First().Items.Take(3)) item.IsChecked = true;
            });

            await SplashShot(dir);

            // Helles Design
            vm.SetThemeCommand.Execute("Light");
            vm.SelectedNode = null;
            vm.StatusText = "Bereit";
            await Shot(window, dir, "hell");
            if (Find(vm.Nodes, "ALPHA-DC01") is { } dc2)
            {
                vm.SelectedNode = dc2;
                await Shot(window, dir, "details-hell");
            }
        }
        finally
        {
            exit();
        }
    }

    private static async Task Dialog(MainViewModel vm, Window window, string dir, string name, Func<Task> open, int wait = 900,
        Action<object?>? prepare = null)
    {
        var running = open();
        await Settle(200);
        // Vorschlag aus dem Windows-Benutzernamen durch einen erfundenen ersetzen.
        if (vm.Dialog is ServerSetupDialogViewModel setup) setup.AdminLogin = "admin.anna";
        prepare?.Invoke(vm.Dialog);
        await Settle(wait);
        await Shot(window, dir, name, 0);
        vm.CancelDialog();
        await running;
        await Settle(300);
        vm.StatusText = "Bereit";
    }

    private static Task Settle(int ms) => Task.Delay(ms);

    /// <summary>Startbildschirm: eigenes Fenster, kurz gezeigt und gerendert.</summary>
    private static async Task SplashShot(string dir)
    {
        var splashVm = new SplashViewModel { StepText = "Datenquelle öffnen …", Progress = 0.62 };
        var splash = new Views.SplashWindow { DataContext = splashVm };
        splash.Show();
        try { await Shot(splash, dir, "startbildschirm", 1200); }
        finally
        {
            splash.Close();
            splashVm.Stop();
        }
    }

    private static async Task Shot(Window window, string dir, string name, int wait = 900)
    {
        if (wait > 0) await Settle(wait);
        var scale = window.RenderScaling;
        var size = new PixelSize((int)Math.Round(window.Bounds.Width * scale), (int)Math.Round(window.Bounds.Height * scale));
        using var bitmap = new RenderTargetBitmap(size, new Vector(96 * scale, 96 * scale));
        bitmap.Render(window);
        bitmap.Save(Path.Combine(dir, name + ".png"), new PngBitmapEncoderOptions());
    }

    private static NodeViewModel? Find(IEnumerable<NodeViewModel> nodes, string name)
    {
        foreach (var node in nodes)
        {
            if (node.Name == name) return node;
            if (Find(node.Children, name) is { } hit) return hit;
        }
        return null;
    }

    /// <summary>Erfundene Linux-Sitzung (Dokumentations-IPs aus RFC 5737).</summary>
    private sealed class DemoTransport : IConsoleTransport
    {
        private const string G = "\e[1;32m", B = "\e[1;34m", D = "\e[0m", Y = "\e[33m", Dim = "\e[90m";
        private static readonly string Prompt = $"{G}root@alpha-backup{D}:{B}~{D}# ";

        private static readonly string Text =
            $"Linux alpha-backup 6.8.0-49-generic x86_64\r\n\r\n" +
            $"Last login: Sat Dec  5 08:12:44 2026 from 192.0.2.50\r\n" +
            $"{Prompt}df -h /srv/backup\r\n" +
            "Filesystem      Size  Used Avail Use% Mounted on\r\n" +
            "/dev/sdb1       3.6T  2.1T  1.4T  61% /srv/backup\r\n" +
            $"{Prompt}systemctl status restic-backup.timer --no-pager\r\n" +
            $"{G}●{D} restic-backup.timer - Nächtliche Sicherung\r\n" +
            "     Loaded: loaded (/etc/systemd/system/restic-backup.timer; enabled)\r\n" +
            $"     Active: {G}active (waiting){D} since Fri 2026-12-04 22:00:01 CET\r\n" +
            "    Trigger: Sat 2026-12-05 22:00:00 CET; 13h left\r\n" +
            $"{Prompt}ping -c 3 192.0.2.10\r\n" +
            "PING 192.0.2.10 (192.0.2.10) 56(84) bytes of data.\r\n" +
            "64 bytes from 192.0.2.10: icmp_seq=1 ttl=128 time=0.412 ms\r\n" +
            "64 bytes from 192.0.2.10: icmp_seq=2 ttl=128 time=0.388 ms\r\n" +
            "64 bytes from 192.0.2.10: icmp_seq=3 ttl=128 time=0.401 ms\r\n\r\n" +
            "--- 192.0.2.10 ping statistics ---\r\n" +
            $"3 packets transmitted, 3 received, {G}0% packet loss{D}, time 2003ms\r\n" +
            $"{Prompt}journalctl -u restic-backup -n 3 --no-pager\r\n" +
            $"{Dim}Dec 04 22:00:01{D} alpha-backup restic[4120]: using parent snapshot 6f2c1a9e\r\n" +
            $"{Dim}Dec 04 22:41:37{D} alpha-backup restic[4120]: {Y}warning: 2 files changed during backup{D}\r\n" +
            $"{Dim}Dec 04 22:41:39{D} alpha-backup restic[4120]: snapshot 9b07d3c4 saved\r\n" +
            Prompt;

        public string Description => "root@192.0.2.20 (Demo)";
        public event Action<ReadOnlyMemory<byte>>? DataReceived;
        public event Action<string?>? Closed { add { } remove { } }
        public event Action<string, bool>? Info { add { } remove { } }

        public Task ConnectAsync(int columns, int rows, CancellationToken ct)
        {
            DataReceived?.Invoke(Encoding.UTF8.GetBytes(Text));
            return Task.CompletedTask;
        }

        public void Send(ReadOnlySpan<byte> data) { }
        public void Resize(int columns, int rows) { }
        public void Dispose() { }
    }
}
#endif
