using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SystemCockpit.Services;

namespace AetherScreensaver;

internal sealed class SaverConfigurationWindow : Window
{
    private readonly ComboBox _profile = new();
    private readonly CheckBox _liveData = new()
        { Content = "Live-Systemdaten im Vollbild anzeigen" };
    private readonly CheckBox _multiMonitor = new()
        { Content = "Alle Monitore vollständig darstellen" };
    private readonly CheckBox _reduceMotion = new()
        { Content = "Animationen reduzieren (Windows Reduced Motion wird immer beachtet)" };
    private readonly CheckBox _showFps = new()
        { Content = "FPS und Framezeit als interne Diagnose anzeigen" };
    private readonly CheckBox _logPerformance = new()
        { Content = "Leistungsdiagnose aggregiert protokollieren" };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };

    internal SaverConfigurationWindow()
    {
        Title = "AETHER Bildschirmschoner-Leistung";
        Width = 560;
        Height = 500;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(8, 5, 22));
        Foreground = new SolidColorBrush(Color.FromRgb(225, 234, 247));
        var settings = CockpitSettings.Load();
        var root = new StackPanel { Margin = new Thickness(24) };
        root.Children.Add(new TextBlock
        {
            Text = "AETHER Bildschirmschoner",
            FontSize = 24, FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(36, 255, 227))
        });
        root.Children.Add(new TextBlock
        {
            Text = "Die Windows-Vorschau bleibt leicht. Der echte Vollbildmodus erhält Komponenten und Livewerte; das Rendering wird unabhängig von der Datenaufnahme mit bis zu 60 FPS animiert.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 16)
        });
        _profile.ItemsSource = new[]
        {
            new KeyValuePair<string, string>("automatic", "Automatisch"),
            new KeyValuePair<string, string>("saving", "Energiesparend"),
            new KeyValuePair<string, string>("balanced", "Ausgewogen"),
            new KeyValuePair<string, string>("fluid", "Flüssig / 60 FPS – vollständige AETHER-Animation für leistungsfähige Systeme")
        };
        _profile.DisplayMemberPath = "Value";
        _profile.SelectedValuePath = "Key";
        _profile.SelectedValue = settings.ScreensaverPerformanceMode;
        System.Windows.Automation.AutomationProperties.SetName(_profile, "Bildschirmschoner-Leistungsprofil");
        root.Children.Add(new TextBlock { Text = "Leistungsprofil", Margin = new Thickness(0, 0, 0, 4) });
        root.Children.Add(_profile);
        foreach (var box in new[] { _liveData, _multiMonitor, _reduceMotion, _showFps, _logPerformance })
        {
            box.Margin = new Thickness(0, 10, 0, 0);
            box.Foreground = Foreground;
            root.Children.Add(box);
        }
        _liveData.IsChecked = settings.ScreensaverLiveSystemData;
        _multiMonitor.IsChecked = settings.ScreensaverMultiMonitor;
        _reduceMotion.IsChecked = settings.ScreensaverReduceAnimations;
        _showFps.IsChecked = settings.ScreensaverShowFps;
        _logPerformance.IsChecked = settings.ScreensaverLogPerformance;
        var save = new Button
        {
            Content = "Einstellungen speichern", Padding = new Thickness(16, 8, 16, 8),
            Margin = new Thickness(0, 20, 0, 0), IsDefault = true
        };
        save.Click += (_, _) =>
        {
            try
            {
                (settings with
                {
                    ScreensaverPerformanceMode = _profile.SelectedValue?.ToString() ?? "automatic",
                    ScreensaverLiveSystemData = _liveData.IsChecked == true,
                    ScreensaverMultiMonitor = _multiMonitor.IsChecked == true,
                    ScreensaverReduceAnimations = _reduceMotion.IsChecked == true,
                    ScreensaverShowFps = _showFps.IsChecked == true,
                    ScreensaverLogPerformance = _logPerformance.IsChecked == true
                }).Save();
                Close();
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException)
            {
                _status.Text = "Einstellungen konnten nicht gespeichert werden: " + ex.Message;
            }
        };
        root.Children.Add(save);
        root.Children.Add(_status);
        Content = root;
    }
}
