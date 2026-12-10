using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using SystemCockpit.Services;

namespace SystemCockpit;

internal sealed record PackageListSnapshot(string Kind, IReadOnlyList<WingetRow> Rows, string Info);

public partial class ControlCenterWindow
{
    private sealed record PackageJobSnapshot(WingetRow Row, string State, string Detail);

    private sealed class PackageUiCommitException(string operation, Exception innerException)
        : InvalidOperationException(DesktopUiText.Format("Package.UiCommitFailed", operation, innerException.Message), innerException)
    {
        public string Operation { get; } = operation;
    }

    private async Task CommitPackageUiAsync(Action update, string operation)
    {
        try
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                throw new InvalidOperationException("Der UI-Dispatcher wird bereits beendet.");
            if (Dispatcher.CheckAccess()) update();
            else await Dispatcher.InvokeAsync(update, DispatcherPriority.DataBind).Task.ConfigureAwait(false);
        }
        catch (PackageUiCommitException) { throw; }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or OperationCanceledException)
        {
            throw new PackageUiCommitException(operation, ex);
        }
    }

    private void ApplyPackageSnapshot(PackageListSnapshot snapshot)
    {
        _packageRows = snapshot.Rows.ToList();
        _packageKind = snapshot.Kind;
        PackagesGrid.ItemsSource = _packageRows;
        PackagesInfo.Text = snapshot.Info;
    }

    private Task CommitPackageSnapshotAsync(PackageListSnapshot snapshot, string operation) =>
        CommitPackageUiAsync(() => ApplyPackageSnapshot(snapshot), operation);

    private async Task<PackageListSnapshot> ReadPackageSnapshotAsync(string kind, string searchTerm, CancellationToken token)
    {
        var (script, label) = kind switch
        {
            "list" => (PackageCenter.ListScript, DesktopUiText.Get("Package.ListInstalled")),
            "upgrade" => (PackageCenter.UpgradeListScript, DesktopUiText.Get("Package.ListUpdates")),
            "search" => (PackageCenter.SearchScript(searchTerm), DesktopUiText.Get("Package.Search")),
            _ => throw new ArgumentException("Unbekannte WinGet-Listenart.", nameof(kind))
        };
        var result = await AdminShell.RunAsync(script, TimeSpan.FromMinutes(10), token, ProgressOutput(raw: true));
        if (result.ExitCode != 0)
        {
            if (PackageCenter.IsWingetUnavailable(result))
                throw new InvalidOperationException(DesktopUiText.Format("Package.WingetUnavailable", PackageDiagnostic(result)));
            throw new InvalidOperationException(DesktopUiText.Format("Package.NativeExit", result.ExitCode));
        }
        if (result.OutputTruncated)
            throw new InvalidDataException(DesktopUiText.Get("Package.ParserTruncated"));

        var parsed = await Task.Run(() => PackageCenter.ParseTableWithStatus(result.Output), token);
        if (!parsed.HasHeader && !PackageCenter.IsKnownEmptyResult(result.Output))
        {
            var sample = result.Output.Trim();
            if (sample.Length > 240) sample = sample[..240] + "…";
            throw new InvalidDataException(DesktopUiText.Format("Package.ParserFailed",
                sample.Length == 0 ? DesktopUiText.Get("Package.ParserEmpty") : sample));
        }

        var rows = parsed.Rows.ToArray();
        PackageCenter.RecordEvidence(kind, rows, result.OutputTruncated);
        var blocked = rows.Count(row => !row.Actionable);
        return new(kind, rows, DesktopUiText.Format("Package.Loaded", rows.Length, blocked) +
            (kind == "upgrade" ? DesktopUiText.Get("Package.UpdateListOnly") : ""));
    }

    private static string PackageDiagnostic(CommandResult result)
    {
        var diagnostic = string.IsNullOrWhiteSpace(result.Error) ? result.Output : result.Error;
        diagnostic = diagnostic.Trim();
        return diagnostic.Length > 240 ? diagnostic[..240] + "…" : diagnostic;
    }

    private void ExternalPackagesClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "UniGetUI / WingetUI (*.exe)|UniGetUI.exe;WingetUI.exe",
            Title = DesktopUiText.Get("Package.ExternalSelect") };
        if (dialog.ShowDialog(this) != true) return;
        if (MessageBox.Show(this, DesktopUiText.Format("Package.ExternalConsent", dialog.FileName),
                DesktopUiText.Get("Package.ExternalTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try
        {
            using var process = Process.Start(PackageCenter.ExternalManager(dialog.FileName))
                ?? throw new InvalidOperationException(DesktopUiText.Get("Package.ExternalNoProcess"));
            PackagesInfo.Text = DesktopUiText.Get("Package.ExternalStarted");
            _packageKind = "stale";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException or InvalidOperationException)
        { PackagesInfo.Text = DesktopUiText.Format("Package.ExternalFailed", ex.Message); }
    }

    private async void PackageDetailsClicked(object sender, RoutedEventArgs e)
    {
        if (PackagesGrid.SelectedItems.Count != 1 || PackagesGrid.SelectedItem is not WingetRow row)
        { PackagesInfo.Text = DesktopUiText.Get("Package.SelectOne"); return; }
        string script;
        try { script = PackageCenter.TargetCommandScript("show", row); }
        catch (ArgumentException ex) { PackagesInfo.Text = ex.Message; return; }
        await RunAsync(DesktopUiText.Format("Package.DetailsTitle", row.Id), async token =>
        {
            var result = await AdminShell.RunAsync(script, TimeSpan.FromMinutes(3), token, ProgressOutput(raw: true));
            if (result.ExitCode != 0) throw new InvalidOperationException(DesktopUiText.Format("Package.DetailsExit", result.ExitCode));
            return DesktopUiText.Get("Package.DetailsSource");
        });
    }

    private void PackageExportClicked(object sender, RoutedEventArgs e)
    {
        var rows = PackagesGrid.SelectedItems.Count > 0
            ? PackagesGrid.SelectedItems.Cast<WingetRow>().ToList() : _packageRows;
        var eligible = rows.Where(r => r.Actionable && PackageCenter.ValidSource(r.Source)).ToList();
        try
        {
            var json = PackageCenter.SerializeBundle(eligible);
            var excluded = rows.Count - eligible.Count;
            if (MessageBox.Show(this,
                    DesktopUiText.Format("Package.ExportConsent", eligible.Count, excluded),
                    DesktopUiText.Get("Package.ExportTitle"), MessageBoxButton.YesNo, MessageBoxImage.Information, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            var dialog = new SaveFileDialog { Filter = DesktopUiText.Get("Package.BundleFilter"),
                FileName = "Aether-Software.aether-packages.json" };
            if (dialog.ShowDialog(this) != true) return;
            File.WriteAllText(dialog.FileName, json, new UTF8Encoding(false));
            PackagesInfo.Text = DesktopUiText.Format("Package.Exported", eligible.Count, excluded);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        { PackagesInfo.Text = DesktopUiText.Format("Package.ExportFailed", ex.Message); }
    }

    private async void PackageImportClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = DesktopUiText.Get("Package.BundleFilter") + "|JSON (*.json)|*.json" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var bundle = await Task.Run(() => PackageCenter.ReadBundle(dialog.FileName));
            var rows = bundle.Packages.Select(p => new WingetRow(p.Name, p.Id, p.Version, "", p.Source)).ToArray();
            await CommitPackageSnapshotAsync(new("import", rows, DesktopUiText.Format("Package.Imported", rows.Length)),
                "Paketimport übernehmen");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or JsonException or DecoderFallbackException)
        { PackagesInfo.Text = DesktopUiText.Format("Package.ImportFailed", ex.Message); }
        catch (PackageUiCommitException ex) { PackagesInfo.Text = ex.Message; }
    }

    internal async Task<string> RunPackageQueueAsync(string verb, IReadOnlyList<WingetRow> rows, CancellationToken token,
        Func<WingetRow, CancellationToken, Task<CommandResult>> execute, Action<string, object> journal,
        Func<CancellationToken, Task<PackageListSnapshot>>? refresh = null)
    {
        if (rows.Count is < 1 or > PackageCenter.MaxIds ||
            rows.Select(r => r.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != rows.Count)
            throw new ArgumentException(DesktopUiText.Get("Package.QueueIds"));
        foreach (var row in rows) _ = PackageCenter.TargetCommandScript(verb, row);
        var jobs = rows.Select(row => new PackageJobSnapshot(row, "NICHT GESTARTET",
            DesktopUiText.Get("Package.QueueNotStarted"))).ToArray();
        var terminalErrors = new List<string>();
        PackageListSnapshot? refreshed = null;
        Exception? refreshFailure = null;
        var failed = 0;
        var completed = 0;
        var skipped = 0;
        try
        {
            for (var index = 0; index < jobs.Length; index++)
            {
                var row = jobs[index].Row;
                token.ThrowIfCancellationRequested();
                journal("package-start", new { verb, row.Id, row.Source });
                jobs[index] = jobs[index] with { State = "LAEUFT", Detail = "" };
                try
                {
                    var result = await execute(row, token);
                    if (result.ExitCode == 0)
                    {
                        jobs[index] = jobs[index] with
                        {
                            State = "ABGESCHLOSSEN",
                            Detail = DesktopUiText.Format("Package.QueueExit", result.ExitCode)
                        };
                        completed++;
                    }
                    else if (verb == "upgrade" && result.ExitCode == -1978335189)
                    {
                        jobs[index] = jobs[index] with
                        {
                            State = "KEIN UPGRADE",
                            Detail = DesktopUiText.Format("Package.QueueExit", result.ExitCode)
                        };
                        skipped++;
                    }
                    else
                    {
                        var detail = PackageCenter.IsWingetUnavailable(result)
                            ? DesktopUiText.Format("Package.WingetUnavailable", PackageDiagnostic(result))
                            : DesktopUiText.Format("Package.QueueExit", result.ExitCode);
                        jobs[index] = jobs[index] with { State = "FEHLGESCHLAGEN", Detail = detail };
                        terminalErrors.Add(DesktopUiText.Format("Package.QueueError", row.Id, detail));
                        failed++;
                    }
                }
                catch (OperationCanceledException)
                {
                    jobs[index] = jobs[index] with
                    {
                        State = "ABGEBROCHEN",
                        Detail = DesktopUiText.Get("Package.QueuePartialChanges")
                    };
                    journal("package-result", new
                    {
                        verb, row.Id, row.Source,
                        State = jobs[index].State,
                        Detail = jobs[index].Detail
                    });
                    throw;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or TimeoutException)
                {
                    jobs[index] = jobs[index] with { State = "FEHLGESCHLAGEN", Detail = ex.Message };
                    terminalErrors.Add(DesktopUiText.Format("Package.QueueError", row.Id, ex.Message));
                    failed++;
                }
                journal("package-result", new { verb, row.Id, row.Source, jobs[index].State, jobs[index].Detail });
            }

            if (refresh is not null)
            {
                try { refreshed = await refresh(token); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception or
                    InvalidOperationException or TimeoutException or ArgumentException)
                { refreshFailure = ex; }
            }
        }
        finally
        {
            for (var index = 0; index < jobs.Length; index++)
            {
                if (jobs[index].State is not ("NICHT GESTARTET" or "LAEUFT")) continue;
                var started = jobs[index].State == "LAEUFT";
                jobs[index] = jobs[index] with
                {
                    State = started ? "UNVOLLSTAENDIG" : "NICHT AUSGEFUEHRT",
                    Detail = DesktopUiText.Get(started ? "Package.QueueIncomplete" : "Package.QueueNotStarted")
                };
            }

            await CommitPackageUiAsync(() =>
            {
                foreach (var job in jobs)
                {
                    var entry = _jobs.Add($"{verb} / {job.Row.Id} / {job.Row.Source}");
                    entry.State = job.State;
                    entry.Detail = job.Detail;
                }

                if (refreshed is not null)
                    ApplyPackageSnapshot(refreshed);
                else
                {
                    _packageKind = "stale";
                    PackagesInfo.Text = refreshFailure is null
                        ? DesktopUiText.Get("Package.QueueStale")
                        : DesktopUiText.Format("Package.RefreshFailed", refreshFailure.Message);
                }

                if (terminalErrors.Count > 0)
                    AppendTerminal(string.Join(Environment.NewLine, terminalErrors) + Environment.NewLine);
            }, "Paketwarteschlange abschließen");
        }

        var summary = DesktopUiText.Format("Package.QueueSummary", completed, skipped, failed);
        if (refreshFailure is not null)
            throw new InvalidOperationException(DesktopUiText.Format("Package.RefreshFailed", refreshFailure.Message) +
                Environment.NewLine + summary);
        if (failed > 0) throw new InvalidOperationException(summary + DesktopUiText.Get("Package.QueueFindings"));
        return summary;
    }
}
