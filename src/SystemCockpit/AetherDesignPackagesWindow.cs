using System.ComponentModel;
using System.IO;
using System.Security;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SystemCockpit.Services;

namespace SystemCockpit;

internal sealed class AetherDesignPackagesWindow : Window
{
    private readonly AetherDesignPackages _packages = new();
    private readonly WindowsAetherDesignDesktop _desktop = new();
    private AetherDesignSession<AetherWindowsDesktopState> _session;
    private readonly ComboBox _designs = new();
    private readonly ComboBox _colorMode = new();
    private readonly TextBlock _capabilities = new();
    private readonly TextBlock _preview = new();
    private readonly Image _previewImage = new();
    private readonly TextBlock _status = new();
    private readonly Button _apply = new();
    private readonly Button _keep = new();
    private readonly Button _restore = new();
    private readonly Button _discard = new();

    internal AetherDesignPackagesWindow()
    {
        _session = new(_packages, _desktop);
        Title = "AETHER-Desktop";
        Width = 760;
        Height = 720;
        MinWidth = 620;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(8, 8, 18));
        Foreground = new SolidColorBrush(Color.FromRgb(235, 241, 249));
        WindowAppearance.Apply(this);

        var root = new StackPanel { Margin = new Thickness(24) };
        Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        root.Children.Add(Heading("AETHER-Desktop", 25));
        root.Children.Add(Paragraph(
            "Wähle einen nativen 4K-Synthwave-Hintergrund. Änderungen werden vor dem Anwenden bestätigt und anschließend von Windows geprüft."));

        root.Children.Add(Heading("Hintergrundbild", 17));
        _designs.ItemsSource = AetherDesignPackages.Catalog;
        _designs.DisplayMemberPath = nameof(AetherDesignInfo.DisplayName);
        _designs.SelectedIndex = 0;
        _designs.Margin = new Thickness(0, 7, 0, 10);
        _designs.SelectionChanged += (_, _) => ShowPreview();
        root.Children.Add(_designs);

        _previewImage.Height = 300;
        _previewImage.Stretch = Stretch.Uniform;
        _previewImage.Margin = new Thickness(0, 0, 0, 10);
        root.Children.Add(_previewImage);
        _preview.TextWrapping = TextWrapping.Wrap;
        _preview.Margin = new Thickness(0, 0, 0, 14);
        root.Children.Add(_preview);

        root.Children.Add(Heading("Windows-Farbmodus", 17));
        _colorMode.Items.Add(new KeyValuePair<string, string>("keep", "Bestehenden Modus beibehalten"));
        _colorMode.Items.Add(new KeyValuePair<string, string>("dark", "Dunkel"));
        _colorMode.Items.Add(new KeyValuePair<string, string>("light", "Hell"));
        _colorMode.DisplayMemberPath = "Value";
        _colorMode.SelectedValuePath = "Key";
        _colorMode.SelectedValue = "keep";
        _colorMode.Margin = new Thickness(0, 7, 0, 14);
        root.Children.Add(_colorMode);

        root.Children.Add(Heading("AETHER-Bildschirmschoner", 17));
        root.Children.Add(Paragraph("Getrennte Funktion; der Wallpaper-Wechsel aktiviert oder konfiguriert den Bildschirmschoner nicht."));

        var actions = new WrapPanel { Margin = new Thickness(0, 4, 0, 8) };
        _apply.Content = "Als Hintergrund anwenden";
        _apply.Click += (_, _) => ApplySelection();
        _keep.Content = "Änderungen behalten";
        _keep.Click += (_, _) => KeepChanges();
        _restore.Content = "Vorherigen Zustand wiederherstellen";
        _restore.Click += (_, _) => RestoreAndReport();
        _discard.Content = "Gespeicherten Rückweg verwerfen";
        _discard.Click += (_, _) => DiscardCheckpoint();
        foreach (var button in new[] { _apply, _keep, _restore, _discard })
        {
            button.Margin = new Thickness(3);
            button.Padding = new Thickness(11, 7, 11, 7);
            actions.Children.Add(button);
        }
        root.Children.Add(actions);

        _status.TextWrapping = TextWrapping.Wrap;
        _status.Margin = new Thickness(0, 4, 0, 10);
        root.Children.Add(_status);

        var technical = new Expander { Header = "Technische Details", IsExpanded = false, Margin = new Thickness(0, 6, 0, 0) };
        _capabilities.TextWrapping = TextWrapping.Wrap;
        _capabilities.Margin = new Thickness(0, 8, 0, 0);
        technical.Content = _capabilities;
        root.Children.Add(technical);

        ShowPreview();
        RefreshState();
    }

    private static TextBlock Heading(string text, double size) => new()
    {
        Text = text,
        FontSize = size,
        FontWeight = FontWeights.SemiBold,
        Foreground = new SolidColorBrush(Color.FromRgb(36, 255, 227)),
        Margin = new Thickness(0, 8, 0, 0)
    };

    private static TextBlock Paragraph(string text) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 7, 0, 12)
    };

    private AetherDesignInfo? SelectedDesign => _designs.SelectedItem as AetherDesignInfo;

    private AetherDesignComponent SelectedComponents() => AetherDesignComponent.Wallpaper |
        (_colorMode.SelectedValue is string value && value != "keep"
            ? AetherDesignComponent.ColorMode
            : AetherDesignComponent.None);

    private AetherDesignColorMode? SelectedColorMode() => _colorMode.SelectedValue switch
    {
        "dark" => AetherDesignColorMode.Dark,
        "light" => AetherDesignColorMode.Light,
        _ => null
    };

    private void ShowPreview()
    {
        if (SelectedDesign is not { } design) return;
        var selection = AetherDesignPackages.Select(design.Variant, AetherDesignComponent.Wallpaper);
        using var stream = _packages.OpenPreviewResource(selection);
        _previewImage.Source = stream is null ? null : Decode(stream);
        _preview.Text = $"{design.Description}\n3840 × 2160 PNG · Original-AETHER-Logo · Cyan / Magenta / AETHER-Schwarz";
    }

    private static BitmapImage Decode(Stream stream)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private void ApplySelection()
    {
        if (SelectedDesign is not { } design) return;
        var components = SelectedComponents();
        if (!_desktop.Capabilities.Allows(components))
        {
            _status.Text = "Die ausgewählten Windows-Funktionen sind auf diesem System nicht verfügbar.";
            return;
        }
        if (WindowsAetherDesignDesktop.HasPendingCheckpoint)
        {
            _status.Text = "Ein gespeicherter Rückweg ist vorhanden. Zuerst behalten, wiederherstellen oder bewusst verwerfen.";
            return;
        }
        string scope = components.HasFlag(AetherDesignComponent.ColorMode)
            ? "Desktophintergrund und Windows-Farbmodus"
            : "Desktophintergrund";
        if (MessageBox.Show(this,
                $"{scope} anwenden?\n\nDer bisherige Windows-Zustand wird als persistenter Rückweg gespeichert.",
                "AETHER-Desktopänderung bestätigen", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        try
        {
            var selection = AetherDesignPackages.Select(design.Variant, components, SelectedColorMode());
            _session.Apply(selection, AetherDesignConsent.Confirmed);
            _status.Text = "Windows hat die Änderung übernommen. Der persistente Rückweg bleibt verfügbar.";
            RefreshState();

            switch (ReturnPathDecisionWindow.Ask(this))
            {
                case ReturnPathDecision.Keep:
                    Close();
                    break;
                case ReturnPathDecision.Restore:
                    if (RestoreSelection()) Close();
                    break;
                case ReturnPathDecision.Cancel:
                    _status.Text = "Abgebrochen; die angewendete Änderung und der gespeicherte Rückweg bleiben bestehen.";
                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or Win32Exception or SecurityException)
        {
            TraceError(ex);
            _status.Text = "Desktopänderung fehlgeschlagen: " + ex.Message;
            RefreshState();
        }
    }

    private void KeepChanges()
    {
        if (!HasCheckpoint()) return;
        _status.Text = "Änderungen behalten. Der gespeicherte Rückweg bleibt verfügbar.";
        Close();
    }

    private void RestoreAndReport()
    {
        RestoreSelection();
    }

    private bool RestoreSelection()
    {
        if (!HasCheckpoint()) return false;
        try
        {
            bool restored = _session.Checkpoint is not null
                ? _session.Restore(AetherDesignConsent.Confirmed)
                : _desktop.RestorePendingCheckpoint();
            _status.Text = restored
                ? "Vorheriger Desktopzustand wiederhergestellt und von Windows verifiziert."
                : "Kein gespeicherter Desktop-Rückweg vorhanden.";
            RefreshState();
            return restored;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or Win32Exception or SecurityException)
        {
            TraceError(ex);
            _status.Text = "Wiederherstellung fehlgeschlagen; der Rückweg bleibt erhalten: " + ex.Message;
            RefreshState();
            return false;
        }
    }

    private void DiscardCheckpoint()
    {
        if (!HasCheckpoint()) return;
        if (MessageBox.Show(this,
                "Den gespeicherten Rückweg dauerhaft verwerfen? Der aktuelle Desktopzustand wird nicht geändert.",
                "AETHER-Rückweg verwerfen", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        try
        {
            if (_session.Checkpoint is not null)
                _desktop.DiscardPendingCheckpoint();
            else
                _desktop.DiscardPendingCheckpoint();
            _session = new(_packages, _desktop);
            _status.Text = "Gespeicherter Rückweg wurde bewusst verworfen.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException)
        {
            TraceError(ex);
            _status.Text = "Rückweg konnte nicht verworfen werden: " + ex.Message;
        }
        RefreshState();
    }

    private bool HasCheckpoint() => _session.Checkpoint is not null || WindowsAetherDesignDesktop.HasPendingCheckpoint;

    private void RefreshState()
    {
        bool checkpoint = HasCheckpoint();
        var capabilities = _desktop.Capabilities;
        _keep.IsEnabled = checkpoint;
        _restore.IsEnabled = checkpoint;
        _discard.IsEnabled = checkpoint;
        _apply.IsEnabled = !checkpoint && capabilities.Allows(AetherDesignComponent.Wallpaper);
        _capabilities.Text =
            $"Windows 11 25H2+: {(capabilities.Windows1125H2OrLater ? "erfüllt" : "nicht erfüllt")}\n" +
            $"Erkanntes Build: {capabilities.WindowsBuild}\n" +
            $"Wallpaper setzen/lesen: {(capabilities.WallpaperAvailable ? "verfügbar" : "nicht verfügbar")}\n" +
            $"Farbmodus lesen/setzen: {(capabilities.ColorModeAvailable ? "verfügbar" : "nicht verfügbar")}\n" +
            $"Bildschirmschoner: {(capabilities.ScreensaverInstalled ? "installiert" : "nicht installiert")}\n" +
            $"Rückweg: {(checkpoint ? "persistiert" : "nicht vorhanden")}";
        if (checkpoint && string.IsNullOrWhiteSpace(_status.Text))
            _status.Text = "Ein persistenter Rückweg ist vorhanden. Der aktuelle Desktop bleibt unverändert, bis Sie bewusst handeln.";
    }

    private static void TraceError(Exception exception) =>
        System.Diagnostics.Trace.TraceError("AETHER-Designpaket: {0}", exception);
}

internal enum ReturnPathDecision { Keep, Restore, Cancel }

internal sealed class ReturnPathDecisionWindow : Window
{
    internal static ReturnPathDecision Ask(Window owner)
    {
        var decision = new ReturnPathDecisionWindow { Owner = owner };
        decision.ShowDialog();
        return decision.Decision;
    }

    private ReturnPathDecisionWindow()
    {
        Decision = ReturnPathDecision.Cancel;
        Title = "AETHER-Desktopzustand";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(10, 10, 24));
        Foreground = Brushes.White;
        var root = new StackPanel { Margin = new Thickness(22) };
        Content = root;
        root.Children.Add(new TextBlock
        {
            Text = "Der neue Desktopzustand wurde angewendet und von Windows verifiziert.",
            FontSize = 16,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        });
        root.Children.Add(new TextBlock
        {
            Text = "Der Wiederherstellungspunkt bleibt bei jeder Auswahl gespeichert.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 16)
        });
        var actions = new StackPanel();
        AddAction(actions, "Änderungen behalten", ReturnPathDecision.Keep);
        AddAction(actions, "Vorherigen Zustand wiederherstellen", ReturnPathDecision.Restore);
        AddAction(actions, "Abbrechen", ReturnPathDecision.Cancel);
        root.Children.Add(actions);
    }

    private ReturnPathDecision Decision { get; set; }

    private void AddAction(Panel panel, string text, ReturnPathDecision decision)
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 4, 0, 4), Padding = new Thickness(12, 8, 12, 8) };
        button.Click += (_, _) => { Decision = decision; Close(); };
        panel.Children.Add(button);
    }
}
