using System.Windows;
using System.Windows.Controls;
using System.IO;
using SystemCockpit.Services;

namespace SystemCockpit.Controls;

public sealed class VirtualMachinesView : UserControl
{
    private readonly VirtualMachineService _service = new();
    private readonly DataGrid _grid = new() { AutoGenerateColumns = false, IsReadOnly = true };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 12) };
    private readonly ComboBox _actions = new() { MinWidth = 220 };
    private readonly Button _refresh;
    private readonly Button _execute;
    private CancellationTokenSource? _stop;
    private bool _busy;

    public VirtualMachinesView()
    {
        _grid.Columns.Add(Column("VM", nameof(VirtualMachineInfo.Name)));
        _grid.Columns.Add(Column("Plattform", nameof(VirtualMachineInfo.Platform)));
        _grid.Columns.Add(Column("Status", nameof(VirtualMachineInfo.State)));
        _grid.Columns.Add(Column("CPU", nameof(VirtualMachineInfo.ProcessorCount)));
        _grid.Columns.Add(Column("RAM", nameof(VirtualMachineInfo.MemoryAssignedBytes)));
        _grid.Columns.Add(Column("Laufzeit", nameof(VirtualMachineInfo.Uptime)));
        _grid.Columns.Add(Column("Prüfpunkt", nameof(VirtualMachineInfo.Checkpoint)));
        _grid.Columns.Add(Column("Netzwerk", nameof(VirtualMachineInfo.NetworkState)));
        _actions.ItemsSource = Enum.GetValues<VmAction>();
        _actions.SelectedIndex = 0;
        var tools = new WrapPanel { Margin = new Thickness(0, 8, 0, 8) };
        _refresh = new Button { Content = "Hyper-V-VMs neu lesen", Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(10) };
        _refresh.Click += async (_, _) => await RefreshAsync();
        _execute = new Button { Content = "Ausgewählte Aktion mit Bestätigung", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(10) };
        System.Windows.Automation.AutomationProperties.SetName(_refresh, "Hyper-V-Inventar aktualisieren");
        System.Windows.Automation.AutomationProperties.SetName(_actions, "Ausgewählte Hyper-V-Aktion");
        System.Windows.Automation.AutomationProperties.SetName(_execute, "Hyper-V-Aktion mit Bestätigung ausführen");
        System.Windows.Automation.AutomationProperties.SetName(_grid, "Hyper-V virtuelle Computer");
        _execute.Click += async (_, _) => await ExecuteAsync();
        tools.Children.Add(_refresh);
        tools.Children.Add(_actions);
        tools.Children.Add(_execute);
        Content = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition { Height = GridLength.Auto },
                new RowDefinition { Height = GridLength.Auto },
                new RowDefinition { Height = GridLength.Auto },
                new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }
            },
            Children =
            {
                new TextBlock
                {
                    Text = "Virtuelle Computer — offizielle lokale Hyper-V-Verwaltung. VirtualBox, VMware und WSL werden zunächst nur passiv erkannt.",
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8)
                },
                tools,
                _status,
                _grid
            }
        };
        Grid.SetRow(tools, 1);
        Grid.SetRow(_status, 2);
        Grid.SetRow(_grid, 3);
        Loaded += async (_, _) => await RefreshAsync();
        Unloaded += (_, _) => _stop?.Cancel();
    }

    private async Task RefreshAsync()
    {
        if (_busy) return;
        SetBusy(true, "Hyper-V-Inventar wird gelesen …");
        _stop?.Cancel();
        _stop?.Dispose();
        _stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try
        {
            var inventory = await _service.ReadAsync(_stop.Token);
            _grid.ItemsSource = inventory.Machines;
            _status.Text = $"{inventory.Machines.Count} Hyper-V-VMs gelesen. " +
                string.Join(" | ", inventory.Capabilities) +
                ". Fehlende Hyper-V-Rolle oder Rechte bleiben sichtbar; kein Windows-Feature wird installiert.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            System.Text.Json.JsonException or TimeoutException or System.ComponentModel.Win32Exception or
            OperationCanceledException)
        {
            _status.Text = ex is OperationCanceledException
                ? "Hyper-V-Abfrage wurde nach 45 Sekunden sicher beendet. Die übrige Oberfläche bleibt bedienbar."
                : "Hyper-V-Inventar nicht vollständig verfügbar: " + ex.Message;
        }
        finally { SetBusy(false); }
    }

    private async Task ExecuteAsync()
    {
        if (_busy) return;
        if (_grid.SelectedItem is not VirtualMachineInfo vm || _actions.SelectedItem is not VmAction action)
        {
            _status.Text = "VM und Aktion auswählen.";
            return;
        }
        var dangerous = action is VmAction.Shutdown or VmAction.Save or VmAction.Pause;
        var label = action + " / " + vm.Name;
        var message = dangerous
            ? "Die ausgewählte VM wird kontrolliert verändert. Kein harter Turn Off wird verwendet. Fortfahren?\n\n" + label
            : "Ausgewählte VM-Aktion ausführen?\n\n" + label;
        if (MessageBox.Show(Window.GetWindow(this), message, "AETHER Hyper-V-Aktion",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        string? checkpointName = null;
        if (action == VmAction.Checkpoint)
        {
            checkpointName = "AETHER-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
        }
        SetBusy(true, "Hyper-V-Aktion wird ausgeführt und anschließend geprüft …");
        try
        {
            using var actionStop = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var result = await _service.ExecuteAsync(vm, action, checkpointName, true, actionStop.Token);
            _status.Text = result.Detail;
            SetBusy(false);
            await RefreshAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            ArgumentException or System.ComponentModel.Win32Exception or TimeoutException or OperationCanceledException)
        {
            _status.Text = ex is OperationCanceledException
                ? "VM-Aktion wurde kontrolliert abgebrochen."
                : "VM-Aktion nicht ausgeführt: " + ex.Message;
        }
        finally { SetBusy(false); }
    }

    private void SetBusy(bool active, string? status = null)
    {
        _busy = active;
        _refresh.IsEnabled = !active;
        _execute.IsEnabled = !active;
        _actions.IsEnabled = !active;
        if (status is not null) _status.Text = status;
    }

    private static DataGridTextColumn Column(string header, string path) =>
        new() { Header = header, Binding = new System.Windows.Data.Binding(path), IsReadOnly = true, Width = DataGridLength.Auto };
}
