using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SystemCockpit.Services;

namespace SystemCockpit.Controls;

public partial class CentralAdministrationView : UserControl
{
    private CancellationTokenSource? _stop;
    private bool _busy;
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromSeconds(30) };

    public CentralAdministrationView()
    {
        InitializeComponent();
        _refresh.Tick += async (_, _) =>
        {
            if (IsVisible && !_busy && Main?.ManagerDeviceTokenAvailable == true)
                await RefreshEnrollmentAsync(CancellationToken.None, quiet: true);
        };
    }

    private MainWindow? Main => Application.Current?.MainWindow as MainWindow;

    private void LoadedHandler(object sender, RoutedEventArgs e)
    {
        _refresh.Start();
        ApplySettings();
    }

    private void UnloadedHandler(object sender, RoutedEventArgs e)
    {
        _refresh.Stop();
        _stop?.Cancel();
    }

    private void ApplySettings()
    {
        var main = Main;
        if (main is null) return;
        var settings = CockpitSettings.Load();
        ServerAddress.Text = settings.ManagerServerUrl;
        GuardianEscalation.IsChecked = settings.ManagerReportingEnabled;
        var connected = main.ManagerDeviceTokenAvailable && settings.ManagerClientMode;
        EnrollmentPanel.Visibility = connected ? Visibility.Collapsed : Visibility.Visible;
        ConnectedPanel.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
        if (!connected)
        {
            StateTitle.Text = "Nicht verbunden";
            StateText.Text = "Dieser Rechner ist mit keiner AETHER-Zentralverwaltung verbunden.";
            StepText.Text = "1 · Manager finden";
        }
        else
        {
            _ = RefreshEnrollmentAsync(CancellationToken.None, quiet: true);
        }
    }

    private async void DiscoverClicked(object sender, RoutedEventArgs e)
    {
        await RunAsync(async token =>
        {
            var candidates = new[]
            {
                "http://127.0.0.1:5187",
                "https://127.0.0.1:5187",
                $"http://{Dns.GetHostName().TrimEnd('.')}:5187",
                $"https://{Dns.GetHostName().TrimEnd('.')}:5187"
            }.Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var candidate in candidates)
            {
                if (await Main!.ProbeManagerEndpointAsync(candidate, token))
                {
                    ServerAddress.Text = candidate;
                    DiscoveryStatus.Text = "Manager gefunden: " + candidate +
                        ". Die Adresse wird erst nach Prüfung und Ihrer Registrierung gespeichert.";
                    StepText.Text = "2 · Serveridentität und Verbindung prüfen";
                    Status.Text = "AETHER Manager auf einem bekannten lokalen Endpunkt gefunden.";
                    EnrollButton.IsEnabled = true;
                    return;
                }
            }
            DiscoveryStatus.Text = "Kein sicherer bekannter AETHER-Endpunkt antwortet. Serveradresse manuell eingeben.";
            Status.Text = "Manager nicht automatisch gefunden; manueller Fallback verfügbar.";
        });
    }

    private async void CheckClicked(object sender, RoutedEventArgs e)
    {
        var server = ServerAddress.Text.Trim();
        await RunAsync(async token =>
        {
            if (!Uri.TryCreate(server, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                throw new ArgumentException("Eine vollständige http://- oder https://-Serveradresse eingeben.");
            if (!await Main!.ProbeManagerEndpointAsync(uri.AbsoluteUri, token))
                throw new InvalidOperationException("Manager-Health-Endpunkt ist nicht erreichbar.");
            DiscoveryStatus.Text = "Manager erreichbar. Host: " + uri.Host + " · Schema: " + uri.Scheme;
            StepText.Text = "2 · Serveridentität geprüft · jetzt Registrierung";
            EnrollButton.IsEnabled = true;
            Status.Text = "Verbindung geprüft; noch keine Registrierung ausgeführt.";
        });
    }

    private async void EnrollClicked(object sender, RoutedEventArgs e)
    {
        var server = ServerAddress.Text.Trim();
        var code = EnrollmentCode.Password;
        if (string.IsNullOrWhiteSpace(code))
        {
            Status.Text = "Den einmaligen Enrollment-Code des Managers eingeben.";
            EnrollmentCode.Focus();
            return;
        }
        var main = Main ?? throw new InvalidOperationException("AETHER-Hauptfenster nicht verfügbar.");
        await RunAsync(async token =>
        {
            var settings = CockpitSettings.Load() with
            {
                ManagerServerUrl = server,
                ManagerClientMode = true,
                ManagerReportingEnabled = false
            };
            settings.Save();
            main.UpdateManagerReportingSettings(settings);
            var result = await main.EnrollManagerAsync(server, code, token);
            EnrollmentCode.Clear();
            StateTitle.Text = "Registrierung ausstehend";
            StateText.Text = "Registrierung wartet auf Administratorfreigabe.";
            EnrollmentStatus.Text = $"Manager: {server}\nRechner: {Environment.MachineName}\nStatus: {result.State}";
            StepText.Text = "3 · Rechner registriert · Administratorfreigabe abwarten";
            RefreshButton.IsEnabled = true;
            TechnicalDetails.Text = $"DeviceId={result.DeviceId:D}";
            Status.Text = "Rechnerregistrierung wurde übermittelt; Administratorfreigabe ist noch erforderlich.";
        });
        code = "";
    }

    private async void RefreshClicked(object sender, RoutedEventArgs e) =>
        await RefreshEnrollmentAsync(_stop?.Token ?? CancellationToken.None);

    private async Task RefreshEnrollmentAsync(CancellationToken token, bool quiet = false)
    {
        var main = Main;
        if (main is null) return;
        var settings = CockpitSettings.Load();
        if (string.IsNullOrWhiteSpace(settings.ManagerServerUrl)) return;
        var probe = await main.ProbeManagerEnrollmentAsync(settings.ManagerServerUrl, token);
        if (probe.ServerState == "approved")
        {
            StateTitle.Text = "Zentralverwaltung verbunden";
            StateText.Text = "Dieser Rechner ist mit dem AETHER Manager verbunden.";
            EnrollmentPanel.Visibility = Visibility.Collapsed;
            ConnectedPanel.Visibility = Visibility.Visible;
            ConnectedSummary.Text = $"Manager: {new Uri(settings.ManagerServerUrl).Host}\n" +
                $"Verbindung: {probe.Detail}\nRechner: {Environment.MachineName}\n" +
                $"Letzte erfolgreiche Prüfung: {probe.CheckedAt:dd.MM.yyyy HH:mm:ss}";
            TechnicalDetails.Text = $"Server={settings.ManagerServerUrl}\nDeviceState={probe.ServerState}";
            if (!quiet) Status.Text = "Zentralverwaltung verbunden.";
            return;
        }
        ConnectedPanel.Visibility = Visibility.Collapsed;
        EnrollmentPanel.Visibility = Visibility.Visible;
        StateTitle.Text = probe.ServerState is "pending" ? "Registrierung ausstehend" : "Nicht verbunden";
        StateText.Text = probe.Detail;
        RefreshButton.IsEnabled = main.ManagerDeviceTokenAvailable;
        EnrollmentStatus.Text = probe.Detail;
        if (!quiet) Status.Text = probe.Detail;
    }

    private async void CheckConnectedClicked(object sender, RoutedEventArgs e) =>
        await RefreshEnrollmentAsync(_stop?.Token ?? CancellationToken.None);

    private async void RenewClicked(object sender, RoutedEventArgs e)
    {
        EnrollmentPanel.Visibility = Visibility.Visible;
        ConnectedPanel.Visibility = Visibility.Collapsed;
        StateTitle.Text = "Registrierung erneuern";
        StateText.Text = "Ein neuer einmaliger Enrollment-Code ist erforderlich. Vorhandenes Gerätetoken bleibt bestehen, bis die neue Registrierung bewusst bestätigt wird.";
        EnrollButton.IsEnabled = true;
        EnrollmentCode.Focus();
    }

    private async void DisconnectClicked(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(Window.GetWindow(this),
                "Lokale Registrierung von dieser Zentralverwaltung trennen? Guardian, lokale Selbstheilung und AETHER Hilfe bleiben aktiv; nur Remoteeskalation wird beendet.",
                "Zentralverwaltung trennen", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        await RunAsync(async token =>
        {
            var settings = CockpitSettings.Load() with
            {
                ManagerClientMode = false,
                ManagerReportingEnabled = false,
                ManagerServerUrl = ""
            };
            await Main!.DisconnectManagerAsync(token);
            settings.Save();
            Main.UpdateManagerReportingSettings(settings);
            ServerAddress.Text = "";
            EnrollmentCode.Clear();
            ApplySettings();
            Status.Text = "Verbindung getrennt. Lokale Funktionen bleiben verfügbar; ausstehende lokale Fälle wurden nicht gelöscht.";
        });
    }

    private async void GuardianEscalation_Changed(object sender, RoutedEventArgs e)
    {
        if (_busy || Main?.ManagerDeviceTokenAvailable != true) return;
        var settings = CockpitSettings.Load() with
        {
            ManagerReportingEnabled = GuardianEscalation.IsChecked == true
        };
        settings.Save();
        Main.UpdateManagerReportingSettings(settings);
        Status.Text = settings.ManagerReportingEnabled
            ? "Guardian- und AETHER-Hilfe-Eskalation aktiviert."
            : "Remoteeskalation deaktiviert; lokale Funktionen bleiben aktiv.";
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (_busy) return;
        _busy = true;
        _stop = new(TimeSpan.FromSeconds(90));
        try { Status.Text = "Vorgang läuft …"; await action(_stop.Token); }
        catch (OperationCanceledException) { Status.Text = "Vorgang abgebrochen."; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or System.Text.Json.JsonException or TimeoutException)
        {
            Status.Text = "Vorgang nicht abgeschlossen: " + ex.Message;
        }
        finally
        {
            _stop.Dispose();
            _stop = null;
            _busy = false;
        }
    }
}
