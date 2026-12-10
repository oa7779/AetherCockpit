using System.IO;
using System.Diagnostics;
using System.Text.Json;

namespace SystemCockpit.Services;

internal sealed record VirtualMachineInfo(Guid Id, string Name, string Platform, string State,
    int? ProcessorCount, long? MemoryAssignedBytes, TimeSpan? Uptime, int? Generation,
    string? Checkpoint, string? NetworkState, bool DestructiveActionAvailable = false);

internal sealed record VmActionResult(bool Succeeded, string Detail);
internal sealed record VirtualMachineInventory(IReadOnlyList<VirtualMachineInfo> Machines,
    IReadOnlyList<string> Capabilities);

internal enum VmAction { Start, Shutdown, Save, Resume, Pause, Checkpoint, Connect }

internal sealed class VirtualMachineService
{
    private static readonly AetherWorkScheduler Scheduler = AetherWorkScheduler.Shared;

    internal async Task<VirtualMachineInventory> ReadAsync(CancellationToken token)
    {
        var output = await Scheduler.RunAsync(AetherWorkPriority.Normal, AetherWorkChannel.PowerShell,
            active => CommandRunner.PowerShellAsync("""
            $ErrorActionPreference='Stop'
            $result=@()
            if(Get-Command Get-VM -ErrorAction SilentlyContinue){
                foreach($vm in @(Get-VM -ErrorAction Stop)){
                    $uptime=$null
                    if($vm.Uptime){$uptime=[long]$vm.Uptime.TotalSeconds}
                    $checkpoint=@(Get-VMSnapshot -VM $vm -ErrorAction SilentlyContinue | Sort-Object CreationTime -Descending | Select-Object -First 1)
                    $adapters=@($vm | Get-VMNetworkAdapter -ErrorAction SilentlyContinue)
                    $result += @{
                        id=[string]$vm.Id;name=[string]$vm.Name;platform='Hyper-V';state=[string]$vm.State;
                        processorCount=[int]$vm.ProcessorCount;memoryAssignedBytes=[long]$vm.MemoryAssigned;
                        uptimeSeconds=$uptime;generation=[int]$vm.Generation;
                        checkpoint=if($checkpoint.Count){[string]$checkpoint[0].Name}else{$null};
                        networkState=($adapters | ForEach-Object {
                            '{0}:{1}' -f $_.Name,$_.Status
                        }) -join '; '
                    }
                }
            }
            @{Machines=@($result); HyperVModule=[bool](Get-Command Get-VM -ErrorAction SilentlyContinue);
              OtherPlatforms=@(
                if(Get-Command VBoxManage.exe -ErrorAction SilentlyContinue){'VirtualBox: passive inventory available'}
                if(Get-Command vmrun.exe -ErrorAction SilentlyContinue){'VMware: passive inventory available'}
                if(Get-Command wsl.exe -ErrorAction SilentlyContinue){'WSL: passive inventory available'}
              )} | ConvertTo-Json -Depth 6 -Compress
            """, active), token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(output);
        var machines = document.RootElement.GetProperty("Machines");
        var list = new List<VirtualMachineInfo>();
        foreach (var row in machines.EnumerateArray())
        {
            var id = Guid.Parse(row.GetProperty("id").GetString()!);
            var uptime = row.TryGetProperty("uptimeSeconds", out var uptimeRow) &&
                uptimeRow.ValueKind == JsonValueKind.Number
                ? TimeSpan.FromSeconds(uptimeRow.GetInt64()) : (TimeSpan?)null;
            list.Add(new(id, Required(row, "name"), "Hyper-V", Required(row, "state"),
                OptionalInt(row, "processorCount"), OptionalLong(row, "memoryAssignedBytes"), uptime,
                OptionalInt(row, "generation"), OptionalText(row, "checkpoint"),
                OptionalText(row, "networkState")));
        }
        var capabilities = new List<string>
        {
            document.RootElement.GetProperty("HyperVModule").GetBoolean()
                ? "Hyper-V: lesender PowerShell-Vertrag verfügbar"
                : "Hyper-V: Modul/Get-VM nicht verfügbar"
        };
        if (document.RootElement.TryGetProperty("OtherPlatforms", out var platforms))
            foreach (var platform in platforms.EnumerateArray())
                if (platform.GetString() is { Length: > 0 } value) capabilities.Add(value);
        return new(list, capabilities);
    }

    internal async Task<VmActionResult> ExecuteAsync(VirtualMachineInfo vm, VmAction action,
        string? checkpointName, bool confirmed, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(vm);
        if (vm.Platform != "Hyper-V" || !confirmed)
            throw new InvalidOperationException("VM-Aktion erfordert eine ausgewählte Hyper-V-VM und separate Bestätigung.");
        if (string.IsNullOrWhiteSpace(vm.Name) || vm.Name.Length > 256 || vm.Name.Any(char.IsControl))
            throw new ArgumentException("Ungültige VM-Identität.", nameof(vm));
        if (action == VmAction.Checkpoint &&
            (string.IsNullOrWhiteSpace(checkpointName) || checkpointName.Length > 128 ||
             checkpointName.Any(char.IsControl)))
            throw new ArgumentException("Prüfpunktname fehlt oder ist ungültig.", nameof(checkpointName));
        var cmdlet = ActionCommand(vm, action, checkpointName);
        if (action == VmAction.Connect)
        {
            var process = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "vmconnect.exe"),
                ArgumentList = { "localhost", vm.Name },
                UseShellExecute = true
            }) ?? throw new InvalidOperationException("vmconnect.exe konnte nicht gestartet werden.");
            process.Dispose();
            return new(true, "VM-Verbindung gestartet.");
        }
        var script = $"$ErrorActionPreference='Stop'; $vm=Get-VM -Id {Quote(vm.Id.ToString())} -ErrorAction Stop; " +
            $"if(!$vm){{throw 'VM-Identität nicht gefunden'}}; {cmdlet} -VM $vm; 'VM_ACTION_OK'";
        var result = await CommandRunner.PowerShellAsync(script, token).ConfigureAwait(false);
        if (!result.Contains("VM_ACTION_OK", StringComparison.Ordinal))
            throw new InvalidOperationException("Hyper-V-Aktion lieferte keinen Abschlussbeleg.");
        return new(true, action + " für " + vm.Name + " abgeschlossen.");
    }

    internal static string ActionCommand(VirtualMachineInfo vm, VmAction action, string? checkpointName) =>
        action switch
        {
            VmAction.Start => "Start-VM",
            VmAction.Shutdown => "Stop-VM -Force:$false",
            VmAction.Save => "Save-VM",
            VmAction.Resume => "Resume-VM",
            VmAction.Pause => "Suspend-VM",
            VmAction.Checkpoint => "Checkpoint-VM -SnapshotName " + Quote(checkpointName!),
            VmAction.Connect => "vmconnect.exe localhost " + Quote(vm.Name),
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };

    private static string Required(JsonElement row, string property) =>
        row.GetProperty(property).GetString() ?? throw new InvalidDataException("VM-Feld fehlt: " + property);
    private static string? OptionalText(JsonElement row, string property) =>
        row.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static int? OptionalInt(JsonElement row, string property) =>
        row.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : null;
    private static long? OptionalLong(JsonElement row, string property) =>
        row.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt64() : null;
    private static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
}
