using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AetherOperations.Intelligence;

namespace SystemCockpit.Services;

internal sealed class LocalOllamaRuntimeException(string reason, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public string Reason { get; } = reason;
}

internal sealed record LocalOllamaRuntimeState(int ProcessId, bool ProcessRunning, Uri Endpoint,
    string ModelStorePath, DateTimeOffset? StartedAt, bool StoreVerified, bool LeaseMatches,
    bool ListenerMatches, bool PortOccupied, string? Issue)
{
    internal bool CanRecover => !ProcessRunning && StoreVerified && LeaseMatches;
}

internal sealed record LocalOllamaRuntimeOutput(string StandardOutput, string StandardError,
    bool CaptureCompleted, bool StandardOutputTruncated, bool StandardErrorTruncated,
    string? StandardOutputReadFailure, string? StandardErrorReadFailure);

internal sealed class LocalOllamaRuntime
{
    private const int MaximumCapturedOutputCharacters = 16 * 1024;
    private sealed class BoundedTextCapture
    {
        private readonly object _gate = new();
        private readonly StringBuilder _text = new();
        private string? _readFailure;
        private bool _truncated;

        internal void Append(ReadOnlySpan<char> text)
        {
            lock (_gate)
            {
                _text.Append(text);
                if (_text.Length > MaximumCapturedOutputCharacters)
                {
                    _text.Remove(0, _text.Length - MaximumCapturedOutputCharacters);
                    _truncated = true;
                }
            }
        }

        internal void SetReadFailure(string failure)
        {
            lock (_gate) _readFailure = failure;
        }

        internal (string Text, string? ReadFailure, bool Truncated) Snapshot()
        {
            lock (_gate) return (_text.ToString(), _readFailure, _truncated);
        }
    }

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static Process? _ownedServer;
    private static Uri? _ownedEndpoint;
    private static string? _ownedStore;
    private static string? _ownedRunRoot;
    private static string? _ownedExecutablePath;
    private static long? _ownedProcessStartTimeUtcTicks;
    private static DateTimeOffset? _ownedStartedAt;
    private readonly Uri _endpoint;
    private readonly string _root;
    private readonly string _modelStore;
    private readonly string _storeOwnershipPath;
    private readonly string _runId;
    private readonly AetherModelStoreAccess _modelStoreAccess;
    private readonly string? _expectedStoreIdentity;
    private readonly Func<string?> _findExecutable;
    private readonly Func<string, CancellationToken, Task<(bool Valid, string? Subject)>> _readSignature;
    private readonly bool _captureProcessOutput;
    private readonly bool _enableDebugLogging;
    private BoundedTextCapture? _standardOutputCapture;
    private BoundedTextCapture? _standardErrorCapture;
    private Task? _standardOutputCaptureTask;
    private Task? _standardErrorCaptureTask;
    internal string RuntimeLeasePath =>
        Path.Combine(_root, AetherLocalAiStoreContract.RuntimeLeaseFileName);

    public LocalOllamaRuntime() : this(new Uri("http://" + AetherLocalAiStoreContract.Host + "/"),
        AetherLocalAiStoreContract.RootPath, AetherOllamaExecutable.Find,
        AetherOllamaExecutable.ReadSignatureAsync,
        modelStorePath: AetherLocalAiStoreContract.ModelStorePath,
        storeOwnershipPath: AetherLocalAiStoreContract.StoreOwnershipPath,
        modelStoreAccess: AetherLocalAiStoreContract.ModelStoreAccess,
        runId: AetherLocalAiStoreContract.RunId,
        expectedStoreIdentity: AetherLocalAiStoreContract.ExpectedStoreIdentity)
    { }

    internal LocalOllamaRuntime(Uri endpoint, string root, Func<string?> findExecutable,
        Func<string, CancellationToken, Task<(bool Valid, string? Subject)>> readSignature,
        bool captureProcessOutput = false, bool enableDebugLogging = false,
        string? modelStorePath = null, string? storeOwnershipPath = null,
        AetherModelStoreAccess? modelStoreAccess = null, string? runId = null,
        string? expectedStoreIdentity = null)
    {
        CompatibleInferenceProvider.ValidateEndpoint(endpoint, false);
        _endpoint = endpoint;
        _root = Path.GetFullPath(root);
        _modelStore = Path.GetFullPath(modelStorePath ?? Path.Combine(_root, "models"));
        _storeOwnershipPath = Path.GetFullPath(storeOwnershipPath ??
            (string.Equals(_modelStore, Path.Combine(_root, "models"),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                ? Path.Combine(_root, AetherLocalAiStoreContract.OwnershipFileName)
                : Path.Combine(Path.GetDirectoryName(_modelStore) ??
                    throw new ArgumentException("Der Modellstore besitzt kein Ownership-Verzeichnis.",
                        nameof(modelStorePath)), AetherLocalAiStoreContract.OwnershipFileName)));
        _runId = runId ?? AetherLocalAiStoreContract.RunId;
        _modelStoreAccess = modelStoreAccess ?? AetherLocalAiStoreContract.ModelStoreAccess;
        _expectedStoreIdentity = expectedStoreIdentity ?? AetherLocalAiStoreContract.ExpectedStoreIdentity;
        if (_modelStoreAccess == AetherModelStoreAccess.ReadOnly &&
            string.IsNullOrWhiteSpace(_expectedStoreIdentity))
            throw new ArgumentException("Ein ReadOnly-Modellstore benötigt eine gepinnte Store-Identität.",
                nameof(expectedStoreIdentity));
        _findExecutable = findExecutable;
        _readSignature = readSignature;
        _captureProcessOutput = captureProcessOutput;
        _enableDebugLogging = enableDebugLogging;
        if (enableDebugLogging && !captureProcessOutput)
            throw new ArgumentException("Runtime-Debuglogging erfordert begrenzte Prozessausgabeerfassung.",
                nameof(enableDebugLogging));
    }

    public async Task<Uri> EnsureAvailableAsync(CompatibleInferenceProvider provider, FabricModel model,
        FabricRunDiagnostics? diagnostics, CancellationToken token)
    {
        var startRequestedAt = DateTimeOffset.UtcNow;
        var startRequestedWatch = Stopwatch.StartNew();
        var endpoint = provider.Info.Endpoint;
        try { await Gate.WaitAsync(token).ConfigureAwait(false); }
        catch
        {
            var failedAt = DateTimeOffset.UtcNow;
            diagnostics?.Update(d => d.RuntimeStartRequested = FabricPhaseTiming.From(startRequestedAt,
                failedAt, Math.Max(0, (failedAt - startRequestedAt).TotalMilliseconds),
                token.IsCancellationRequested ? "Cancelled" : "Failed"));
            throw;
        }
        try
        {
            if (endpoint is null)
                throw new LocalOllamaRuntimeException("EndpointUnavailable", "Der Ollama-Endpunkt fehlt.");
            if (endpoint != _endpoint && endpoint != _ownedEndpoint)
            {
                try { CompatibleInferenceProvider.ValidateEndpoint(endpoint, false); }
                catch (ArgumentException ex)
                { throw new LocalOllamaRuntimeException("EndpointUnavailable", "Der AETHER-Ollama-Endpunkt ist kein sicherer Loopback-Endpunkt.", ex); }
            }
            try { ValidateOwnedStore(model); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
                KeyNotFoundException or InvalidOperationException or ArgumentException)
            { throw new LocalOllamaRuntimeException("RuntimeUnavailable", "Der AETHER-Store-Herkunftsnachweis ist ungültig oder nicht lesbar.", ex); }
            if (_ownedServer is { } exited && exited.HasExited)
            {
                var leaseProblem = _ownedEndpoint is null || _ownedStore is null
                    ? "Endpunkt oder Store fehlen."
                    : RuntimeLeaseProblem(exited, _ownedEndpoint, _ownedStore, _ownedExecutablePath,
                        _ownedProcessStartTimeUtcTicks, model);
                if (leaseProblem is not null)
                    throw new LocalOllamaRuntimeException("RuntimeUnavailable",
                        "Die beendete Runtime besitzt keinen gültigen AETHER-Lease-Nachweis: " +
                        leaseProblem);
                RemoveRuntimeLease(_ownedRunRoot);
                exited.Dispose();
                _ownedServer = null;
                _ownedEndpoint = null;
                _ownedStore = null;
                _ownedRunRoot = null;
                _ownedExecutablePath = null;
                _ownedProcessStartTimeUtcTicks = null;
                _ownedStartedAt = null;
            }
            if (_ownedServer is { } existing)
            {
                if (!string.Equals(_ownedStore, _modelStore, StringComparison.OrdinalIgnoreCase) ||
                    !PathsEqual(_ownedRunRoot, _root) || _ownedEndpoint is null)
                    throw new LocalOllamaRuntimeException("RuntimeUnavailable", "Eine AETHER-Runtime für einen anderen Modellstore ist bereits aktiv.");
                var leaseProblem = _ownedStore is null
                    ? "Store fehlt."
                    : RuntimeLeaseProblem(existing, _ownedEndpoint, _ownedStore, _ownedExecutablePath,
                        _ownedProcessStartTimeUtcTicks, model);
                if (leaseProblem is not null)
                    throw new LocalOllamaRuntimeException("RuntimeUnavailable",
                        "Die laufende Runtime besitzt keinen gültigen AETHER-Lease-Nachweis: " + leaseProblem);
                using var existingProvider = new CompatibleInferenceProvider(provider.Info.Id, FabricProviderKind.Ollama, _ownedEndpoint,
                    runtimePolicy: provider.RuntimePolicy);
                EnsureLoopbackOnly(_ownedEndpoint.Port);
                var reusedListenerStartedAt = DateTimeOffset.UtcNow;
                var reusedListenerWatch = Stopwatch.StartNew();
                try
                {
                    if (!IsListenerOwnedBy(_ownedEndpoint.Port, existing.Id) ||
                        !await ApiReachableAsync(existingProvider, token).ConfigureAwait(false))
                        throw new LocalOllamaRuntimeException("EndpointUnavailable",
                            "Die AETHER-Runtime ist nicht erreichbar oder besitzt den Listener nicht mehr.");
                }
                catch
                {
                    reusedListenerWatch.Stop();
                    diagnostics?.Update(d => d.ListenerReady = FabricPhaseTiming.From(
                        reusedListenerStartedAt, DateTimeOffset.UtcNow,
                        reusedListenerWatch.Elapsed.TotalMilliseconds,
                        token.IsCancellationRequested ? "Cancelled" : "Failed"));
                    throw;
                }
                reusedListenerWatch.Stop();
                var listenerReadyAt = DateTimeOffset.UtcNow;
                diagnostics?.Update(d =>
                {
                    d.RuntimeStartRequested = FabricPhaseTiming.From(startRequestedAt, listenerReadyAt,
                        startRequestedWatch.Elapsed.TotalMilliseconds, "Reused");
                    d.RuntimeProcessStarted = FabricPhaseTiming.At(startRequestedAt, "Reused");
                    d.ListenerReady = FabricPhaseTiming.From(reusedListenerStartedAt, listenerReadyAt,
                        reusedListenerWatch.Elapsed.TotalMilliseconds, "Ready");
                    d.EndpointReachable = true; d.RuntimeStartedByAether = true;
                    d.RuntimeStoreVerified = true; d.RuntimeProcessId = existing.Id; d.OllamaEndpoint = _ownedEndpoint.ToString();
                    d.RuntimeHost = _ownedEndpoint.Authority; d.RuntimeModelStorePath = _modelStore;
                    d.RuntimeStartedAt = _ownedStartedAt;
                    d.RuntimeProcessWorkingSetBytes = TryReadWorkingSet(existing);
                });
                return _ownedEndpoint;
            }

            var selectedEndpoint = HasListener(endpoint.Port) ? FreeLoopbackEndpoint() : endpoint;
            using var selectedProvider = new CompatibleInferenceProvider(provider.Info.Id, FabricProviderKind.Ollama, selectedEndpoint,
                runtimePolicy: provider.RuntimePolicy);
            diagnostics?.Update(d => { d.EndpointReachable = false; d.OllamaEndpoint = selectedEndpoint.ToString(); });

            var executable = _findExecutable();
            if (executable is null)
                throw new LocalOllamaRuntimeException("RuntimeUnavailable", "Ollama ist nicht installiert oder nicht auffindbar.");
            diagnostics?.Update(d => d.RuntimeExecutablePath = executable);
            (bool Valid, string? Subject) signature;
            try { signature = await _readSignature(executable, token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
                Win32Exception or JsonException)
            { throw new LocalOllamaRuntimeException("RuntimeUnavailable", "Die Ollama-Signaturprüfung ist fehlgeschlagen: " + ex.Message, ex); }
            if (!signature.Valid)
                throw new LocalOllamaRuntimeException("RuntimeUnavailable", $"Die Ollama-Programmdatei besitzt keine gültige offizielle Signatur: {executable} ({signature.Subject ?? "kein Unterzeichner"}).");
            var start = new ProcessStartInfo
            {
                FileName = executable, Arguments = "serve", WorkingDirectory = Path.GetDirectoryName(executable)!,
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = _captureProcessOutput,
                RedirectStandardError = _captureProcessOutput
            };
            if (_modelStoreAccess == AetherModelStoreAccess.ReadOnly)
                foreach (var key in start.Environment.Keys.Where(key =>
                             key.StartsWith("OLLAMA_", StringComparison.OrdinalIgnoreCase)).ToArray())
                    start.Environment.Remove(key);
            if (_captureProcessOutput)
            {
                start.StandardOutputEncoding = new UTF8Encoding(false);
                start.StandardErrorEncoding = new UTF8Encoding(false);
            }
            start.Environment[AetherLocalAiStoreContract.EnvironmentVariable] = _modelStore;
            start.Environment[AetherLocalAiStoreContract.HostEnvironmentVariable] = selectedEndpoint.Authority;
            start.Environment["OLLAMA_NO_CLOUD"] = "1";
            start.Environment["OLLAMA_NOPRUNE"] = "1";
            if (_enableDebugLogging)
                start.Environment["OLLAMA_DEBUG"] = "1";
            var processStartRequestedAt = DateTimeOffset.UtcNow;
            startRequestedWatch.Stop();
            diagnostics?.Update(d => d.RuntimeStartRequested = FabricPhaseTiming.From(startRequestedAt,
                processStartRequestedAt, startRequestedWatch.Elapsed.TotalMilliseconds, "Started"));
            var processStartWatch = Stopwatch.StartNew();
            var processStartAt = DateTimeOffset.UtcNow;
            Process process;
            try { process = Process.Start(start) ?? throw new Win32Exception("Ollama konnte nicht gestartet werden."); }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                processStartWatch.Stop();
                diagnostics?.Update(d =>
                {
                    d.RuntimeProcessStarted = FabricPhaseTiming.From(processStartAt, DateTimeOffset.UtcNow,
                        processStartWatch.Elapsed.TotalMilliseconds, "Failed");
                });
                throw new LocalOllamaRuntimeException("RuntimeUnavailable", "Ollama konnte nicht gestartet werden.", ex);
            }
            if (_captureProcessOutput)
            {
                _standardOutputCapture = new();
                _standardErrorCapture = new();
                _standardOutputCaptureTask = CaptureOutputAsync(process.StandardOutput, _standardOutputCapture);
                _standardErrorCaptureTask = CaptureOutputAsync(process.StandardError, _standardErrorCapture);
            }
            processStartWatch.Stop();
            diagnostics?.Update(d => d.RuntimeProcessStarted = FabricPhaseTiming.From(processStartAt,
                DateTimeOffset.UtcNow, processStartWatch.Elapsed.TotalMilliseconds, "Started"));
            var startedAt = DateTimeOffset.UtcNow;

            var listenerStartedAt = DateTimeOffset.UtcNow;
            var listenerWatch = Stopwatch.StartNew();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(FabricRuntimeTimeouts.ListenerReady);
            try
            {
                while (true)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    if (process.HasExited)
                        throw new LocalOllamaRuntimeException("RuntimeUnavailable", $"Ollama wurde mit Exitcode {process.ExitCode} beendet.");
                    if (IsListenerOwnedBy(selectedEndpoint.Port, process.Id) && await ApiReachableAsync(selectedProvider, timeout.Token).ConfigureAwait(false))
                    {
                        EnsureLoopbackOnly(selectedEndpoint.Port);
                        var processStartTicks = process.StartTime.ToUniversalTime().Ticks;
                        var executablePath = WriteRuntimeLease(process, selectedEndpoint,
                            processStartTicks, model);
                        _ownedServer = process;
                        _ownedEndpoint = selectedEndpoint;
                        _ownedStore = _modelStore;
                        _ownedRunRoot = _root;
                        _ownedExecutablePath = executablePath;
                        _ownedProcessStartTimeUtcTicks = processStartTicks;
                        _ownedStartedAt = startedAt;
                        listenerWatch.Stop();
                        var listenerReadyAt = DateTimeOffset.UtcNow;
                        diagnostics?.Update(d =>
                        {
                            d.ListenerReady = FabricPhaseTiming.From(listenerStartedAt, listenerReadyAt,
                                listenerWatch.Elapsed.TotalMilliseconds, "Ready");
                            d.EndpointReachable = true; d.RuntimeStartedByAether = true;
                            d.RuntimeStoreVerified = true; d.RuntimeProcessId = process.Id; d.OllamaEndpoint = selectedEndpoint.ToString();
                            d.RuntimeHost = selectedEndpoint.Authority; d.RuntimeModelStorePath = _modelStore;
                            d.RuntimeStartedAt = startedAt;
                            d.RuntimeProcessWorkingSetBytes = TryReadWorkingSet(process);
                        });
                        return selectedEndpoint;
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(500), timeout.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                listenerWatch.Stop();
                diagnostics?.Update(d => d.ListenerReady = FabricPhaseTiming.From(listenerStartedAt,
                    DateTimeOffset.UtcNow, listenerWatch.Elapsed.TotalMilliseconds, "Timeout"));
                throw new LocalOllamaRuntimeException("EndpointUnavailable", "Die gestartete Ollama-API wurde nicht rechtzeitig bereit.");
            }
            catch
            {
                listenerWatch.Stop();
                diagnostics?.Update(d => d.ListenerReady = FabricPhaseTiming.From(listenerStartedAt,
                    DateTimeOffset.UtcNow, listenerWatch.Elapsed.TotalMilliseconds, "Failed"));
                throw;
            }
            finally
            {
                if (!ReferenceEquals(_ownedServer, process))
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    process.Dispose();
                }
            }
        }
        catch
        {
            var failedAt = DateTimeOffset.UtcNow;
            diagnostics?.Update(d =>
            {
                if (d.RuntimeStartRequested.Result == "NotReached")
                    d.RuntimeStartRequested = FabricPhaseTiming.From(startRequestedAt, failedAt,
                        Math.Max(0, (failedAt - startRequestedAt).TotalMilliseconds), "Failed");
            });
            throw;
        }
        finally { Gate.Release(); }
    }

    internal async Task<LocalOllamaRuntimeState?> InspectOwnedAsync(FabricModel model, CancellationToken token)
    {
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_ownedServer is not { } process || _ownedEndpoint is not { } endpoint ||
                _ownedStore is not { } store)
                return null;
            try { ValidateOwnedStore(model); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
                KeyNotFoundException or InvalidOperationException or ArgumentException)
            {
                return new(process.Id, IsProcessRunning(process), endpoint, store, _ownedStartedAt,
                    false, false, false, HasListener(endpoint.Port), ex.Message);
            }
            var running = IsProcessRunning(process);
            var leaseProblem = RuntimeLeaseProblem(process, endpoint, store, _ownedExecutablePath,
                _ownedProcessStartTimeUtcTicks, model);
            var listenerMatches = running && IsListenerOwnedBy(endpoint.Port, process.Id);
            var issue = leaseProblem;
            if (running && !listenerMatches)
                issue ??= "Der AETHER-Prozess besitzt den erwarteten Loopback-Port nicht.";
            return new(process.Id, running, endpoint, store, _ownedStartedAt, true,
                leaseProblem is null, listenerMatches, HasListener(endpoint.Port), issue);
        }
        finally { Gate.Release(); }
    }

    internal static async Task StopOwnedAsync(FabricRunDiagnostics? diagnostics = null)
    {
        var cleanupStartedAt = DateTimeOffset.UtcNow;
        var cleanupWatch = Stopwatch.StartNew();
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var process = _ownedServer;
            var storePath = _ownedStore;
            if (process is null)
            {
                diagnostics?.Update(d => d.RuntimeCleanup = FabricPhaseTiming.At(
                    DateTimeOffset.UtcNow, "NotOwned"));
                return;
            }

            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                using var timeout = new CancellationTokenSource(FabricRuntimeTimeouts.Cleanup);
                try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested)
                { throw new FabricRuntimeTimeoutException("RuntimeCleanup"); }
                diagnostics?.Update(d => d.RuntimeProcessExitCode = process.ExitCode);
            }
            catch (FabricRuntimeTimeoutException)
            {
                cleanupWatch.Stop();
                diagnostics?.Update(d => d.RuntimeCleanup = FabricPhaseTiming.From(cleanupStartedAt,
                    DateTimeOffset.UtcNow, cleanupWatch.Elapsed.TotalMilliseconds, "Timeout"));
                throw;
            }
            catch
            {
                cleanupWatch.Stop();
                diagnostics?.Update(d => d.RuntimeCleanup = FabricPhaseTiming.From(cleanupStartedAt,
                    DateTimeOffset.UtcNow, cleanupWatch.Elapsed.TotalMilliseconds, "Failed"));
                throw;
            }
            process.Dispose();
            RemoveRuntimeLease(_ownedRunRoot);
            _ownedServer = null;
            _ownedEndpoint = null;
            _ownedStore = null;
            _ownedRunRoot = null;
            _ownedExecutablePath = null;
            _ownedProcessStartTimeUtcTicks = null;
            _ownedStartedAt = null;
            cleanupWatch.Stop();
            diagnostics?.Update(d => d.RuntimeCleanup = FabricPhaseTiming.From(cleanupStartedAt,
                DateTimeOffset.UtcNow, cleanupWatch.Elapsed.TotalMilliseconds, "Stopped"));
        }
        finally { Gate.Release(); }
    }

    internal async Task<LocalOllamaRuntimeOutput> ReadCapturedOutputAsync()
    {
        var tasks = new[] { _standardOutputCaptureTask, _standardErrorCaptureTask }
            .Where(task => task is not null).Cast<Task>().ToArray();
        var completed = tasks.All(task => task.IsCompleted);
        if (tasks.Length > 0 && !completed)
        {
            try
            {
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                completed = true;
            }
            catch (TimeoutException)
            {
            }
        }
        var stdout = _standardOutputCapture?.Snapshot() ?? (string.Empty, null, false);
        var stderr = _standardErrorCapture?.Snapshot() ?? (string.Empty, null, false);
        return new(stdout.Item1, stderr.Item1, completed, stdout.Item3, stderr.Item3,
            stdout.Item2, stderr.Item2);
    }

    private static async Task CaptureOutputAsync(StreamReader reader, BoundedTextCapture capture)
    {
        var buffer = new char[2048];
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false);
                if (read == 0) break;
                capture.Append(buffer.AsSpan(0, read));
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            capture.SetReadFailure(ex.GetType().Name);
        }
    }

    private static long? TryReadWorkingSet(Process process)
    {
        try { return process.WorkingSet64; }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        { return null; }
    }

    private static async Task<bool> ApiReachableAsync(CompatibleInferenceProvider provider, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try { _ = await provider.ReadOllamaVersionAsync(timeout.Token).ConfigureAwait(false); return true; }
        catch (HttpRequestException) { return false; }
        catch (InvalidDataException) { return false; }
        catch (JsonException) { return false; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
    }

    private string WriteRuntimeLease(Process process, Uri endpoint, long processStartTimeUtcTicks,
        FabricModel model)
    {
        var path = RuntimeLeasePath;
        Directory.CreateDirectory(_root);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var executablePath = process.MainModule?.FileName ??
                throw new LocalOllamaRuntimeException("RuntimeUnavailable", "Der gestartete AETHER-Prozess besitzt keinen lesbaren Programmpfad.");
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       4096, FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(stream, new
                {
                    schema = 1,
                    processId = process.Id,
                    processStartTimeUtcTicks,
                    executablePath,
                    endpoint = endpoint.ToString(),
                    runId = _runId,
                    runRoot = _root,
                    modelStorePath = _modelStore,
                    modelStoreAccess = _modelStoreAccess.ToString(),
                    storeIdentity = _expectedStoreIdentity,
                    modelId = model.Id,
                    modelDigest = model.Digest
                }, FabricJson.Options);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
            return executablePath;
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private string? RuntimeLeaseProblem(Process process, Uri endpoint, string storePath,
        string? ownedExecutablePath, long? ownedProcessStartTimeUtcTicks, FabricModel model)
    {
        try
        {
            var path = RuntimeLeasePath;
            if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return "Runtime-Lease fehlt oder ist umgeleitet.";
            var info = new FileInfo(path);
            if (info.Length is <= 0 or > 16384)
                return "Runtime-Lease überschreitet das Größenlimit.";
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 8 });
            var lease = document.RootElement;
            var executable = ownedExecutablePath;
            if (IsProcessRunning(process))
            {
                var currentExecutable = process.MainModule?.FileName;
                if (!PathsEqual(currentExecutable, executable ?? ""))
                    return "Programmpfad des laufenden Prozesses stimmt nicht mit dem AETHER-Startnachweis überein.";
                if (ownedProcessStartTimeUtcTicks is null ||
                    process.StartTime.ToUniversalTime().Ticks != ownedProcessStartTimeUtcTicks)
                    return "Startzeit des laufenden Prozesses stimmt nicht mit dem AETHER-Startnachweis überein.";
            }
            if (lease.GetProperty("schema").GetInt32() != 1 ||
                lease.GetProperty("processId").GetInt32() != process.Id ||
                lease.GetProperty("processStartTimeUtcTicks").GetInt64() != ownedProcessStartTimeUtcTicks ||
                string.IsNullOrWhiteSpace(executable) ||
                !PathsEqual(lease.GetProperty("executablePath").GetString(), executable) ||
                !string.Equals(lease.GetProperty("endpoint").GetString(), endpoint.ToString(), StringComparison.Ordinal) ||
                !PathsEqual(lease.GetProperty("modelStorePath").GetString(), storePath) ||
                !PathsEqual(lease.GetProperty("runRoot").GetString(), _root) ||
                !string.Equals(lease.GetProperty("runId").GetString(), _runId, StringComparison.Ordinal) ||
                !string.Equals(lease.GetProperty("modelStoreAccess").GetString(),
                    _modelStoreAccess.ToString(), StringComparison.Ordinal) ||
                !string.Equals(lease.GetProperty("storeIdentity").GetString(),
                    _expectedStoreIdentity, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(lease.GetProperty("modelId").GetString(), model.Id, StringComparison.Ordinal) ||
                !string.Equals(lease.GetProperty("modelDigest").GetString(), model.Digest,
                    StringComparison.OrdinalIgnoreCase))
                return "Runtime-Lease stimmt nicht mit Prozess, Startzeit, Programmdatei, Endpunkt und AETHER-Store überein.";
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            KeyNotFoundException or InvalidOperationException or ArgumentException or
            System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return "Runtime-Lease konnte nicht verifiziert werden (" + ex.GetType().Name + ").";
        }
    }

    private static bool PathsEqual(string? first, string second)
    {
        if (string.IsNullOrWhiteSpace(first)) return false;
        try
        {
            return string.Equals(Path.GetFullPath(first), Path.GetFullPath(second),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool IsProcessRunning(Process process)
    {
        try { return !process.HasExited; }
        catch (InvalidOperationException) { return false; }
    }

    private static void RemoveRuntimeLease(string? runRoot)
    {
        if (runRoot is null) return;
        var path = Path.Combine(runRoot, AetherLocalAiStoreContract.RuntimeLeaseFileName);
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("AETHER Ollama-Runtime-Lease konnte nicht entfernt werden: {0}", ex.Message);
        }
    }

    private static bool HasListener(int port) =>
        IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port);

    private static Uri FreeLoopbackEndpoint()
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            try
            {
                listener.Start();
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                if (port != AetherLocalAiStoreContract.AcceptanceTestPort)
                    return new Uri($"http://127.0.0.1:{port}/");
            }
            finally { listener.Stop(); }
        }
        throw new LocalOllamaRuntimeException("EndpointUnavailable", "Kein freier Ollama-Loopback-Port außerhalb des Acceptance-Ports verfügbar.");
    }

    private static void EnsureLoopbackOnly(int port)
    {
        var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Where(e => e.Port == port).ToArray();
        if (listeners.Length == 0 || listeners.Any(e => !IPAddress.IsLoopback(e.Address)))
            throw new LocalOllamaRuntimeException("EndpointUnavailable", "Der Ollama-Listener ist nicht ausschließlich auf Loopback begrenzt.");
    }

    internal static bool IsListenerOwnedBy(int port, int processId) =>
        FindTcpRow(row => row.State == 2 && (ushort)IPAddress.NetworkToHostOrder((short)row.LocalPort) == port &&
            row.ProcessId == processId);

    internal static bool IsLoopbackConnectionOwnedBy(int port, int clientPort, int processId)
    {
        var loopback = BitConverter.ToUInt32(IPAddress.Loopback.GetAddressBytes());
        return FindTcpRow(row => row.State == 5 && row.LocalAddress == loopback && row.RemoteAddress == loopback &&
            (ushort)IPAddress.NetworkToHostOrder((short)row.LocalPort) == port &&
            (ushort)IPAddress.NetworkToHostOrder((short)row.RemotePort) == clientPort &&
            row.ProcessId == processId);
    }

    private static bool FindTcpRow(Func<TcpRow, bool> predicate)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var size = 0;
            var result = GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 5, 0);
            if (result != 122) throw new Win32Exception((int)result);
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                result = GetExtendedTcpTable(buffer, ref size, false, 2, 5, 0);
                if (result == 122) continue;
                if (result != 0) throw new Win32Exception((int)result);
                var count = Marshal.ReadInt32(buffer);
                var rowSize = Marshal.SizeOf<TcpRow>();
                for (var index = 0; index < count; index++)
                {
                    var row = Marshal.PtrToStructure<TcpRow>(IntPtr.Add(buffer, 4 + index * rowSize));
                    if (predicate(row))
                        return true;
                }
                return false;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        throw new Win32Exception(122, "Die TCP-Prozesszuordnung änderte sich während der Prüfung.");
    }

    private void ValidateOwnedStore(FabricModel model)
    {
        var expected = _modelStore;
        var file = _storeOwnershipPath;
        if (!Directory.Exists(expected) || !File.Exists(file))
            throw new LocalOllamaRuntimeException("ModelMissing", "Der freigegebene AETHER-Modellstore oder sein Herkunftsnachweis fehlt.");
        for (var item = new DirectoryInfo(expected); item is not null; item = item.Parent)
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new LocalOllamaRuntimeException("RuntimeUnavailable", "Der AETHER-Modellstore enthält eine nicht freigegebene Umleitung.");
        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
            throw new LocalOllamaRuntimeException("RuntimeUnavailable", "Der Store-Herkunftsnachweis ist umgeleitet.");
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > 65536)
            throw new LocalOllamaRuntimeException("RuntimeUnavailable", "Der Store-Herkunftsnachweis überschreitet das Größenlimit.");
        if (_expectedStoreIdentity is { } expectedIdentity)
        {
            var actualIdentity = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            var expectedHash = expectedIdentity.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                ? expectedIdentity[7..] : expectedIdentity;
            if (!actualIdentity.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new LocalOllamaRuntimeException("RuntimeUnavailable",
                    "Die externe Store-Ownership stimmt nicht mit der gepinnten Store-Identität überein.");
            stream.Position = 0;
        }
        using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 8 });
        var owner = document.RootElement;
        if (owner.GetProperty("schema").GetInt32() != 1 ||
            !string.Equals(Path.GetFullPath(owner.GetProperty("modelStorePath").GetString()!), expected, StringComparison.OrdinalIgnoreCase) ||
            !owner.GetProperty("models").EnumerateArray().Any(item =>
                item.GetProperty("modelId").GetString() == model.Id &&
                string.Equals(item.GetProperty("digest").GetString(), model.Digest, StringComparison.OrdinalIgnoreCase)))
            throw new LocalOllamaRuntimeException("ModelMissing", "Das Modell ist im AETHER-Store nicht mit dem erwarteten Digest freigegeben.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TcpRow
    {
        public uint State, LocalAddress, LocalPort, RemoteAddress, RemotePort, ProcessId;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int tableClass, uint reserved);
}
