using System.Windows;
using System.Windows.Controls;
using SystemCockpit.Services;

namespace SystemCockpit;

internal enum AssistantRestartDecision
{
    Later,
    RestartNow,
    CloseAssistant
}

internal sealed class AssistantRestartWindow : Window
{
    internal AssistantRestartDecision Decision { get; private set; } = AssistantRestartDecision.Later;

    internal AssistantRestartWindow(string reason)
    {
        Title = "AETHER | Neustart entscheiden";
        Width = 620;
        SizeToContent = SizeToContent.Height;
        MinWidth = 520;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "WindowBackdrop");
        SetResourceReference(ForegroundProperty, "ModernTextPrimary");
        WindowAppearance.Apply(this);

        var root = new StackPanel { Margin = new Thickness(24) };
        root.Children.Add(new TextBlock
        {
            Text = "Neustart empfohlen",
            Style = (Style)FindResource("AetherPageTitle"),
            Margin = new Thickness(0, 0, 0, 10)
        });
        root.Children.Add(new TextBlock
        {
            Text = reason + "\n\nWindows bleibt unverändert, bis Sie „Jetzt neu starten“ ausdrücklich wählen.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 20)
        });

        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var restart = new Button
        {
            Content = "Jetzt neu starten",
            MinWidth = 145,
            Style = (Style)FindResource("AetherDangerButton")
        };
        var later = new Button
        {
            Content = "Später",
            IsDefault = true,
            IsCancel = true,
            MinWidth = 100,
            Margin = new Thickness(10, 0, 0, 0),
            Style = (Style)FindResource("AetherPrimaryButton")
        };
        var close = new Button
        {
            Content = "Assistent abschließen",
            MinWidth = 160,
            Margin = new Thickness(10, 0, 0, 0),
            Style = (Style)FindResource("AetherSecondaryButton")
        };
        restart.Click += (_, _) => Decide(AssistantRestartDecision.RestartNow);
        later.Click += (_, _) => Decide(AssistantRestartDecision.Later);
        close.Click += (_, _) => Decide(AssistantRestartDecision.CloseAssistant);
        buttons.Children.Add(restart);
        buttons.Children.Add(later);
        buttons.Children.Add(close);
        root.Children.Add(buttons);
        Content = root;
        Loaded += (_, _) => later.Focus();
    }

    private void Decide(AssistantRestartDecision decision)
    {
        Decision = decision;
        DialogResult = decision != AssistantRestartDecision.Later;
    }
}
