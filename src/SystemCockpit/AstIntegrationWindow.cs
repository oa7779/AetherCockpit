using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Media;
using Microsoft.Win32;
using SystemCockpit.Services;

namespace SystemCockpit;

internal sealed class AstIntegrationWindow : Window
{
    internal AstIntegrationWindow()
    {
        Title = "AST / ARIA – lokale lesende Integration";
        Width = 740;
        Height = 620;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(12, 9, 32));
        Foreground = Brushes.White;
        WindowAppearance.Apply(this);
        var panel = new StackPanel { Margin = new Thickness(22) };
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var integration = AetherAriaIntegration.Current;
        panel.Children.Add(new TextBlock
        {
            Text = "AETHER funktioniert ohne ARIA. Nur dieselbe Windows-/WSL-Maschine wird unterstuetzt.\n" +
                "Keine Fernadministration, keine Maintenance-Aktionen und keine automatisierte Koppelung.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16)
        });
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 17 };
        var code = new TextBlock { FontSize = 24, Margin = new Thickness(0, 12, 0, 12) };
        panel.Children.Add(status);
        panel.Children.Add(code);
        panel.Children.Add(new TextBlock { Text = "Postfachpfad fuer die authentifizierte ARIA-Administratorseite:" });
        var mailbox = AetherAriaIntegration.MailboxPath;
        var linuxPath = "/mnt/" + char.ToLowerInvariant(mailbox[0]) + mailbox[2..].Replace('\\', '/');
        panel.Children.Add(new TextBox { Text = linuxPath, IsReadOnly = true, Margin = new Thickness(0, 6, 0, 12) });
        panel.Children.Add(new TextBlock
        {
            Text = "ARIA: /aether-integration oeffnen und dort mit dem bestehenden Administratorkonto anmelden. " +
                "Die beiden Vergleichscodes muessen exakt gleich sein.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12)
        });
        var discover = new Button { Content = "Lokale ARIA-WSL-Installation auswaehlen / erkennen", Margin = new Thickness(0, 4, 0, 4) };
        var begin = new Button { Content = "Einmaliges Pairingangebot erstellen (noch kein Vertrauen)", Margin = new Thickness(0, 4, 0, 4) };
        var confirm = new Button { Content = "Codes verglichen – als Windows-Benutzer bestaetigen", Margin = new Thickness(0, 4, 0, 4) };
        var revoke = new Button { Content = "Pairing widerrufen", Margin = new Thickness(0, 4, 0, 4) };
        panel.Children.Add(discover);
        panel.Children.Add(begin);
        panel.Children.Add(confirm);
        panel.Children.Add(revoke);
        var working = false;
        async Task Invoke(Func<Task> action)
        {
            if (working) return;
            working = true;
            discover.IsEnabled = begin.IsEnabled = confirm.IsEnabled = revoke.IsEnabled = false;
            try { await action(); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                CryptographicException or JsonException or ArgumentException or FormatException or InvalidOperationException)
            {
                System.Diagnostics.Trace.TraceError("AETHER AST-Bedienung: {0}", ex);
                MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally { working = false; Refresh(); }
        }
        discover.Click += async (_, _) =>
        {
            var picker = new OpenFolderDialog { Title = "ARIA-Repository in der lokalen WSL-Installation auswaehlen" };
            if (picker.ShowDialog(this) != true) return;
            await Invoke(() => { integration.Discover(picker.FolderName); return Task.CompletedTask; });
        };
        begin.Click += async (_, _) =>
        {
            if (MessageBox.Show(this, "AST aktivieren und ein einmaliges lokales Pairingangebot fuer diese ARIA-Installation " +
                "erstellen? Es wird noch kein Vertrauen erteilt.", Title,
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            await Invoke(() => integration.BeginAsync(integration.DiscoveredRoot
                ?? throw new InvalidOperationException("Zuerst die lokale ARIA-Installation auswaehlen.")));
        };
        confirm.Click += async (_, _) =>
        {
            if (MessageBox.Show(this, "Ist auf der persoenlich angemeldeten ARIA-Administratorseite derselbe Code sichtbar?\n\n" +
                integration.Code + "\n\nNur bei exakter Uebereinstimmung bestaetigen.", Title,
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            await Invoke(() => { integration.Confirm(); return Task.CompletedTask; });
        };
        revoke.Click += async (_, _) =>
        {
            if (MessageBox.Show(this, "Leseberechtigung widerrufen? AETHER bleibt installiert und eigenstaendig nutzbar.",
                Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            await Invoke(() => { integration.Revoke(); return Task.CompletedTask; });
        };
        void Refresh()
        {
            status.Text = integration.Status + (integration.LastExchange is null ? "" : "\nLetzter Datenaustausch: " + integration.LastExchange);
            code.Text = integration.Code is null ? "Noch kein bestaetigbarer Vergleichscode" : "Vergleichscode: " + integration.Code;
            if (working) return;
            discover.IsEnabled = !integration.CanRevoke;
            begin.IsEnabled = !integration.CanRevoke && integration.DiscoveredRoot is not null;
            confirm.IsEnabled = integration.CanConfirm;
            revoke.IsEnabled = integration.CanRevoke;
        }
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => Refresh();
        Loaded += (_, _) => { Refresh(); timer.Start(); };
        Closed += (_, _) => timer.Stop();
    }
}
