using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SystemCockpit.Services;

namespace SystemCockpit;

internal sealed class AetherHelpWindow : Window
{
    private readonly AetherHelpService _service = new();
    private readonly ComboBox _category = new();
    private readonly Button _start = new();
    private readonly Button _cancel = new();
    private readonly TextBlock _status = new();
    private CancellationTokenSource? _stop;

    internal AetherHelpWindow()
    {
        Title = "AETHER Hilfe";
        Width = 620;
        Height = 430;
        MinWidth = 520;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(8, 8, 20));
        Foreground = Brushes.White;
        var root = new StackPanel { Margin = new Thickness(28) };
        Content = root;
        root.Children.Add(new TextBlock
        {
            Text = "AETHER prüft den Rechner",
            FontSize = 28,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(36, 255, 227))
        });
        root.Children.Add(new TextBlock
        {
            Text = "Was funktioniert nicht? Optional; die Auswahl verbessert nur die Priorisierung.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 12)
        });
        _category.ItemsSource = new Dictionary<AetherHelpCategory, string>
        {
            [AetherHelpCategory.Application] = "Programm funktioniert nicht",
            [AetherHelpCategory.Network] = "Internet oder Netzwerk",
            [AetherHelpCategory.SlowComputer] = "Rechner ist langsam",
            [AetherHelpCategory.Printing] = "Drucken",
            [AetherHelpCategory.Aether] = "AETHER",
            [AetherHelpCategory.Other] = "Sonstiges"
        };
        _category.DisplayMemberPath = "Value";
        _category.SelectedValuePath = "Key";
        _category.SelectedIndex = 0;
        root.Children.Add(_category);
        var actions = new WrapPanel { Margin = new Thickness(0, 18, 0, 12) };
        _start.Content = "Rechner prüfen und Unterstützung anfordern";
        _start.Style = (Style)FindResource("AetherPrimaryButton");
        _start.Click += StartAsync;
        _cancel.Content = "Abbrechen";
        _cancel.Style = (Style)FindResource("AetherSecondaryButton");
        _cancel.Click += (_, _) => _stop?.Cancel();
        _cancel.IsEnabled = false;
        actions.Children.Add(_start);
        actions.Children.Add(_cancel);
        root.Children.Add(actions);
        _status.TextWrapping = TextWrapping.Wrap;
        _status.Text = "Es werden nur fallrelevante lokale Messwerte erfasst. Technische Rohdaten werden nicht angezeigt.";
        root.Children.Add(_status);
        Closed += (_, _) => _stop?.Cancel();
    }

    private async void StartAsync(object sender, RoutedEventArgs e)
    {
        if (_stop is not null) return;
        _start.IsEnabled = false;
        _cancel.IsEnabled = true;
        _category.IsEnabled = false;
        _stop = new(TimeSpan.FromMinutes(2));
        _status.Text = "AETHER erfasst einen konsistenten lokalen Snapshot …";
        try
        {
            CockpitSettings settings;
            try { settings = CockpitSettings.Load(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                System.Text.Json.JsonException or ArgumentException)
            {
                settings = new();
            }
            var category = _category.SelectedValue is AetherHelpCategory value
                ? value : AetherHelpCategory.Other;
            var result = await _service.CaptureAsync(category, settings, _stop.Token);
            using var manager = new ManagerReportingService(static _ => { });
            manager.Configure(settings);
            try
            {
                using var deliveryTimeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                deliveryTimeout.CancelAfter(TimeSpan.FromSeconds(15));
                await manager.DrainHealthQueueOnceAsync(deliveryTimeout.Token);
                _status.Text = result.Message;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or
                OperationCanceledException or UnauthorizedAccessException or InvalidDataException or
                System.Text.Json.JsonException)
            {
                _status.Text = result.Message + " Der Manager ist aktuell nicht erreichbar; der Fall bleibt sicher in der lokalen Offlinequeue.";
            }
            _start.Content = "Unterstützung wurde angefordert";
            _cancel.IsEnabled = false;
        }
        catch (OperationCanceledException)
        {
            _status.Text = "Prüfung abgebrochen. Es wurde keine Übertragung gestartet.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            ArgumentException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
        {
            _status.Text = "Die lokale Aufnahme konnte nicht abgeschlossen werden. Bestehende AETHER-Daten wurden nicht verändert: " +
                ex.Message;
        }
        finally
        {
            _stop.Dispose();
            _stop = null;
            if (!_status.Text.Contains("angefordert", StringComparison.Ordinal))
                _start.IsEnabled = true;
            _category.IsEnabled = true;
            _cancel.IsEnabled = false;
        }
    }
}
