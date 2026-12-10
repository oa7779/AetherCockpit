using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SystemCockpit.Services;
using AetherOperations.Intelligence;

internal sealed class LlamaAcceptanceRuntime : IAsyncDisposable
{
    internal const int Port = 11973;
    internal const string LockDigest = "449f7d731307feb5342b99b1790ec320b25854e8afe7f85464d8019d90245d58";
    internal const string ManifestDigest = "e2a715f83bd1b749f9140aaa946828006ff66db8904147d2afD55f3c1ade5318";
    internal const string ModelDigest = "a9d0a3e1d8c91732a3812becd31f8d4a8ff57414903f226306069f0437e2ac50";
    internal static readonly string AcceptanceRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AETHER", "LocalAI.Acceptance");
    internal static readonly string RuntimeRoot = Path.Combine(AcceptanceRoot, "llama-cpp-b12631-cuda13.5-f7a6ce42");
    internal static readonly string RuntimeDirectory = Path.Combine(RuntimeRoot, "runtime");
    internal static readonly string Executable = Path.Combine(RuntimeDirectory, "llama-server.exe");
    internal static readonly string ModelPath = Path.Combine(AcceptanceRoot,
        "qwen35-4b-pinned-d8b0f5e9760cd168", "models", "blobs", "sha256-" + ModelDigest);
    internal static readonly Uri Endpoint = new($"http://127.0.0.1:{Port}/");
    private readonly string _runRoot;
    private readonly string _modelPath;
    private readonly string _modelDigest;
    private readonly string _modelAlias;
    private readonly bool _noWarmup;
    private readonly string? _chatTemplatePath;
    private readonly int _gpuLayers;
    private readonly HttpClient _client = new(new SocketsHttpHandler
    {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(2)
    }) { Timeout = TimeSpan.FromSeconds(3) };
    private readonly object _logGate = new();
    private readonly StringBuilder _stdout = new(), _stderr = new();
    private bool _captureStartupLog = true;
    private Process? _process;
    public DateTimeOffset? ProcessStartedAt { get; private set; }
    public DateTimeOffset? ListenerReadyAt { get; private set; }
    public DateTimeOffset? ModelReadyAt { get; private set; }
    public DateTimeOffset? CleanupStartedAt { get; private set; }
    public DateTimeOffset? CleanupCompletedAt { get; private set; }
    public int? ProcessId { get; private set; }
    public int? ExitCode { get; private set; }
    public bool? ListenerRemoved { get; private set; }
    public string? ModelHashBefore { get; private set; }
    public string? ModelHashAfter { get; private set; }
    public string? CleanupFailure { get; private set; }
    public string StandardError { get { lock (_logGate) return _stderr.ToString(); } }
    internal void FinishStartupLogCapture() { lock (_logGate) _captureStartupLog = false; }

    internal LlamaAcceptanceRuntime(string runRoot, string? modelPath = null, string? modelDigest = null,
        string modelAlias = "qwen3.5:4b", bool noWarmup = false, string? chatTemplatePath = null,
        int gpuLayers = 999)
    {
        if (gpuLayers < 0) throw new ArgumentOutOfRangeException(nameof(gpuLayers));
        _runRoot = runRoot;
        _modelPath = modelPath ?? ModelPath;
        _modelDigest = modelDigest ?? ModelDigest;
        _modelAlias = modelAlias;
        _noWarmup = noWarmup;
        _chatTemplatePath = chatTemplatePath;
        _gpuLayers = gpuLayers;
    }

    internal static string HashFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    internal static void RequireHash(string path, string expected)
    {
        if (!File.Exists(path) || !string.Equals(HashFile(path), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Digest mismatch: {path}");
    }

    internal static void ValidateArtifacts(string lockPath)
    {
        ValidateRuntimeArtifacts(lockPath);
        RequireHash(ModelPath, ModelDigest);
    }

    internal static void ValidateRuntimeArtifacts(string lockPath)
    {
        RequireHash(lockPath, LockDigest);
        var manifestPath = Path.Combine(RuntimeRoot, "runtime-manifest.json");
        RequireHash(manifestPath, ManifestDigest);
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(manifestPath));
        foreach (var entry in manifest.RootElement.EnumerateArray())
        {
            var name = entry.GetProperty("name").GetString() ?? throw new InvalidDataException("Runtime filename missing.");
            if (Path.GetFileName(name) != name) throw new InvalidDataException("Invalid runtime manifest filename.");
            var path = Path.Combine(RuntimeDirectory, name);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Runtime file is a reparse point.");
            if (new FileInfo(path).Length != entry.GetProperty("bytes").GetInt64())
                throw new InvalidDataException($"Runtime size mismatch: {name}");
            RequireHash(path, entry.GetProperty("sha256").GetString() ?? "");
        }
    }

    internal static void CheckAvailability(IEnumerable<string> activeNames, IEnumerable<IPEndPoint> listeners)
    {
        var blockedNames = new[] { "SystemCockpit", "AetherLocalAiSetup", "ollama", "llama-server" };
        var blocked = activeNames.FirstOrDefault(name => blockedNames.Contains(name, StringComparer.OrdinalIgnoreCase));
        if (blocked is not null) throw new InvalidOperationException($"Foreign process is active: {blocked}");
        if (listeners.Any(item => item.Port is Port or 11435))
            throw new InvalidOperationException("An acceptance port is already in use.");
    }

    internal static void CheckAvailability()
    {
        var processes = Process.GetProcesses();
        try
        {
            CheckAvailability(processes.Select(process => process.ProcessName).ToArray(),
                IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners());
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    internal async Task StartAsync(CancellationToken token)
    {
        CheckAvailability();
        if (Directory.Exists(_runRoot)) throw new IOException("The run root already exists.");
        Directory.CreateDirectory(_runRoot);
        ModelHashBefore = HashFile(_modelPath);
        if (!string.Equals(ModelHashBefore, _modelDigest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Model digest changed before server start.");
        var start = new ProcessStartInfo(Executable)
        {
            WorkingDirectory = RuntimeDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("LLAMA_ARG_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        foreach (var arg in new[] { "--model", _modelPath, "--alias", _modelAlias, "--host", "127.0.0.1",
            "--port", Port.ToString(System.Globalization.CultureInfo.InvariantCulture), "--ctx-size", "8192",
            "--parallel", "1", "--n-gpu-layers", _gpuLayers.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--no-mmproj", "--no-webui", "--jinja", "--verbose" })
            start.ArgumentList.Add(arg);
        if (_noWarmup) start.ArgumentList.Add("--no-warmup");
        if (_chatTemplatePath is not null)
        {
            start.ArgumentList.Add("--chat-template-file");
            start.ArgumentList.Add(_chatTemplatePath);
            start.ArgumentList.Add("--reasoning");
            start.ArgumentList.Add("off");
            start.ArgumentList.Add("--reasoning-format");
            start.ArgumentList.Add("deepseek");
        }
        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (_logGate) { if (_captureStartupLog) _stdout.AppendLine(e.Data); } };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (_logGate) { if (_captureStartupLog) _stderr.AppendLine(e.Data); } };
        if (!process.Start()) { process.Dispose(); throw new InvalidOperationException("llama-server failed to start."); }
        _process = process;
        ProcessId = process.Id;
        ProcessStartedAt = DateTimeOffset.UtcNow;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (process.HasExited) throw new InvalidOperationException($"llama-server exited during startup: {process.ExitCode}");
                var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                    .Where(item => item.Port == Port).ToArray();
                if (listeners.Length > 0)
                {
                    if (listeners.Any(item => !IPAddress.IsLoopback(item.Address)) ||
                        !LocalOllamaRuntime.IsListenerOwnedBy(Port, process.Id))
                        throw new InvalidOperationException("The listener is not owned by the isolated localhost server.");
                    ListenerReadyAt ??= DateTimeOffset.UtcNow;
                    try
                    {
                        using var health = await _client.GetAsync(new Uri(Endpoint, "/health"), deadline.Token).ConfigureAwait(false);
                        if (health.StatusCode == HttpStatusCode.OK)
                        {
                            using var models = await _client.GetAsync(new Uri(Endpoint, "/v1/models"), deadline.Token).ConfigureAwait(false);
                            models.EnsureSuccessStatusCode();
                            using var json = JsonDocument.Parse(await models.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false));
                            if (!json.RootElement.GetProperty("data").EnumerateArray().Any(
                                item => item.GetProperty("id").GetString() == _modelAlias))
                                throw new InvalidDataException("The server did not expose the expected model alias.");
                            ModelReadyAt = DateTimeOffset.UtcNow;
                            return;
                        }
                    }
                    catch (HttpRequestException) when (!process.HasExited) { }
                    catch (TaskCanceledException) when (!deadline.IsCancellationRequested && !process.HasExited) { }
                }
                await Task.Delay(250, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new FabricRuntimeTimeoutException("ModelLoad"); }
    }

    internal bool IsOwnedListenerAlive() => _process is { HasExited: false } process &&
        LocalOllamaRuntime.IsListenerOwnedBy(Port, process.Id);

    internal object Snapshot()
    {
        if (_process is null) return new { pid = ProcessId, alive = false, listener = false };
        _process.Refresh();
        var alive = !_process.HasExited;
        return new
        {
            pid = ProcessId, alive, listener = alive && LocalOllamaRuntime.IsListenerOwnedBy(Port, _process.Id),
            exitCode = alive ? (int?)null : _process.ExitCode,
            cpuSeconds = alive ? _process.TotalProcessorTime.TotalSeconds : (double?)null,
            workingSetBytes = alive ? _process.WorkingSet64 : (long?)null,
            commitBytes = alive ? _process.PrivateMemorySize64 : (long?)null
        };
    }

    internal static async Task StopOwnedProcessAsync(Process process)
    {
        if (!process.HasExited) process.Kill(entireProcessTree: false);
        await process.WaitForExitAsync().WaitAsync(FabricRuntimeTimeouts.Cleanup).ConfigureAwait(false);
        process.WaitForExit();
    }

    public async ValueTask DisposeAsync()
    {
        CleanupStartedAt = DateTimeOffset.UtcNow;
        try
        {
            if (_process is not null)
            {
                await StopOwnedProcessAsync(_process).ConfigureAwait(false);
                ExitCode = _process.ExitCode;
            }
            ListenerRemoved = !IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(item => item.Port == Port);
            if (ListenerRemoved != true) throw new InvalidOperationException("The acceptance listener remains after cleanup.");
            if (ModelHashBefore is not null)
            {
                ModelHashAfter = HashFile(_modelPath);
                if (!string.Equals(ModelHashBefore, ModelHashAfter, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The model blob changed during the run.");
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or
            System.ComponentModel.Win32Exception or TimeoutException)
        {
            CleanupFailure = ex.ToString();
            throw;
        }
        finally
        {
            if (Directory.Exists(_runRoot))
            {
                lock (_logGate)
                {
                    File.WriteAllText(Path.Combine(_runRoot, "runtime-stdout.log"), _stdout.ToString());
                    File.WriteAllText(Path.Combine(_runRoot, "runtime-stderr.log"), _stderr.ToString());
                }
            }
            _process?.Dispose();
            _client.Dispose();
            CleanupCompletedAt = DateTimeOffset.UtcNow;
        }
    }
}
