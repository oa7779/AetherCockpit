using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AetherLocalAiSetup;
using AetherOperations.Intelligence;
using Microsoft.Win32.SafeHandles;

namespace SystemCockpit.Services;

internal enum NemotronRuntimeState { Stopped, Loading, Ready, Stopping, Error }

internal sealed class NemotronProductRuntime : IAsyncDisposable
{
    internal const int Port = 11973;
    private const string CandidateHash = "f132feb7cd5b2ec7d67bce9058fd93a6c79bdbd56ccf9ac279391364e8f22942";
    private const string RuntimeLockHash = "449f7d731307feb5342b99b1790ec320b25854e8afe7f85464d8019d90245d58";
    private const string ManifestHash = "5a68699faaf3318b101f12fc23d437b6fd6a3b0c0af3a01124b838cc5c753aad";
    private const string TemplateHash = "ab7813c3abdd9cb655905a410728b26c7884eca45ddfab8d9f931553485a7862";
    private const long Gib = 1024L * 1024 * 1024;
    private readonly List<FileStream> _leases = [];
    private readonly List<SafeFileHandle> _directoryLeases = [];
    private readonly HttpClient _client;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly StringBuilder _log = new();
    private Process? _process;
    private SafeFileHandle? _job;
    private AnonymousPipeServerStream? _pipe;
    private Task? _logTask;
    private bool _disposed;
    private readonly string _payload = Path.Combine(AppContext.BaseDirectory, "Nemotron");
    private static readonly string ModelPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AETHER", "LocalAI.Acceptance",
        "nemotron-3-nano-30b-a3b-v2-candidate", "models", "NVIDIA-Nemotron-3-Nano-30B-A3B-Q4_K_M.gguf");
    internal static readonly Uri Endpoint = new($"http://127.0.0.1:{Port}/");
    internal static bool ModelPresent => File.Exists(ModelPath);
    internal static string QualifiedModelPath => ModelPath;
    internal NemotronRuntimeState State { get; private set; } = NemotronRuntimeState.Stopped;
    internal string? Error { get; private set; }
    internal int? ProcessId => _process?.Id;
    internal int? LastProcessId { get; private set; }
    internal int? LastExitCode { get; private set; }
    internal bool? ListenerRemoved { get; private set; }
    internal event Action? Changed;
    internal string Log { get { lock (_log) return _log.ToString(); } }
    internal bool IsReady => State == NemotronRuntimeState.Ready && OwnsListener();
    internal HttpClient Client => _client;

    internal NemotronProductRuntime()
    {
        _client = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(2), ConnectCallback = ConnectOwnedAsync
        }) { Timeout = Timeout.InfiniteTimeSpan };
        _client.DefaultRequestHeaders.ConnectionClose = true;
    }

    private async ValueTask<Stream> ConnectOwnedAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        if (context.DnsEndPoint.Port != Port || context.DnsEndPoint.Host != "127.0.0.1")
            throw new HttpRequestException("Nicht freigegebener Nemotron-Endpunkt.");
        var process = _process ?? throw new HttpRequestException("Kein AETHER-eigener Nemotron-Prozess.");
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, Port), token).ConfigureAwait(false);
            var clientPort = ((IPEndPoint)socket.LocalEndPoint!).Port;
            for (var attempt = 0; attempt < 5; attempt++)
            {
                if (!process.HasExited && LocalOllamaRuntime.IsLoopbackConnectionOwnedBy(Port, clientPort, process.Id))
                    return new NetworkStream(socket, ownsSocket: true);
                await Task.Delay(20, token).ConfigureAwait(false);
            }
            throw new HttpRequestException("Die Nemotron-Verbindung gehört nicht zum gestarteten Prozess.");
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal async Task StartAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (State == NemotronRuntimeState.Ready)
            {
                if (!OwnsListener()) throw new InvalidOperationException("Die Listenerownership ging verloren.");
                return;
            }
            if (_process is not null) throw new InvalidOperationException("Die vorherige Nemotron-Runtime wurde nicht bereinigt.");
            SetState(NemotronRuntimeState.Loading);
            Error = null;
            LastProcessId = null;
            LastExitCode = null;
            ListenerRemoved = null;
            lock (_log) _log.Clear();
            try
            {
                var hardware = await new AetherSetupHardwareProbe().ReadAsync(token).ConfigureAwait(false);
                var tier = AetherHardwareTiers.Evaluate(hardware);
                if (tier.Tier != AetherHardwareTier.Tier3AdvancedLocal ||
                    hardware.AvailableRamBytes < 24 * Gib ||
                    !hardware.Gpus.Any(gpu => gpu.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) &&
                        gpu.AvailableVramBytes >= 10 * Gib))
                    throw new InvalidOperationException("Für Nemotron 30B sind Tier 3 sowie mindestens 24 GiB freier RAM und 10 GiB freier NVIDIA-VRAM erforderlich.");
                if (Listeners().Length != 0)
                    throw new InvalidOperationException($"Der Nemotron-Port {Port} wird bereits verwendet.");
                await Task.Run(() => VerifyAndLease(token), token).ConfigureAwait(false);
                StartOwnedProcess();
                await WaitForReadinessAsync(token).ConfigureAwait(false);
                SetState(NemotronRuntimeState.Ready);
            }
            catch (Exception ex)
            {
                Error = ex.Message;
                try { await CleanupAsync().ConfigureAwait(false); }
                catch (Exception cleanup) when (cleanup is IOException or InvalidOperationException or Win32Exception or TimeoutException)
                {
                    Error += " Cleanup fehlgeschlagen: " + cleanup.Message;
                    Trace.TraceError("Nemotron Cleanup: {0}", cleanup);
                }
                SetState(NemotronRuntimeState.Error);
                Trace.TraceError("Nemotron Produktstart: {0}", ex);
                throw;
            }
        }
        finally { _gate.Release(); }
    }

    private void VerifyAndLease(CancellationToken token)
    {
        ValidateProtectedDirectory(AppContext.BaseDirectory);
        ValidateProtectedDirectory(_payload);
        var runtime = Path.Combine(_payload, "runtime");
        ValidateProtectedDirectory(runtime);
        var candidate = LeaseHash(Path.Combine(_payload, "candidate-lock.json"), CandidateHash, token);
        using (var json = JsonDocument.Parse(candidate))
        {
            var root = json.RootElement;
            if (root.GetProperty("candidateId").GetString() != AetherV2ProductSemanticCheck.QualifiedModelId ||
                root.GetProperty("model").GetProperty("sha256").GetString() != AetherV2ProductSemanticCheck.QualifiedModelDigest ||
                root.GetProperty("model").GetProperty("bytes").GetInt64() != 22421827488L ||
                root.GetProperty("runtime").GetProperty("commit").GetString() != "e300919cc704ddde3a8a8346a8714f57eeeee71b")
                throw new InvalidDataException("Der Candidate-Lock beschreibt nicht den qualifizierten Kandidaten.");
        }
        LeaseHash(Path.Combine(_payload, "runtime-lock.json"), RuntimeLockHash, token);
        LeaseHash(Path.Combine(_payload, "chat-template.jinja"), TemplateHash, token);
        var manifestBytes = LeaseHash(Path.Combine(_payload, "runtime-manifest.json"), ManifestHash, token);
        using var manifest = JsonDocument.Parse(manifestBytes);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in manifest.RootElement.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            var name = item.GetProperty("name").GetString() ?? throw new InvalidDataException("Runtime-Dateiname fehlt.");
            if (Path.GetFileName(name) != name || !names.Add(name))
                throw new InvalidDataException("Ungültiger oder doppelter Runtime-Dateiname.");
            var path = Path.Combine(runtime, name);
            if (new FileInfo(path).Length != item.GetProperty("bytes").GetInt64())
                throw new InvalidDataException("Runtime-Dateigröße stimmt nicht: " + name);
            LeaseHash(path, item.GetProperty("sha256").GetString() ?? "", token, returnBytes: false);
        }
        if (!names.Contains("llama-server.exe") ||
            Directory.EnumerateFiles(runtime).Any(path => !names.Contains(Path.GetFileName(path))) ||
            Directory.EnumerateDirectories(runtime).Any())
            throw new InvalidDataException("Runtime-Verzeichnis enthält unerwartete oder fehlende Dateien.");
        LeaseModelDirectories();
        if (new FileInfo(ModelPath).Length != 22421827488L)
            throw new InvalidDataException("Nemotron-Modellgröße stimmt nicht.");
        LeaseHash(ModelPath, AetherV2ProductSemanticCheck.QualifiedModelDigest, token, returnBytes: false);
    }

    private void LeaseModelDirectories()
    {
        var profile = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
            .TrimEnd(Path.DirectorySeparatorChar);
        var modelDirectory = Path.GetDirectoryName(ModelPath) ?? throw new InvalidDataException("Modellverzeichnis fehlt.");
        if (!modelDirectory.StartsWith(profile + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Das Kandidatenmodell liegt nicht im Benutzerprofil.");
        var parents = new Stack<string>();
        for (var path = modelDirectory; path.Length >= profile.Length; path = Path.GetDirectoryName(path)!)
        {
            parents.Push(path);
            if (path.Equals(profile, StringComparison.OrdinalIgnoreCase)) break;
        }
        foreach (var path in parents)
        {
            var handle = Native.CreateFile(path, 0, 3, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero);
            if (handle.IsInvalid) { handle.Dispose(); throw new Win32Exception(Marshal.GetLastWin32Error()); }
            _directoryLeases.Add(handle);
            if (!Native.GetFileInformationByHandle(handle, out var info))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if ((info.Attributes & (uint)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Das Modellverzeichnis enthält einen Reparsepunkt: " + path);
        }
    }

    private byte[] LeaseHash(string path, string expected, CancellationToken token, bool returnBytes = true)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Eine Kandidatendatei ist ein Reparsepunkt: " + path);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024,
            FileOptions.SequentialScan);
        _leases.Add(stream);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var copy = returnBytes ? new MemoryStream() : null;
        var buffer = new byte[1024 * 1024];
        int read;
        while ((read = stream.Read(buffer)) != 0)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, read);
            copy?.Write(buffer, 0, read);
        }
        if (!string.Equals(Convert.ToHexString(hash.GetHashAndReset()), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Integritätsprüfung fehlgeschlagen: " + Path.GetFileName(path));
        stream.Position = 0;
        return copy?.ToArray() ?? [];
    }

    private static void ValidateProtectedDirectory(string directory)
    {
        var programFiles = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles))
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
        if (!path.StartsWith(programFiles, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Die Nemotron-Runtime muss im geschützten AETHER-Installationsverzeichnis liegen.");
        var trustedInstaller = (SecurityIdentifier)new NTAccount(@"NT SERVICE\TrustedInstaller").Translate(typeof(SecurityIdentifier));
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        for (var current = path; current.Length >= programFiles.Length - 1; current = Path.GetDirectoryName(current)!)
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Das Runtime-Verzeichnis enthält einen Reparsepunkt.");
            var security = new DirectoryInfo(current).GetAccessControl();
            var owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier
                ?? throw new UnauthorizedAccessException("Besitzer des Runtime-Verzeichnisses ist nicht verfügbar.");
            if (owner != administrators && owner != system && owner != trustedInstaller)
                throw new UnauthorizedAccessException("Das Runtime-Verzeichnis hat keinen geschützten Besitzer.");
            const FileSystemRights write = FileSystemRights.Write | FileSystemRights.Delete |
                FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions |
                FileSystemRights.TakeOwnership | (FileSystemRights)0x50000000;
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                var sid = (SecurityIdentifier)rule.IdentityReference;
                if (rule.AccessControlType == AccessControlType.Allow &&
                    (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                    (rule.FileSystemRights & write) != 0 &&
                    sid != administrators && sid != system && sid != trustedInstaller)
                    throw new UnauthorizedAccessException("Das Runtime-Verzeichnis ist für nicht privilegierte Identitäten schreibbar.");
            }
            if (current.Equals(programFiles.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)) break;
        }
    }

    private void StartOwnedProcess()
    {
        _job = Native.CreateJobObject(IntPtr.Zero, null);
        if (_job.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var limits = new Native.ExtendedLimitInformation
        {
            BasicLimitInformation = new Native.BasicLimitInformation { LimitFlags = 0x2000 }
        };
        if (!Native.SetInformationJobObject(_job, 9, ref limits, (uint)Marshal.SizeOf<Native.ExtendedLimitInformation>()))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        _pipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var executable = Path.Combine(_payload, "runtime", "llama-server.exe");
        var template = Path.Combine(_payload, "chat-template.jinja");
        var arguments = new[] { executable, "--model", ModelPath, "--alias", AetherV2ProductSemanticCheck.QualifiedModelId,
            "--host", "127.0.0.1", "--port", Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--ctx-size", "8192", "--parallel", "1", "--n-gpu-layers", "16", "--no-mmproj", "--no-webui",
            "--jinja", "--no-warmup", "--chat-template-file", template, "--reasoning", "off", "--reasoning-format", "deepseek" };
        if (arguments.Any(value => value.Contains('"')))
            throw new InvalidDataException("Ungültiges Zeichen im Runtimepfad.");
        var command = new StringBuilder(string.Join(" ", arguments.Select(value => "\"" + value + "\"")));
        var startup = new Native.StartupInfoEx
        {
            Startup = new Native.StartupInfo
            {
                Size = Marshal.SizeOf<Native.StartupInfoEx>(),
                Flags = 0x100,
                StandardOutput = _pipe.ClientSafePipeHandle.DangerousGetHandle(),
                StandardError = _pipe.ClientSafePipeHandle.DangerousGetHandle(),
                StandardInput = IntPtr.Zero
            }
        };
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var environment = new[]
        {
            "CUDA_CACHE_DISABLE=1",
            $"PATH={Path.GetDirectoryName(executable)};{Path.Combine(windows, "System32")};{windows}",
            $"SystemRoot={windows}",
            $"WINDIR={windows}"
        };
        var block = string.Join('\0', environment) + "\0\0";
        var environmentPointer = Marshal.StringToHGlobalUni(block);
        var jobHandle = Marshal.AllocHGlobal(IntPtr.Size);
        var pipeHandle = Marshal.AllocHGlobal(IntPtr.Size);
        Marshal.WriteIntPtr(jobHandle, _job.DangerousGetHandle());
        Marshal.WriteIntPtr(pipeHandle, _pipe.ClientSafePipeHandle.DangerousGetHandle());
        nuint attributeSize = 0;
        Native.InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref attributeSize);
        var attributes = Marshal.AllocHGlobal(checked((int)attributeSize));
        var initialized = false;
        Native.ProcessInformation info;
        try
        {
            if (!Native.InitializeProcThreadAttributeList(attributes, 2, 0, ref attributeSize))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            initialized = true;
            if (!Native.UpdateProcThreadAttribute(attributes, 0, (IntPtr)0x0002000D, jobHandle,
                    (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero) ||
                !Native.UpdateProcThreadAttribute(attributes, 0, (IntPtr)0x00020002, pipeHandle,
                    (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            startup.AttributeList = attributes;
            if (!Native.CreateProcess(executable, command, IntPtr.Zero, IntPtr.Zero, true,
                0x00000004 | 0x08000000 | 0x00000400 | 0x00080000, environmentPointer,
                Path.GetDirectoryName(executable)!, ref startup, out info))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            if (initialized) Native.DeleteProcThreadAttributeList(attributes);
            Marshal.FreeHGlobal(attributes);
            Marshal.FreeHGlobal(pipeHandle);
            Marshal.FreeHGlobal(jobHandle);
            Marshal.FreeHGlobal(environmentPointer);
        }
        try
        {
            _process = Process.GetProcessById((int)info.ProcessId);
            LastProcessId = _process.Id;
            _pipe.DisposeLocalCopyOfClientHandle();
            _logTask = CaptureLogAsync(_pipe);
            if (Native.ResumeThread(info.Thread) == uint.MaxValue)
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        catch
        {
            Native.TerminateProcess(info.Process, 1);
            throw;
        }
        finally
        {
            Native.CloseHandle(info.Thread);
            Native.CloseHandle(info.Process);
        }
    }

    private async Task CaptureLogAsync(Stream pipe)
    {
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            lock (_log)
            {
                _log.Append(buffer, 0, read);
                if (_log.Length > 65536) _log.Remove(0, _log.Length - 65536);
            }
        }
    }

    private async Task WaitForReadinessAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var process = _process ?? throw new InvalidOperationException("Nemotron-Prozess fehlt.");
                if (process.HasExited) throw new InvalidOperationException($"Nemotron beendete sich mit Exitcode {process.ExitCode}.");
                var listeners = Listeners();
                if (listeners.Length != 0)
                {
                    if (listeners.Any(item => !IPAddress.IsLoopback(item.Address)) || !OwnsListener())
                        throw new InvalidOperationException("Der Nemotron-Listener gehört nicht zum gestarteten Prozess.");
                    try
                    {
                        using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                        requestTimeout.CancelAfter(TimeSpan.FromSeconds(3));
                        using var health = await _client.GetAsync(new Uri(Endpoint, "/health"), requestTimeout.Token).ConfigureAwait(false);
                        if (health.StatusCode == HttpStatusCode.OK)
                        {
                            using var models = await _client.GetAsync(new Uri(Endpoint, "/v1/models"), requestTimeout.Token).ConfigureAwait(false);
                            models.EnsureSuccessStatusCode();
                            using var json = JsonDocument.Parse(await models.Content.ReadAsStringAsync(requestTimeout.Token).ConfigureAwait(false));
                            if (!json.RootElement.GetProperty("data").EnumerateArray().Any(item =>
                                item.GetProperty("id").GetString() == AetherV2ProductSemanticCheck.QualifiedModelId))
                                throw new InvalidDataException("Der Server meldet nicht den qualifizierten Kandidaten.");
                            using var props = await _client.GetAsync(new Uri(Endpoint, "/props"), requestTimeout.Token).ConfigureAwait(false);
                            props.EnsureSuccessStatusCode();
                            using var properties = JsonDocument.Parse(await props.Content.ReadAsStringAsync(requestTimeout.Token).ConfigureAwait(false));
                            var template = (await File.ReadAllTextAsync(Path.Combine(_payload, "chat-template.jinja"), requestTimeout.Token)
                                .ConfigureAwait(false)).Replace("\r\n", "\n", StringComparison.Ordinal);
                            if (template.EndsWith('\n')) template = template[..^1];
                            if (properties.RootElement.GetProperty("chat_template").GetString() != template)
                                throw new InvalidDataException("Der geladene Chat-Template stimmt nicht mit dem qualifizierten Template überein.");
                            if (!OwnsListener()) throw new InvalidOperationException("Listenerownership ging bei Readiness verloren.");
                            return;
                        }
                    }
                    catch (HttpRequestException) when (!process.HasExited) { }
                    catch (OperationCanceledException) when (!deadline.IsCancellationRequested && !process.HasExited) { }
                }
                await Task.Delay(250, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new FabricRuntimeTimeoutException("ModelLoad"); }
    }

    internal bool OwnsListener()
    {
        try
        {
            return _process is { HasExited: false } process &&
                Listeners() is { Length: > 0 } listeners && listeners.All(item => IPAddress.IsLoopback(item.Address)) &&
                LocalOllamaRuntime.IsListenerOwnedBy(Port, process.Id);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Trace.TraceError("Nemotron Listenerownership: {0}", ex);
            return false;
        }
    }

    private static IPEndPoint[] Listeners() =>
        IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Where(item => item.Port == Port).ToArray();

    internal async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            SetState(NemotronRuntimeState.Stopping);
            try { await CleanupAsync().ConfigureAwait(false); Error = null; SetState(NemotronRuntimeState.Stopped); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception or TimeoutException)
            { Error = ex.Message; SetState(NemotronRuntimeState.Error); Trace.TraceError("Nemotron Cleanup: {0}", ex); throw; }
        }
        finally { _gate.Release(); }
    }

    private async Task CleanupAsync()
    {
        var started = _process is not null;
        _job?.Dispose();
        _job = null;
        if (_process is not null)
        {
            await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            LastExitCode = _process.ExitCode;
            _process.Dispose();
            _process = null;
        }
        if (_logTask is not null) await _logTask.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        _logTask = null;
        _pipe?.Dispose();
        _pipe = null;
        foreach (var lease in _leases) lease.Dispose();
        _leases.Clear();
        foreach (var lease in _directoryLeases) lease.Dispose();
        _directoryLeases.Clear();
        ListenerRemoved = started ? Listeners().Length == 0 : null;
        if (ListenerRemoved == false)
            throw new InvalidOperationException($"Port {Port} ist nach Cleanup nicht frei.");
    }

    private void SetState(NemotronRuntimeState state)
    {
        State = state;
        Changed?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        try { await StopAsync().ConfigureAwait(false); }
        finally { _disposed = true; _client.Dispose(); _gate.Dispose(); }
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct StartupInfo
        {
            internal int Size;
            internal string? Reserved, Desktop, Title;
            internal uint X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
            internal ushort ShowWindow, Reserved2;
            internal IntPtr ReservedPointer, StandardInput, StandardOutput, StandardError;
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct StartupInfoEx { internal StartupInfo Startup; internal IntPtr AttributeList; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct ProcessInformation { internal IntPtr Process, Thread; internal uint ProcessId, ThreadId; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct FileInformation
        {
            internal uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
                VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct BasicLimitInformation
        {
            internal long ProcessTime, JobTime;
            internal uint LimitFlags;
            internal UIntPtr MinimumWorkingSet, MaximumWorkingSet;
            internal uint ActiveProcessLimit;
            internal UIntPtr Affinity;
            internal uint PriorityClass, SchedulingClass;
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct IoCounters { internal ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct ExtendedLimitInformation
        {
            internal BasicLimitInformation BasicLimitInformation;
            internal IoCounters Io;
            internal UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemory, PeakJobMemory;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
        internal static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
            uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass,
            ref ExtendedLimitInformation information, uint length);
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, uint flags, ref nuint size);
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute,
            IntPtr value, nuint size, IntPtr previousValue, IntPtr returnSize);
        [DllImport("kernel32.dll")]
        internal static extern void DeleteProcThreadAttributeList(IntPtr list);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateProcessW")]
        internal static extern bool CreateProcess(string application, StringBuilder command, IntPtr processAttributes,
            IntPtr threadAttributes, bool inheritHandles, uint flags, IntPtr environment, string workingDirectory,
            ref StartupInfoEx startup, out ProcessInformation process);
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern uint ResumeThread(IntPtr thread);
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool TerminateProcess(IntPtr process, uint exitCode);
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool CloseHandle(IntPtr handle);
    }
}
