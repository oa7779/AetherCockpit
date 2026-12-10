using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AetherOperations;
using AetherOperations.Intelligence;
using AetherOperations.Platform;
using SystemCockpit.Services;

internal static partial class PhiModelDecisionBenchmark
{
    private sealed record QwenLayer(string Role, string MediaType, string Digest, long Size);
    private sealed record QwenCandidate(
        string CandidateId, string ModelId, string RegistryRepository, string RegistryTag,
        string ManifestDigest, int ManifestSize, string ConfigDigest, long ConfigSize,
        ImmutableArray<QwenLayer> Layers, long PackageBytes, string Architecture,
        string ParameterClass, string Quantization, string LicenseIdentity, string StoreRootName,
        string PullMarkerName, string InventoryMarkerName, string ProviderMarkerName,
        string BenchmarkMarkerName, string ReportPrefix)
    {
        public Uri ManifestUri => new($"https://registry.ollama.ai/v2/{RegistryRepository}/manifests/{RegistryTag}");
        public QwenLayer Layer(string role) => Layers.Single(layer => layer.Role == role);
    }

    private static readonly QwenCandidate Qwen2B = new(
        "qwen35-2b", "qwen3.5:2b", "library/qwen3.5", "2b",
        "0689d44085e06d165161a8a9a1731344278cfb5aade63a3c3dbdb48ab54b130a", 1088,
        "0f7af3a2d4145d7e4dbc9dbab778ac7a6aee7104fb93570c047726b5a816781f", 175,
        [
            new("projector", "application/vnd.ollama.image.projector", "5ddf560e34046fd958b2576324f2a9b57d70f297afe6526958d60a23f3bfc20b", 671372768),
            new("model", "application/vnd.ollama.image.model", "e8bf47d40c5ba68baf8f3e503ee36710da6e8641cb0a670a508cff5b3f0cfbf7", 2012012448),
            new("template", "application/vnd.ollama.image.template", "b507b9c2f6ca642bffcd06665ea7c91f235fd32daeefdf875a0f938db05fb315", 13),
            new("license", "application/vnd.ollama.image.license", "50cbab8a892c5f2993b8c7351a99182507472def3b1374558308605d99b86b32", 11343),
            new("parameters", "application/vnd.ollama.image.params", "9371364b27a52acac9d87f88bd93c9db1174d8d6ec57f6888925cdc1788871ff", 65)
        ], 2683396812, "qwen35", "1.9B", "Q8_0", "Apache-2.0",
        "qwen35-2b-bd22e155c3834c4fa0079c017c5fa601", "qwen35-2b-pull-attempt.json",
        "qwen35-2b-inventory-attempt.json", "qwen35-2b-provider-attempt.json",
        "qwen35-2b-benchmark-attempt.json", "qwen35-2b");

    private static readonly QwenCandidate Qwen4B = new(
        "qwen35-4b", "qwen3.5:4b", "library/qwen3.5", "4b",
        "d8b0f5e9760cd1682034f292d7ef72ec46f432149be0df7574bf2d6e92e38c04", 1088,
        "788a4d94bc3f431ac0cd067005be4b838a09330427962952420b05d10ecf84db", 177,
        [
            new("projector", "application/vnd.ollama.image.projector", "e56a899b1540860385465756dd308c84417410b94dbc1c380adffd20a921ca60", 675569120),
            new("model", "application/vnd.ollama.image.model", "a9d0a3e1d8c91732a3812becd31f8d4a8ff57414903f226306069f0437e2ac50", 2648593216),
            new("template", "application/vnd.ollama.image.template", "b507b9c2f6ca642bffcd06665ea7c91f235fd32daeefdf875a0f938db05fb315", 13),
            new("license", "application/vnd.ollama.image.license", "50cbab8a892c5f2993b8c7351a99182507472def3b1374558308605d99b86b32", 11343),
            new("parameters", "application/vnd.ollama.image.params", "9371364b27a52acac9d87f88bd93c9db1174d8d6ec57f6888925cdc1788871ff", 65)
        ], 3324173934, "qwen35", "4.2B", "Q4_K_M", "Apache-2.0",
        "qwen35-4b-pinned-d8b0f5e9760cd168", "qwen35-4b-pull-attempt.json",
        "qwen35-4b-inventory-attempt.json", "qwen35-4b-provider-attempt.json",
        "qwen35-4b-benchmark-attempt.json", "qwen35-4b");

    private static QwenCandidate _qwenCandidate = Qwen2B;
    internal static void SelectQwen4B() => _qwenCandidate = Qwen4B;
    private static string Qwen35SmallId => _qwenCandidate.ModelId;
    private static string Qwen35QualifiedStoreRootName => _qwenCandidate.StoreRootName;
    private static string Qwen35SmallManifestDigest => _qwenCandidate.ManifestDigest;
    private static int Qwen35SmallManifestBytes => _qwenCandidate.ManifestSize;
    private static string Qwen35SmallConfigDigest => _qwenCandidate.ConfigDigest;
    private static long Qwen35SmallConfigBytes => _qwenCandidate.ConfigSize;
    private static long Qwen35SmallPackageBytes => _qwenCandidate.PackageBytes;
    private static string Qwen35SmallTemplateDigest => _qwenCandidate.Layer("template").Digest;
    private static string Qwen35SmallLicenseDigest => _qwenCandidate.Layer("license").Digest;
    private static string Qwen35SmallParamsDigest => _qwenCandidate.Layer("parameters").Digest;
    private const string Qwen35ManifestListMediaType = "application/vnd.ollama.manifest.list.v2+json";
    private const string Qwen35ModelManifestMediaType =
        "application/vnd.docker.distribution.manifest.v2+json";
    private const string Qwen35OllamaVersion = "0.40.15";
    private static string Qwen35PullAttemptFileName => _qwenCandidate.PullMarkerName;
    private static string Qwen35InventoryAttemptFileName => _qwenCandidate.InventoryMarkerName;
    private static string Qwen35ProviderAttemptFileName => _qwenCandidate.ProviderMarkerName;
    private static string Qwen35BenchmarkAttemptFileName => _qwenCandidate.BenchmarkMarkerName;
    private static readonly TimeSpan Qwen35ColdLoadBudget = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan Qwen35RunnerSampleInterval = TimeSpan.FromSeconds(1);
    private const int Qwen35RunnerSampleCapacity = 256;
    private static Uri Qwen35SmallManifestUri => _qwenCandidate.ManifestUri;
    private static ImmutableArray<(string Digest, long Size, string MediaType)> Qwen35SmallLayers =>
        _qwenCandidate.Layers.Select(layer => (layer.Digest, layer.Size, layer.MediaType)).ToImmutableArray();
    private static readonly HttpClient Qwen35RegistryClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(10)
    }) { Timeout = TimeSpan.FromSeconds(30) };
    private static readonly HttpClient Qwen35LocalClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(5)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private sealed class QwenSchedulerFixture(bool sendMilestone, TimeSpan delay) : IAetherInferenceProvider
    {
        public FabricProviderInfo Info { get; } =
            new(1, "qwen-scheduler-fixture", FabricProviderKind.Mock, FabricStatus.Ready, "Synthetic");

        public async Task<FabricResponse> InferAsync(FabricModel model, FabricRequest request,
            CancellationToken token)
        {
            if (sendMilestone)
                request.ObserveInferenceMilestone?.Invoke(FabricInferenceMilestone.RequestSent, DateTimeOffset.UtcNow);
            await Task.Delay(delay, token).ConfigureAwait(false);
            return new(model.Id, "{}", null, null, null, null, null);
        }
    }

    public static async Task<int> RunQwenGoldenSchedulerContractsAsync()
    {
        var assertions = 0;
        void Check(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new InvalidOperationException(message);
        }

        var now = DateTimeOffset.UtcNow;
        var hardware = new FabricHardware(now, 64L << 30, 48L << 30, "Synthetic", 8,
            null, null, null, null, null, null, 0, "", "", "", "", "");
        var governor = new AetherResourceGovernor(() => hardware);
        var model = AetherModelRegistry.Fallback;
        const string prompt = "Synthetische Schedulerprüfung";
        var request = new FabricRequest(1, Guid.NewGuid(), "inventory-review", "de", prompt,
            AetherPromptRegistry.HashFor("inventory-review", prompt), model.Id, 1, 1, 1,
            DataClassification.Normal);

        async Task<bool> IsCancelledAsync(AetherInferenceScheduler scheduler,
            IAetherInferenceProvider provider, CancellationToken token)
        {
            try
            {
                await scheduler.RunAsync(model, provider, request, FabricMode.LocalOnly, token);
                return false;
            }
            catch (OperationCanceledException) { return true; }
        }

        using (var normal = new AetherInferenceScheduler(governor, new AetherModelTelemetry(), 1))
            Check(await IsCancelledAsync(normal,
                    new QwenSchedulerFixture(true, TimeSpan.FromMilliseconds(1300)), CancellationToken.None),
                "The normal scheduler deadline changed.");

        var milestones = new List<FabricInferenceMilestone>();
        using (var acceptance = new AetherInferenceScheduler(governor, new AetherModelTelemetry(), 1, true))
        {
            var response = await acceptance.RunAsync(model,
                new QwenSchedulerFixture(true, TimeSpan.FromMilliseconds(1300)),
                request with { ObserveInferenceMilestone = (milestone, _) => milestones.Add(milestone) },
                FabricMode.LocalOnly, CancellationToken.None);
            Check(response.ModelId == model.Id && milestones.SequenceEqual([FabricInferenceMilestone.RequestSent]),
                "The acceptance scheduler did not hand off the deadline at the request milestone.");
            Check(await IsCancelledAsync(acceptance,
                    new QwenSchedulerFixture(false, TimeSpan.FromMilliseconds(1300)), CancellationToken.None),
                "The scheduler deadline did not cover the pre-request phase.");
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            Check(await IsCancelledAsync(acceptance,
                    new QwenSchedulerFixture(true, TimeSpan.FromSeconds(2)), cancel.Token),
                "Caller cancellation was not propagated after the deadline handoff.");
        }
        var observedDeadlines = new System.Collections.Concurrent.ConcurrentQueue<FabricDeadlineObservation>();
        using (var shorter = new AetherInferenceScheduler(governor, new AetherModelTelemetry(), 1,
            true, TimeSpan.FromMilliseconds(100), observedDeadlines.Enqueue))
        {
            Check(await IsCancelledAsync(shorter,
                    new QwenSchedulerFixture(false, TimeSpan.FromSeconds(2)), CancellationToken.None),
                "The shorter scheduler deadline did not cancel preflight.");
            var observed = observedDeadlines.ToArray();
            Check(observed is [
                { Source: "Scheduler", Phase: "Preflight", CancelledAt: null },
                { Source: "Scheduler", Phase: "Preflight", CancelledAt: not null,
                    OuterCancellationRequested: false }
                ] && observed[0].StartedAt == observed[1].StartedAt &&
                observed[0].DeadlineAt == observed[1].DeadlineAt,
                "The shorter scheduler deadline was not explicitly observed.");
        }
        return assertions;
    }

    public static async Task<int> RunQwenGoldenPreflightReportContractsAsync()
    {
        var assertions = 0;
        void Check(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new InvalidOperationException(message);
        }

        var directory = Path.Combine(Path.GetTempPath(), "AetherQwenGoldenPreflight-" +
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var reportPath = Path.Combine(directory, "report.json");
            var oldError = Console.Error;
            using var error = new StringWriter();
            int exit;
            try
            {
                Console.SetError(error);
                exit = await RunQwen35SmallTierBenchmarkAsync(reportPath,
                    Path.Combine(directory, "missing-baseline.json"));
            }
            finally { Console.SetError(oldError); }
            Check(exit == 1 && error.ToString().Contains("PreflightBlocked", StringComparison.Ordinal) &&
                error.ToString().Contains("Phi-Baselinebericht", StringComparison.Ordinal) &&
                !File.Exists(reportPath) && Directory.GetFileSystemEntries(directory).Length == 0,
                "A blocked benchmark preflight created artifacts or was not classified.");

            var states = new[]
            {
                (Completed: 0, Started: false, Failed: false, Expected: "Starting"),
                (Completed: 0, Started: true, Failed: false, Expected: "Running"),
                (Completed: 0, Started: true, Failed: true, Expected: "BenchmarkTechnicallyBlocked"),
                (Completed: 1, Started: true, Failed: true, Expected: "FailedAfterCases"),
                (Completed: 18, Started: true, Failed: false, Expected: "Completed")
            };
            foreach (var state in states)
                Check(Qwen35BenchmarkStatus(state.Completed, 18, state.Started, state.Failed) == state.Expected,
                    "The benchmark lifecycle status does not distinguish technical failures and completed cases.");

            WriteJsonAtomically(reportPath, new { completedCases = 1, status = "Running" });
            WriteJsonAtomically(reportPath, new { completedCases = 2, status = "Running" });
            using var report = JsonDocument.Parse(File.ReadAllBytes(reportPath));
            Check(report.RootElement.GetProperty("completedCases").GetInt32() == 2 &&
                Directory.GetFiles(directory).Length == 1,
                "The atomic progress report was not replaced cleanly.");
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        return assertions;
    }

    private sealed record Qwen35StoreVerification(
        string ManifestPath,
        string ManifestSha256,
        long VerifiedBlobBytes,
        int VerifiedBlobCount,
        string Template,
        string Parameters,
        string LicenseSha256,
        bool ApacheLicenseFound);

    private sealed record QwenStoreFileSnapshot(
        string RelativePath, FileAttributes Attributes, long Length, DateTime CreationTimeUtc,
        DateTime LastWriteTimeUtc, string Sha256);

    private sealed record QwenStoreDirectorySnapshot(
        string RelativePath, FileAttributes Attributes, DateTime CreationTimeUtc,
        DateTime LastWriteTimeUtc);

    private sealed record QwenStoreSnapshot(
        QwenStoreDirectorySnapshot[] Directories, QwenStoreFileSnapshot[] Files,
        FileAttributes OwnershipAttributes, long OwnershipLength, DateTime OwnershipCreationTimeUtc,
        DateTime OwnershipLastWriteTimeUtc, string OwnershipSha256,
        int FileCount, int DirectoryCount, long TotalBytes, string SnapshotSha256);
    private sealed record QwenStoreIntegrity(
        bool ImmutablePayloadUnchanged, bool RuntimeMetadataAccepted, bool Accepted,
        QwenStoreFileSnapshot[] RuntimeMetadataBefore, QwenStoreFileSnapshot[] RuntimeMetadataAfter,
        string? Failure);
    private sealed record Qwen35AcceptancePredicate(
        string Name, object Expected, object? Actual, bool? Passed, string? FailureReason);
    private sealed record Qwen35ResponseEvidence(
        bool ResponseObserved,
        int? CharacterCount,
        int? Utf8ByteCount,
        string? Sha256,
        int? TrimmedCharacterCount,
        int? TrimmedUtf8ByteCount,
        string? TrimmedSha256,
        string? NormalizedPreview,
        bool? ExactAnswerRecognized,
        bool? AdditionalTextDetected,
        bool? CaseInsensitiveAnswerRecognized,
        string? TrailingPunctuation,
        bool? TaggedThinkingObserved,
        int? TaggedThinkingCharacters,
        int? TaggedThinkingUtf8Bytes,
        string? TaggedThinkingSha256);
    private sealed record QwenRunnerObservation(
        DateTimeOffset CapturedAt, JsonElement? Snapshot, string? Failure);

    private sealed record QwenTimeoutRunnerSnapshot(
        DateTimeOffset CapturedAt, string? TimeoutPhase, int? RunnerPid, int? ParentPid,
        int? RunnerPort, bool? RunnerAlive, bool? RunnerListening, double? CpuSeconds,
        long? WorkingSetBytes, long? CommitBytes, DateTimeOffset? StartTimeUtc,
        DateTimeOffset? RunnerSampledAt, int? ExitCode, int RuntimePid, bool? RuntimeAlive,
        int RuntimePort, long? GpuMemoryBytes, double? GpuUtilizationPercent,
        long? FreePhysicalMemoryBytes);

    private sealed record QwenRunnerComparison(
        DateTimeOffset? PreviousSnapshotAt, DateTimeOffset? TimeoutSnapshotAt,
        double? ObservationDurationMilliseconds, double? CpuSecondsDelta,
        long? WorkingSetBytesDelta, long? CommitBytesDelta, long? GpuMemoryDelta,
        double? GpuUtilizationDelta, bool? PortStateChanged, bool? RunnerAliveChanged,
        string RunnerState);

    [StructLayout(LayoutKind.Sequential)]
    private struct QwenMemoryStatus
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile,
            TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref QwenMemoryStatus status);

    private static (QwenTimeoutRunnerSnapshot Snapshot, string? Failure) CaptureQwenImmediateTimeoutSnapshot(
        QwenTimeoutRunnerSnapshot? previous, string phase, int runtimePid, int runtimePort)
    {
        var failures = new List<string>();
        bool? runtimeAlive = null;
        bool? runnerAlive = null;
        bool? runnerListening = null;
        double? cpu = null;
        long? working = null, commit = null, freeMemory = null;
        DateTimeOffset? startTime = null, runnerSampledAt = null;
        int? exitCode = null;
        try
        {
            using var runtime = Process.GetProcessById(runtimePid);
            runtimeAlive = !runtime.HasExited;
        }
        catch (ArgumentException) { runtimeAlive = false; }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        { failures.Add("Runtime:" + DescribeFailure(ex)); }
        if (previous?.RunnerPid is { } runnerPid && previous.StartTimeUtc is { } expectedStart)
        {
            try
            {
                using var runner = Process.GetProcessById(runnerPid);
                runnerSampledAt = DateTimeOffset.UtcNow;
                startTime = runner.StartTime.ToUniversalTime();
                if (startTime != expectedStart)
                {
                    runnerAlive = false;
                    failures.Add("RunnerPidReused");
                }
                else
                {
                    runnerAlive = !runner.HasExited;
                    if (runnerAlive == true)
                    {
                        cpu = runner.TotalProcessorTime.TotalSeconds;
                        working = runner.WorkingSet64;
                        commit = runner.PrivateMemorySize64;
                        if (previous.RunnerPort is { } port)
                            runnerListening = LocalOllamaRuntime.IsListenerOwnedBy(port, runnerPid);
                    }
                    else
                        exitCode = runner.ExitCode;
                }
            }
            catch (ArgumentException) { runnerAlive = false; }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
            { failures.Add("Runner:" + DescribeFailure(ex)); }
        }
        else
            failures.Add("RunnerIdentityUnavailable");
        var memory = new QwenMemoryStatus { Length = (uint)Marshal.SizeOf<QwenMemoryStatus>() };
        if (GlobalMemoryStatusEx(ref memory))
        {
            if (memory.AvailablePhysical <= long.MaxValue)
                freeMemory = (long)memory.AvailablePhysical;
            else
                failures.Add("PhysicalMemory:ValueOverflow");
        }
        else
            failures.Add("PhysicalMemory:Win32Error:" + Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture));
        var result = new QwenTimeoutRunnerSnapshot(DateTimeOffset.UtcNow, phase, previous?.RunnerPid,
            previous?.ParentPid, previous?.RunnerPort, runnerAlive, runnerListening, cpu, working, commit,
            startTime, runnerSampledAt, exitCode, runtimePid, runtimeAlive, runtimePort, null, null, freeMemory);
        return (result, failures.Count == 0 ? null : string.Join("; ", failures));
    }

    private static QwenTimeoutRunnerSnapshot? ReadQwenTimeoutSnapshot(JsonElement? data,
        string? phase, int runtimePid, int runtimePort, QwenTimeoutRunnerSnapshot? previous = null)
    {
        if (data is not { ValueKind: JsonValueKind.Object } snapshot ||
            !snapshot.TryGetProperty("capturedAt", out var captured) ||
            captured.ValueKind != JsonValueKind.String ||
            !captured.TryGetDateTimeOffset(out var capturedAt) ||
            !snapshot.TryGetProperty("runnerProcesses", out var runners) ||
            runners.ValueKind != JsonValueKind.Array)
            return null;
        var candidates = runners.EnumerateArray().ToArray();
        if (candidates.Length > 1) return null;
        var runner = candidates.Length == 1 ? candidates[0] : default;
        static int? Int32(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var item) &&
            item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var value) ? value : null;
        static long? Int64(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var item) &&
            item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out var value) ? value : null;
        static double? Number(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var item) &&
            item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out var value) &&
            double.IsFinite(value) ? value : null;
        static DateTimeOffset? Time(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var item) &&
            item.ValueKind == JsonValueKind.String && item.TryGetDateTimeOffset(out var value) ? value : null;
        var runnerPid = Int32(runner, "ProcessId");
        bool? alive = runner.ValueKind == JsonValueKind.Object
            ? runner.TryGetProperty("ProcessObserved", out var observed) &&
                observed.ValueKind == JsonValueKind.True ? true : null
            : previous?.RunnerPid is not null ? false : null;
        var port = Int32(runner, "RunnerPort");
        bool? listening = null;
        if (runnerPid is not null && port is not null &&
            snapshot.TryGetProperty("listeners", out var listeners) &&
            listeners.ValueKind == JsonValueKind.Array)
            listening = HasRunnerListener(snapshot, port);
        else if (alive == false && previous?.RunnerListening == true &&
            snapshot.TryGetProperty("listeners", out var missingListeners) &&
            missingListeners.ValueKind == JsonValueKind.Array)
            listening = false;
        bool? runtimeAlive = snapshot.TryGetProperty("serverRunning", out var server) &&
            server.ValueKind is JsonValueKind.True or JsonValueKind.False ? server.GetBoolean() : null;
        long? gpuMemory = null;
        if (runnerPid is { } id && snapshot.TryGetProperty("runtimeGpuProcesses", out var gpuProcesses) &&
            gpuProcesses.ValueKind == JsonValueKind.Array)
        {
            long total = 0;
            var found = false;
            foreach (var item in gpuProcesses.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) continue;
                var match = Regex.Match(item.GetString() ?? "", @"^\s*(\d+)\s*,\s*(\d+)\s*MiB\s*$");
                if (match.Success && int.TryParse(match.Groups[1].Value, out var gpuPid) && gpuPid == id &&
                    long.TryParse(match.Groups[2].Value, out var mib) && mib <= (long.MaxValue - total) / 1048576)
                {
                    total += mib * 1048576;
                    found = true;
                }
            }
            if (found) gpuMemory = total;
        }
        double? gpuUtilization = null;
        if (snapshot.TryGetProperty("gpu", out var gpu) && gpu.ValueKind == JsonValueKind.Array &&
            gpu.GetArrayLength() == 1 && gpu[0].ValueKind == JsonValueKind.String)
        {
            var fields = gpu[0].GetString()!.Split(',');
            if (fields.Length == 5 && double.TryParse(fields[4].Trim().TrimEnd('%').Trim(),
                    NumberStyles.Float, CultureInfo.InvariantCulture, out var utilization) &&
                utilization is >= 0 and <= 100)
                gpuUtilization = utilization;
        }
        return new(capturedAt, phase, runnerPid, Int32(runner, "ParentProcessId"), port,
            alive, listening, Number(runner, "CpuSeconds"), Int64(runner, "WorkingSetBytes"),
            Int64(runner, "CommitBytes"), Time(runner, "StartTimeUtc"), Time(runner, "SampledAt"),
            Int32(runner, "ExitCode"), runtimePid, runtimeAlive, runtimePort, gpuMemory,
            gpuUtilization, Int64(snapshot, "freePhysicalMemoryBytes"));
    }

    private static QwenRunnerComparison CompareQwenRunnerSnapshots(
        QwenTimeoutRunnerSnapshot? previous, QwenTimeoutRunnerSnapshot? current,
        DateTimeOffset? timeoutAt)
    {
        var sameRunner = previous?.RunnerPid is { } pid && current?.RunnerPid == pid &&
            previous.StartTimeUtc is { } start && current.StartTimeUtc == start;
        var duration = sameRunner && previous?.RunnerSampledAt is { } before &&
            current?.RunnerSampledAt is { } after && after > before
                ? (after - before).TotalMilliseconds : (double?)null;
        var cpu = duration is not null && previous?.CpuSeconds is { } pc && current?.CpuSeconds is { } cc
            ? cc - pc : (double?)null;
        var working = duration is not null && previous?.WorkingSetBytes is { } pw && current?.WorkingSetBytes is { } cw
            ? cw - pw : (long?)null;
        var commit = duration is not null && previous?.CommitBytes is { } pm && current?.CommitBytes is { } cm
            ? cm - pm : (long?)null;
        var gpu = duration is not null && previous?.GpuMemoryBytes is { } pg && current?.GpuMemoryBytes is { } cg
            ? cg - pg : (long?)null;
        var utilization = duration is not null && previous?.GpuUtilizationPercent is { } pu &&
            current?.GpuUtilizationPercent is { } cu ? cu - pu : (double?)null;
        bool? portChanged = previous?.RunnerListening is { } pl && current?.RunnerListening is { } cl
            ? pl != cl || previous.RunnerPort != current.RunnerPort : null;
        bool? aliveChanged = previous?.RunnerAlive is { } pa && current?.RunnerAlive is { } ca
            ? pa != ca : null;
        var state = "RunnerStateInsufficientlyObserved";
        if (previous?.RunnerAlive == true && previous.RunnerListening == true && current is not null &&
            timeoutAt is { } timeout && current.CapturedAt <= timeout &&
            (current.RunnerAlive == false || current.RunnerListening == false ||
                current.RunnerPid is { } currentPid && currentPid != previous.RunnerPid))
            state = "RunnerLost";
        else if (sameRunner && previous?.RunnerAlive == true && current?.RunnerAlive == true &&
            previous.RunnerListening == true && current.RunnerListening == true &&
            duration >= 2000 && (cpu is null || cpu >= 0))
        {
            if (cpu > 0 || working > 0 || commit > 0 || gpu > 0)
                state = "RunnerProgressObserved";
            else if (cpu == 0 && working == 0 && commit == 0 && gpu == 0 &&
                previous.GpuUtilizationPercent == 0 && current.GpuUtilizationPercent == 0)
                state = "RunnerProgressStalled";
        }
        return new(previous?.CapturedAt, current?.CapturedAt, duration, cpu, working, commit,
            gpu, utilization, portChanged, aliveChanged, state);
    }

    public static int RunQwenTimeoutRunnerContracts()
    {
        var assertions = 0;
        void Check(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new InvalidOperationException(message);
        }
        var start = DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture);
        var previous = new QwenTimeoutRunnerSnapshot(start, null, 123, 42, 32100, true, true,
            1, 200, 300, start.AddMinutes(-1), start, null, 42, true, 11435, 100, 0, 1000);
        var current = previous with
        {
            CapturedAt = start.AddSeconds(4), RunnerSampledAt = start.AddSeconds(4),
            TimeoutPhase = "FirstTokenAfterReady", CpuSeconds = 1.5
        };
        var progress = CompareQwenRunnerSnapshots(previous, current, current.CapturedAt);
        Check(progress.RunnerState == "RunnerProgressObserved" && progress.CpuSecondsDelta == 0.5 &&
            progress.ObservationDurationMilliseconds == 4000 && progress.WorkingSetBytesDelta == 0 &&
            progress.CommitBytesDelta == 0 && progress.GpuMemoryDelta == 0 &&
            progress.PortStateChanged == false && progress.RunnerAliveChanged == false,
            "Runner progress or its measured deltas were not preserved.");
        var stalled = CompareQwenRunnerSnapshots(previous, current with { CpuSeconds = 1 }, current.CapturedAt);
        Check(stalled.RunnerState == "RunnerProgressStalled",
            "A sufficiently long unchanged runner observation was not classified as stalled.");
        var lost = CompareQwenRunnerSnapshots(previous, current with
        {
            RunnerPid = null, RunnerAlive = false, RunnerListening = false, RunnerSampledAt = null
        }, current.CapturedAt);
        Check(lost.RunnerState == "RunnerLost" && lost.RunnerAliveChanged == true &&
            lost.PortStateChanged == true && lost.CpuSecondsDelta is null,
            "An observed runner loss was not distinguished from comparable counters.");
        Check(CompareQwenRunnerSnapshots(previous, null, current.CapturedAt).RunnerState ==
            "RunnerStateInsufficientlyObserved" &&
            CompareQwenRunnerSnapshots(previous, current with { CpuSeconds = null }, current.CapturedAt).RunnerState ==
            "RunnerStateInsufficientlyObserved" &&
            CompareQwenRunnerSnapshots(previous, current with
            {
                RunnerSampledAt = start.AddMilliseconds(500), CpuSeconds = 1
            }, current.CapturedAt).RunnerState == "RunnerStateInsufficientlyObserved",
            "Missing metrics or too short an observation produced a definite runner state.");
        Check(CompareQwenRunnerSnapshots(previous, current with
        {
            RunnerPid = null, RunnerAlive = false, RunnerListening = false
        }, start.AddSeconds(3)).RunnerState == "RunnerStateInsufficientlyObserved" &&
            CompareQwenRunnerSnapshots(previous, current with { StartTimeUtc = start }, current.CapturedAt)
                .RunnerState == "RunnerStateInsufficientlyObserved",
            "A post-timeout loss or reused PID was treated as evidence of pre-timeout loss.");
        var raw = JsonSerializer.SerializeToElement(new
        {
            capturedAt = current.CapturedAt,
            serverRunning = true,
            runnerProcesses = new[] { new { ProcessId = 123, ParentProcessId = 42, RunnerPort = 32100,
                ProcessObserved = true, CpuSeconds = 1.5, WorkingSetBytes = 200L, CommitBytes = 300L,
                StartTimeUtc = previous.StartTimeUtc, SampledAt = current.RunnerSampledAt, ExitCode = (int?)null } },
            listeners = new[] { new { LocalPort = 32100, State = "Listen", OwningProcess = 123 } },
            runtimeGpuProcesses = new[] { "123, 64 MiB" },
            gpu = new[] { "GPU, driver, 1024 MiB, 960 MiB, 5 %" },
            freePhysicalMemoryBytes = 1000L
        });
        var parsed = ReadQwenTimeoutSnapshot(raw, "FirstTokenAfterReady", 42, 11435);
        Check(parsed is { RunnerPid: 123, ParentPid: 42, RunnerListening: true, RunnerAlive: true,
                GpuMemoryBytes: 67108864, GpuUtilizationPercent: 5, FreePhysicalMemoryBytes: 1000,
                RuntimeAlive: true, TimeoutPhase: "FirstTokenAfterReady" },
            "Runner, listener, memory, or GPU snapshot values were not parsed correctly.");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var self = Process.GetCurrentProcess();
        var localPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        var actualPrevious = previous with
        {
            RunnerPid = self.Id, RunnerPort = localPort, StartTimeUtc = self.StartTime.ToUniversalTime()
        };
        var immediate = CaptureQwenImmediateTimeoutSnapshot(actualPrevious, "ColdLoad",
            self.Id, localPort);
        Check(immediate.Failure is null && immediate.Snapshot is
            { RunnerAlive: true, RunnerListening: true, RuntimeAlive: true, CpuSeconds: not null,
                WorkingSetBytes: > 0, CommitBytes: > 0, FreePhysicalMemoryBytes: > 0,
                RunnerSampledAt: not null, TimeoutPhase: "ColdLoad" },
            "The immediate process snapshot did not measure the owned synthetic process and listener.");
        var fullCapture = CaptureRuntimeProcessSnapshotAsync(self.Id, localPort, null)
            .GetAwaiter().GetResult();
        Check(fullCapture.Failure is null && fullCapture.Snapshot is { } full &&
            full.TryGetProperty("capturedAt", out var capturedAt) &&
            capturedAt.ValueKind == JsonValueKind.String && capturedAt.TryGetDateTimeOffset(out _) &&
            full.TryGetProperty("serverRunning", out var server) && server.GetBoolean() &&
            full.TryGetProperty("listeners", out var listeners) && listeners.ValueKind == JsonValueKind.Array,
            "The Windows comparison snapshot did not preserve parseable capture and listener evidence: " +
            fullCapture.Failure);
        return assertions;
    }

    private sealed record Qwen35BenchmarkCase(
        string CaseId,
        CaseResult Result,
        ProviderSmokeResources? ResourcesBefore,
        ProviderSmokeResources? ResourcesAfter,
        JsonElement? RunnerSnapshotAfter)
    {
        public DateTimeOffset? CaseStartedAt { get; init; }
    }

    private sealed record Qwen35BenchmarkCaseState(string CaseId, string Intent, string Status);
    private sealed record Qwen35TimeoutDiagnostic(
        string? TimeoutPhase, double? TimeoutBudgetMilliseconds, DateTimeOffset? TimeoutStartedAt,
        DateTimeOffset? TimeoutDeadlineAt, DateTimeOffset? TimeoutAt, string? CancellationSource,
        DateTimeOffset? SchedulerDeadlineAt, DateTimeOffset? ProviderDeadlineAt,
        DateTimeOffset? HttpClientDeadlineAt, string HttpClientTimeout,
        bool? OuterCancellationRequested, bool? ProviderCancellationRequested);
    private sealed record Qwen35BenchmarkRequest(
        int Number, string CaseId, string Stage, DateTimeOffset SentAt, bool Think)
    {
        public int? HttpStatus { get; init; }
        public DateTimeOffset? ModelReadyAt { get; init; }
        public DateTimeOffset? ResponseHeadersAt { get; init; }
        public DateTimeOffset? ResponseBodyOpenedAt { get; init; }
        public DateTimeOffset? FirstStreamChunkAt { get; init; }
        public DateTimeOffset? FirstThinkingAt { get; init; }
        public DateTimeOffset? FirstVisibleResponseAt { get; init; }
        public DateTimeOffset? FinalChunkAt { get; init; }
        public DateTimeOffset? StreamCompletedAt { get; init; }
        public ImmutableArray<FabricDeadlineObservation> ProviderDeadlines { get; init; } = [];
        public int ObservedChunks { get; init; }
        public int VisibleResponseChunks { get; init; }
        public int VisibleCharacters { get; init; }
        public bool ThinkingFieldObserved { get; init; }
        public int ThinkingCharacters { get; init; }
        public bool CompletionObserved { get; init; }
    }

    private sealed record Qwen35BenchmarkReport(
        int Schema,
        Guid RunId,
        DateTimeOffset StartedAt,
        DateTimeOffset? CompletedAt,
        string Status,
        string? FailureClass,
        string? Failure,
        string ModelId,
        string ModelDigest,
        string OperatingSystem,
        int ProcessorCount,
        string Quantization,
        string OllamaVersion,
        string? RuntimeExecutablePath,
        int? RuntimeProcessId,
        string PreviousPhiBaseline,
        string PhiBaselineModelId,
        string PhiBaselineVariantId,
        int PhiBaselineDirectPasses,
        int PhiBaselineRepairPasses,
        int PhiBaselineFallbacks,
        string PromptStrategy,
        string GenerationSettings,
        int GoldenCaseCount,
        VariantReport? Summary,
        string[] RecurrentFailureIntents,
        ImmutableArray<Qwen35BenchmarkCase> Cases,
        ProviderSmokeResources? ResourcesBeforeBenchmark,
        bool RuntimeCleanupVerified,
        string Decision)
    {
        public string? CurrentCaseId { get; init; }
        public ImmutableArray<Qwen35BenchmarkCaseState> CaseStates { get; init; } = [];
        public bool? StoreUnchanged { get; init; }
        public QwenStoreIntegrity? StoreIntegrity { get; init; }
        public string? StoreSnapshotBeforeSha256 { get; init; }
        public string? StoreSnapshotAfterSha256 { get; init; }
        public string? ExpectedOllamaVersion { get; init; }
        public string? SelectedRuntimeExecutablePath { get; init; }
        public ImmutableArray<Qwen35BenchmarkRequest> GenerateSendAttempts { get; init; } = [];
        public DateTimeOffset? FailureObservedAt { get; init; }
        public string? FailureStage { get; init; }
        public int? FailureRunnerPort { get; init; }
        public JsonElement? FailureRunnerSnapshot { get; init; }
        public string? FailureRunnerHealth { get; init; }
        public string? FailureDiagnosticsError { get; init; }
        public object? RuntimeOutputAfterCleanup { get; init; }
        public int? RuntimeExitCodeAfterCleanup { get; init; }
        public DateTimeOffset? RuntimeStartedAt { get; init; }
        public DateTimeOffset? RuntimeListeningAt { get; init; }
        public DateTimeOffset? InventoryVerifiedAt { get; init; }
        public DateTimeOffset? CaseStartedAt { get; init; }
        public DateTimeOffset? CleanupStartedAt { get; init; }
        public DateTimeOffset? CleanupCompletedAt { get; init; }
        public ImmutableArray<FabricDeadlineObservation> SchedulerDeadlines { get; init; } = [];
        public QwenRunnerObservation? PreviousRunnerSnapshot { get; init; }
        public DateTimeOffset? FailureRunnerSnapshotStartedAt { get; init; }
        public Qwen35TimeoutDiagnostic? Timeout { get; init; }
        public QwenTimeoutRunnerSnapshot? TimeoutRunnerSnapshot { get; init; }
        public QwenTimeoutRunnerSnapshot? PostTimeoutRunnerSnapshot { get; init; }
        public string? SnapshotFailure { get; init; }
        public QwenRunnerComparison? RunnerComparison { get; init; }
        public QwenRunnerObservation? EarlierRunnerSnapshot { get; init; }
        public QwenRunnerComparison? PreTimeoutRunnerComparison { get; init; }
    }

    private static string Qwen35BenchmarkStatus(int completedCases, int totalCases,
        bool caseStarted, bool failed) =>
        failed ? completedCases == 0 ? "BenchmarkTechnicallyBlocked" : "FailedAfterCases" :
        completedCases == totalCases ? "Completed" :
        caseStarted ? "Running" : "Starting";

    private static Qwen35TimeoutDiagnostic? BuildQwenTimeoutDiagnostic(
        ImmutableArray<Qwen35BenchmarkRequest> requests,
        ImmutableArray<FabricDeadlineObservation> scheduler)
    {
        var schedulerStarted = scheduler.LastOrDefault(item => item.Phase == "Preflight" &&
            item.CancelledAt is null);
        var lastRequest = requests.LastOrDefault();
        var providerEvents = lastRequest is not null &&
            (schedulerStarted?.StartedAt is null || lastRequest.SentAt >= schedulerStarted.StartedAt)
            ? lastRequest.ProviderDeadlines : [];
        var providerFired = providerEvents.LastOrDefault(item =>
            item.Source == "Provider" && item.CancelledAt is not null);
        var outerFired = providerEvents.LastOrDefault(item =>
            item.Source == "Outer" && item.CancelledAt is not null);
        var schedulerFired = scheduler.LastOrDefault(item => item.Phase == "Preflight" &&
            item.CancelledAt is not null && item.StartedAt == schedulerStarted?.StartedAt);
        if (providerFired is null && schedulerFired is null && outerFired is null)
            return null;
        var disabled = scheduler.Any(item => item.Phase == "DisabledAfterRequest" &&
            item.StartedAt == schedulerStarted?.StartedAt);
        var providerActive = providerEvents.LastOrDefault(item =>
            item.Source == "Provider" && item.CancelledAt is null);
        FabricDeadlineObservation? winner = null;
        string? source = null;
        if (providerFired is { OuterCancellationRequested: false } && schedulerFired is null)
        {
            winner = providerFired;
            source = "Provider";
        }
        else if (schedulerFired is { OuterCancellationRequested: false } && providerFired is null)
        {
            winner = schedulerFired;
            source = "Scheduler";
        }
        else if (outerFired is not null && schedulerFired is null && providerFired is null)
        {
            winner = outerFired;
            source = "Outer";
        }
        return new(winner?.Phase, winner?.BudgetMilliseconds, winner?.StartedAt, winner?.DeadlineAt,
            winner?.CancelledAt, source, disabled ? null : schedulerStarted?.DeadlineAt,
            providerActive?.DeadlineAt, null, "Infinite",
            source == "Scheduler" ? outerFired?.OuterCancellationRequested : winner?.OuterCancellationRequested,
            providerFired is not null
                ? providerFired.ProviderCancellationRequested : outerFired?.ProviderCancellationRequested);
    }

    private static FabricModel Qwen35SmallModel()
    {
        var model = new FabricModel(Qwen35SmallId, _qwenCandidate.RegistryTag,
            "Qwen3.5-" + _qwenCandidate.RegistryTag.ToUpperInvariant(), _qwenCandidate.Quantization,
            _qwenCandidate.LicenseIdentity, Qwen35SmallManifestUri, Qwen35SmallManifestDigest,
            ["de", "en"], 8192, Qwen35SmallPackageBytes, Qwen35SmallPackageBytes,
            FabricTrust.OperatorApproved, true, true, true, "Ollama")
        {
            FallbackModelId = AetherModelRegistry.Fallback.Id
        };
        AetherModelRegistry.Validate(model);
        return model;
    }

    private static Qwen35AcceptancePredicate CreateQwen35Predicate(string name,
        object expected, object? actual, bool? passed, string? failureReason = null) =>
        new(name, expected, actual, passed,
            passed == true ? null : failureReason ?? (passed is null
                ? "The value was not observed." : "The actual value did not match the expected value."));

    private static string DecideQwen35FinalAcceptance(
        IReadOnlyCollection<Qwen35AcceptancePredicate> predicates,
        bool providerFailure, bool harnessFailure, bool storeMutated,
        bool thinkControlIgnored = false, bool thinkingConsumedOutputBudget = false,
        bool streamBlocked = false, bool visibleResponseEmpty = false,
        bool answerMismatch = false)
    {
        if (storeMutated) return "OLLAMA MUTATED REFERENCED MODEL STORE";
        if (harnessFailure) return "ACCEPTANCE HARNESS FAILED";
        if (streamBlocked) return "STREAM BLOCKED";
        if (providerFailure) return "PROVIDER FAILED";
        if (thinkControlIgnored) return "NON-THINKING CONTROL IGNORED";
        if (thinkingConsumedOutputBudget) return "THINKING CONSUMED OUTPUT BUDGET";
        if (visibleResponseEmpty) return "VISIBLE RESPONSE EMPTY";
        if (answerMismatch) return $"QWEN3.5 {_qwenCandidate.RegistryTag.ToUpperInvariant()} MINIMAL ANSWER MISMATCH";
        return predicates.All(predicate => predicate.Passed == true)
            ? $"QWEN3.5 {_qwenCandidate.RegistryTag.ToUpperInvariant()} PROVIDER PATH QUALIFIED"
            : $"QWEN3.5 {_qwenCandidate.RegistryTag.ToUpperInvariant()} MINIMAL ACCEPTANCE FAILED";
    }

    private static string? ClassifyQwen35NonThinkingFailure(
        bool thinkFalseSent, FabricInferenceStreamMetadata? stream,
        Qwen35ResponseEvidence response, int? outputTokens, string? doneReason,
        bool streamCompleted, bool streamBlocked)
    {
        if (streamBlocked) return "STREAM BLOCKED";
        var anyThinking = stream is { ThinkingCharacters: > 0 } ||
            response.TaggedThinkingObserved == true;
        if (thinkFalseSent && anyThinking)
            return "NON-THINKING CONTROL IGNORED";
        if (anyThinking && response.CharacterCount == 0 && outputTokens is >= 32 &&
            string.Equals(doneReason, "length", StringComparison.OrdinalIgnoreCase))
            return "THINKING CONSUMED OUTPUT BUDGET";
        if (streamCompleted && response.CharacterCount == 0)
            return "VISIBLE RESPONSE EMPTY";
        if (response.CharacterCount is > 0 && response.ExactAnswerRecognized != true)
            return $"QWEN3.5 {_qwenCandidate.RegistryTag.ToUpperInvariant()} MINIMAL ANSWER MISMATCH";
        return null;
    }

    private static Qwen35ResponseEvidence CaptureQwen35ResponseEvidence(string? response)
    {
        if (response is null)
            return new(false, null, null, null, null, null, null, null, null, null, null, null,
                null, null, null, null);
        var visibleResponse = new StringBuilder(response.Length);
        var taggedThinking = new StringBuilder();
        var taggedThinkingObserved = false;
        var cursor = 0;
        while (cursor < response.Length)
        {
            var open = response.IndexOf("<think>", cursor, StringComparison.Ordinal);
            var close = response.IndexOf("</think>", cursor, StringComparison.Ordinal);
            if (close >= 0 && (open < 0 || close < open))
            {
                visibleResponse.Append(response, cursor, close - cursor);
                taggedThinkingObserved = true;
                cursor = close + "</think>".Length;
                continue;
            }
            if (open < 0)
            {
                visibleResponse.Append(response, cursor, response.Length - cursor);
                break;
            }

            visibleResponse.Append(response, cursor, open - cursor);
            taggedThinkingObserved = true;
            var thinkingStart = open + "<think>".Length;
            close = response.IndexOf("</think>", thinkingStart, StringComparison.Ordinal);
            if (close < 0)
            {
                taggedThinking.Append(response, thinkingStart, response.Length - thinkingStart);
                cursor = response.Length;
                break;
            }
            taggedThinking.Append(response, thinkingStart, close - thinkingStart);
            cursor = close + "</think>".Length;
        }
        var responseText = visibleResponse.ToString();
        var thinkingText = taggedThinking.ToString();
        var responseBytes = Encoding.UTF8.GetBytes(responseText);
        var normalized = responseText.Trim();
        var normalizedBytes = Encoding.UTF8.GetBytes(normalized);
        var exact = string.Equals(normalized, "AETHER", StringComparison.Ordinal);
        var caseInsensitive = string.Equals(normalized, "AETHER", StringComparison.OrdinalIgnoreCase);
        var trailingPunctuation = normalized.Length > 0 && normalized[^1] is '.' or '!' or '?'
            ? normalized[^1].ToString()
            : null;
        var withoutOneTrailingPunctuation = trailingPunctuation is null
            ? normalized : normalized[..^1];
        var additionalText = !string.Equals(withoutOneTrailingPunctuation, "AETHER",
            StringComparison.OrdinalIgnoreCase);
        var thinkingBytes = Encoding.UTF8.GetBytes(thinkingText);
        return new(true, responseText.Length, responseBytes.Length,
            Convert.ToHexString(SHA256.HashData(responseBytes)).ToLowerInvariant(),
            normalized.Length, normalizedBytes.Length,
            Convert.ToHexString(SHA256.HashData(normalizedBytes)).ToLowerInvariant(),
            normalized.Length <= 128 ? normalized : null, exact, additionalText,
            caseInsensitive, trailingPunctuation, taggedThinkingObserved,
            thinkingText.Length, thinkingBytes.Length,
            thinkingText.Length == 0 ? null :
                Convert.ToHexString(SHA256.HashData(thinkingBytes)).ToLowerInvariant());
    }

    public static int RunQwen35FinalAcceptanceContractTests()
    {
        var assertions = 0;
        void Check(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new InvalidOperationException(message);
        }

        var exact = CaptureQwen35ResponseEvidence("AETHER");
        Check(exact.ResponseObserved && exact.CharacterCount == 6 &&
            exact.Utf8ByteCount == 6 && exact.TrimmedCharacterCount == 6 &&
            exact.TrimmedUtf8ByteCount == 6 && exact.NormalizedPreview == "AETHER" &&
            exact.ExactAnswerRecognized == true && exact.AdditionalTextDetected == false &&
            exact.CaseInsensitiveAnswerRecognized == true && exact.TrailingPunctuation is null &&
            exact.Sha256 == exact.TrimmedSha256,
            "The exact minimal answer evidence was not captured correctly.");
        var padded = CaptureQwen35ResponseEvidence(" \r\nAETHER\t ");
        Check(padded.ExactAnswerRecognized == true && padded.AdditionalTextDetected == false &&
            padded.NormalizedPreview == "AETHER" && padded.Sha256 != padded.TrimmedSha256,
            "Whitespace normalization changed the exact-answer or hash evidence.");
        var lowercase = CaptureQwen35ResponseEvidence("aether");
        Check(lowercase.ExactAnswerRecognized == false &&
            lowercase.CaseInsensitiveAnswerRecognized == true &&
            lowercase.AdditionalTextDetected == false,
            "Case-insensitive recognition was conflated with exact-answer acceptance.");
        var punctuated = CaptureQwen35ResponseEvidence("AETHER.");
        Check(punctuated.ExactAnswerRecognized == false &&
            punctuated.TrailingPunctuation == "." &&
            punctuated.AdditionalTextDetected == false,
            "One trailing punctuation mark was not reported separately.");
        const string privateTaggedThinking = "private chain";
        var tagged = CaptureQwen35ResponseEvidence(
            "<think>" + privateTaggedThinking + "</think>\nAETHER");
        Check(tagged.ExactAnswerRecognized == true && tagged.TaggedThinkingObserved == true &&
            tagged.TaggedThinkingCharacters == privateTaggedThinking.Length &&
            tagged.TaggedThinkingUtf8Bytes == Encoding.UTF8.GetByteCount(privateTaggedThinking) &&
            tagged.TaggedThinkingSha256 == Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(privateTaggedThinking))).ToLowerInvariant() &&
            !JsonSerializer.Serialize(tagged).Contains(privateTaggedThinking, StringComparison.Ordinal),
            "Tagged reasoning was not separated and hashed without persisting its text.");
        var extra = CaptureQwen35ResponseEvidence("AETHER. Extra text");
        Check(extra.ExactAnswerRecognized == false && extra.AdditionalTextDetected == true &&
            extra.NormalizedPreview == "AETHER. Extra text",
            "Additional answer text was not distinguished from the exact expected answer.");
        var longAnswer = CaptureQwen35ResponseEvidence(new string('x', 129));
        Check(longAnswer.CharacterCount == 129 && longAnswer.NormalizedPreview is null &&
            longAnswer.ExactAnswerRecognized == false,
            "A response preview exceeded its 128-character bound.");
        var absent = CaptureQwen35ResponseEvidence(null);
        Check(!absent.ResponseObserved && absent.Sha256 is null &&
            absent.ExactAnswerRecognized is null &&
            absent.CaseInsensitiveAnswerRecognized is null &&
            absent.TrailingPunctuation is null &&
            absent.TaggedThinkingObserved is null,
            "Missing response evidence was converted into a success-shaped value.");

        var passing = new[] { CreateQwen35Predicate("sample", true, true, true) };
        var failing = new[] { CreateQwen35Predicate("sample", true, false, false, "synthetic mismatch") };
        var unknown = new[] { CreateQwen35Predicate("sample", true, null, null) };
        Check(DecideQwen35FinalAcceptance(passing, false, false, false) ==
                "QWEN3.5 2B PROVIDER PATH QUALIFIED" &&
            DecideQwen35FinalAcceptance(failing, false, false, false) ==
                "QWEN3.5 2B MINIMAL ACCEPTANCE FAILED" &&
            DecideQwen35FinalAcceptance(unknown, false, false, false) ==
                "QWEN3.5 2B MINIMAL ACCEPTANCE FAILED",
            "Acceptance predicate outcomes did not control the final decision.");
        Check(DecideQwen35FinalAcceptance(passing, true, false, false) == "PROVIDER FAILED" &&
            DecideQwen35FinalAcceptance(passing, false, true, false) == "ACCEPTANCE HARNESS FAILED" &&
            DecideQwen35FinalAcceptance(passing, true, true, true) ==
                "OLLAMA MUTATED REFERENCED MODEL STORE",
            "Provider, harness and store-mutation failures did not retain distinct precedence.");
        Check(DecideQwen35FinalAcceptance(passing, false, false, false,
                thinkControlIgnored: true) == "NON-THINKING CONTROL IGNORED" &&
            DecideQwen35FinalAcceptance(passing, false, false, false,
                thinkingConsumedOutputBudget: true) == "THINKING CONSUMED OUTPUT BUDGET" &&
            DecideQwen35FinalAcceptance(passing, false, false, false,
                streamBlocked: true) == "STREAM BLOCKED" &&
            DecideQwen35FinalAcceptance(passing, false, false, false,
                visibleResponseEmpty: true) == "VISIBLE RESPONSE EMPTY" &&
            DecideQwen35FinalAcceptance(passing, false, false, false,
                answerMismatch: true) == "QWEN3.5 2B MINIMAL ANSWER MISMATCH",
            "The non-thinking acceptance failure classes were not distinguished.");
        var noThinkingStream = new FabricInferenceStreamMetadata(
            true, 0, 0, 0, null, null, false, 0, 0, 0, null, null);
        var thinkingStream = noThinkingStream with
        {
            ThinkingFieldObserved = true,
            ThinkingChunkCount = 1,
            ThinkingCharacters = 5,
            ThinkingBytes = 5,
            ThinkingSha256 = "synthetic-hash"
        };
        var emptyResponse = CaptureQwen35ResponseEvidence("");
        Check(ClassifyQwen35NonThinkingFailure(true, thinkingStream, emptyResponse,
                32, "length", true, false) == "NON-THINKING CONTROL IGNORED" &&
            ClassifyQwen35NonThinkingFailure(false, thinkingStream, emptyResponse,
                32, "length", true, false) == "THINKING CONSUMED OUTPUT BUDGET" &&
            ClassifyQwen35NonThinkingFailure(false, noThinkingStream, emptyResponse,
                0, "stop", true, false) == "VISIBLE RESPONSE EMPTY" &&
            ClassifyQwen35NonThinkingFailure(false, noThinkingStream,
                CaptureQwen35ResponseEvidence("NO"), 2, "stop", true, false) ==
                "QWEN3.5 2B MINIMAL ANSWER MISMATCH" &&
            ClassifyQwen35NonThinkingFailure(false, noThinkingStream, absent,
                null, null, false, true) == "STREAM BLOCKED" &&
            ClassifyQwen35NonThinkingFailure(true, noThinkingStream, tagged,
                6, "stop", true, false) == "NON-THINKING CONTROL IGNORED",
            "Synthetic thinking, budget, empty-response, blocked-stream, and mismatch cases were misclassified.");

        var reportDirectory = Path.Combine(Path.GetTempPath(),
            "Aether.Qwen35FinalAcceptance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(reportDirectory);
        var reportPath = Path.Combine(reportDirectory, "report.json");
        try
        {
            WriteJsonAtomically(reportPath, new
            {
                predicates = unknown,
                response = absent,
                nullableTimestamp = (DateTimeOffset?)null
            });
            using var report = JsonDocument.Parse(File.ReadAllBytes(reportPath));
            Check(report.RootElement.GetProperty("predicates")[0]
                    .GetProperty("actual").ValueKind == JsonValueKind.Null &&
                report.RootElement.GetProperty("predicates")[0]
                    .GetProperty("passed").ValueKind == JsonValueKind.Null &&
                report.RootElement.GetProperty("response").GetProperty("sha256").ValueKind ==
                    JsonValueKind.Null &&
                report.RootElement.GetProperty("nullableTimestamp").ValueKind == JsonValueKind.Null,
                "Null observation fields did not survive atomic report serialization.");
        }
        finally
        {
            if (Directory.Exists(reportDirectory))
                Directory.Delete(reportDirectory, recursive: true);
        }

        return assertions;
    }

    private static (string Root, string ModelStore, Uri Endpoint) ValidateQwen35AcceptanceContext()
    {
        if (!AetherLocalAiStoreContract.IsAcceptanceMode ||
            AetherLocalAiStoreContract.AcceptanceProfilePath is null)
            throw new InvalidOperationException("Qwen3.5 darf ausschließlich in einem expliziten AETHER-Acceptance-Profil laufen.");

        var root = Path.GetFullPath(AetherLocalAiStoreContract.RootPath);
        var acceptanceRoot = Path.GetFullPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AETHER", "LocalAI.Acceptance"));
        if (!PathEquals(Path.GetDirectoryName(root)!, acceptanceRoot) ||
            !string.Equals(AetherLocalAiStoreContract.Host, "127.0.0.1:11435",
                StringComparison.Ordinal))
            throw new InvalidDataException("Qwen3.5-Acceptance muss einen isolierten RunRoot und 127.0.0.1:11435 verwenden.");

        var modelStore = Path.GetFullPath(AetherLocalAiStoreContract.ModelStorePath);
        if (AetherLocalAiStoreContract.IsExternalReadOnlyModelStore)
        {
            var qualifiedModelStore = Path.Combine(acceptanceRoot,
                Qwen35QualifiedStoreRootName, "models");
            if (PathEquals(Path.GetDirectoryName(modelStore)!, root) ||
                !PathEquals(modelStore, qualifiedModelStore))
                throw new InvalidDataException("Der ReadOnly-Modellstore muss vom laufbezogenen RunRoot getrennt sein.");
            ValidateQwenReadOnlyStoreProfile(AetherLocalAiStoreContract.CurrentAcceptanceProfile,
                Qwen35SmallModel());
        }
        else if (!PathEquals(Path.GetDirectoryName(modelStore)!, root))
            throw new InvalidDataException("Der Legacy-Qwen-Modellstore muss unter RunRoot\\models liegen.");

        var endpoint = new Uri("http://" + AetherLocalAiStoreContract.Host + "/");
        CompatibleInferenceProvider.ValidateEndpoint(endpoint, external: false);
        return (root, modelStore, endpoint);
    }

    internal static void ValidateQwenReadOnlyStoreProfile(
        AetherLocalAiAcceptanceProfile? profile, FabricModel model)
    {
        var expectedLayers = Qwen35SmallLayers.Select(layer => layer.Digest)
            .Append(Qwen35SmallConfigDigest)
            .Order(StringComparer.OrdinalIgnoreCase);
        if (profile is not { Schema: 2, ModelStoreAccess: AetherModelStoreAccess.ReadOnly } ||
            string.IsNullOrWhiteSpace(profile.ExpectedStoreIdentity) ||
            profile.ExpectedStoreType != "AetherAcceptance" ||
            profile.ExpectedModelId != model.Id ||
            !string.Equals(profile.ExpectedModelDigest, model.Digest,
                StringComparison.OrdinalIgnoreCase) ||
            profile.ExpectedPackageBytes != Qwen35SmallPackageBytes ||
            profile.ExpectedStoreCreatedAtUtc is null ||
            profile.LastVerifiedAtUtc is null ||
            !profile.ExpectedLayerDigests
                .Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(expectedLayers,
                    StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("Das ReadOnly-Storeprofil ist nicht exakt an den qualifizierten Qwen3.5-2B-Store gebunden.");
    }

    private static void ValidateQwenGoldenBenchmarkProfile(
        AetherLocalAiAcceptanceProfile? profile, FabricModel model)
    {
        if (profile is null)
            throw new InvalidDataException("Der Qwen-Golden-Benchmark benötigt ein Schema-2-Acceptance-Profil.");
        ValidateQwenReadOnlyStoreProfile(profile, model);
        if (Directory.Exists(profile.RunRoot) || File.Exists(profile.RunRoot))
            throw new InvalidDataException("Der Qwen-Golden-Benchmark benötigt einen neuen RunRoot.");
    }

    private static void EnsureQwenReadOnlyStoreMode(string operation)
    {
        if (AetherLocalAiStoreContract.ModelStoreAccess == AetherModelStoreAccess.ReadOnly &&
            operation == "download")
            throw new UnauthorizedAccessException(
                $"Der ReadOnly-Store verbietet den Qwen-Acceptance-Schritt '{operation}'.");
    }

    private static void EnsureQwenNoExternalOllamaOrAetherRuntime(Uri endpoint, string root)
    {
        if (HasProcessNamed("ollama"))
            throw new InvalidOperationException("Ein Ollama-Prozess läuft bereits; der Qwen-Acceptance-Lauf startet nicht.");
        if (HasProcessNamed("SystemCockpit") || HasProcessNamed("AetherLocalAiSetup"))
            throw new InvalidOperationException("Eine AETHER-Anwendung läuft bereits; der Acceptance-Lauf startet nicht.");
        if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
            .Any(listener => listener.Port == 11434))
            throw new InvalidOperationException("Der normale Ollama-Port 11434 ist belegt; der User-Ollama darf nicht beteiligt sein.");
        EnsureEndpointPortFree(endpoint);
        var leasePath = Path.Combine(root, AetherLocalAiStoreContract.RuntimeLeaseFileName);
        if (File.Exists(leasePath))
            throw new InvalidOperationException("Im Qwen-RunRoot liegt bereits ein Runtime-Lease.");
        if (AetherLocalAiStoreContract.IsExternalReadOnlyModelStore)
            foreach (var marker in new[]
                     {
                         Qwen35PullAttemptFileName, Qwen35InventoryAttemptFileName,
                         Qwen35ProviderAttemptFileName, Qwen35BenchmarkAttemptFileName
                     })
                if (File.Exists(QwenAttemptPath(root, marker)))
                    throw new InvalidOperationException("Der Qwen-RunRoot enthält bereits einen One-Shot-Marker; kein erneuter Lauf.");
    }

    private static void EnsureQwenModelStoreHasNoRunArtifacts(string modelStore)
    {
        foreach (var artifact in new[]
                 {
                     AetherLocalAiStoreContract.RuntimeLeaseFileName,
                     Qwen35PullAttemptFileName, Qwen35InventoryAttemptFileName,
                     Qwen35ProviderAttemptFileName, Qwen35BenchmarkAttemptFileName
                 })
            if (File.Exists(Path.Combine(modelStore, artifact)))
                throw new InvalidDataException(
                    "STORE INTEGRITY FAILED BEFORE START: Lease oder Acceptance-Marker im Modellstore gefunden.");
    }

    private static bool HasProcessNamed(string processName)
    {
        var processes = Process.GetProcessesByName(processName);
        try { return processes.Length != 0; }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    private static async Task<byte[]> ReadAndValidateQwenRegistryManifestAsync(CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Qwen35SmallManifestUri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(
            "application/vnd.docker.distribution.manifest.v2+json"));
        using var response = await Qwen35RegistryClient.SendAsync(request,
            HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if ((int)response.StatusCode is >= 300 and < 400 ||
            response.RequestMessage?.RequestUri is not { } finalUri ||
            finalUri.Scheme != Uri.UriSchemeHttps ||
            !finalUri.Host.Equals("registry.ollama.ai", StringComparison.OrdinalIgnoreCase) ||
            response.Content.Headers.ContentType?.MediaType != "application/vnd.docker.distribution.manifest.v2+json")
            throw new InvalidDataException("Der Qwen3.5-2B-Registry-Manifestvertrag ist umgeleitet oder unerwartet.");
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        ValidatePinnedManifest(_qwenCandidate, bytes);
        return bytes;
    }

    private static void ValidateQwenManifestDocument(JsonElement root, QwenCandidate? candidate = null)
    {
        candidate ??= _qwenCandidate;
        if (!root.TryGetProperty("schemaVersion", out var schema) || schema.GetInt32() != 2 ||
            !root.TryGetProperty("runner", out var runner) || runner.GetString() != "llamacpp" ||
            !root.TryGetProperty("format", out var format) || format.GetString() != "gguf")
            throw new InvalidDataException("Das Qwen3.5-2B-Manifest verletzt Schema, Runner oder Format.");

        var config = root.GetProperty("config");
        if (NormalizeSha256(config.GetProperty("digest").GetString()) != candidate.ConfigDigest ||
            config.GetProperty("size").GetInt64() != candidate.ConfigSize ||
            config.GetProperty("mediaType").GetString() != "application/vnd.docker.container.image.v1+json")
            throw new InvalidDataException("Der Qwen3.5-2B-Konfigurationslayer stimmt nicht mit dem freigegebenen Manifest überein.");

        var layers = root.GetProperty("layers").EnumerateArray().ToArray();
        if (layers.Length != candidate.Layers.Length)
            throw new InvalidDataException("Die Anzahl der Qwen3.5-2B-Manifestlayer stimmt nicht.");
        foreach (var expected in candidate.Layers)
        {
            var actual = layers.SingleOrDefault(layer =>
                NormalizeSha256(layer.GetProperty("digest").GetString()) == expected.Digest);
            if (actual.ValueKind == JsonValueKind.Undefined ||
                actual.GetProperty("size").GetInt64() != expected.Size ||
                actual.GetProperty("mediaType").GetString() != expected.MediaType)
                throw new InvalidDataException($"Der Qwen3.5-2B-Layer {expected.Digest} stimmt nicht mit der Registry-Qualifikation überein.");
        }
        var totalBytes = config.GetProperty("size").GetInt64() +
            layers.Sum(layer => layer.GetProperty("size").GetInt64());
        if (totalBytes != candidate.PackageBytes)
            throw new InvalidDataException("Die Qwen3.5-2B-Paketgröße stimmt nicht mit dem exakten Manifest überein.");
    }

    private static void EnsureQwenAcceptanceOwnership(string root, string modelStore, FabricModel model)
    {
        AetherLocalAiStoreContract.EnsureWritableAccess(AetherLocalAiStoreContract.ModelStoreAccess,
            "qwen-store-ownership");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(modelStore);
        var catalogPath = AetherLocalAiStoreContract.CatalogPath;
        if (File.Exists(catalogPath))
            throw new InvalidDataException("Der Qwen-Acceptance-Store darf keinen produktiven Modellkatalog enthalten.");

        var ownerPath = Path.Combine(root, AetherLocalAiStoreContract.OwnershipFileName);
        if (File.Exists(ownerPath))
        {
            using var owner = JsonDocument.Parse(File.ReadAllBytes(ownerPath));
            var document = owner.RootElement;
            var models = document.GetProperty("models").EnumerateArray().ToArray();
            if (document.GetProperty("schema").GetInt32() != 1 ||
                !PathEquals(document.GetProperty("modelStorePath").GetString()!, modelStore) ||
                models.Length != 1 ||
                models[0].GetProperty("modelId").GetString() != model.Id ||
                !string.Equals(models[0].GetProperty("digest").GetString(), model.Digest,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Der Qwen-Acceptance-Store ist bereits anders belegt und wird nicht überschrieben.");
            return;
        }

        if (Directory.EnumerateFileSystemEntries(modelStore).Any())
            throw new InvalidDataException("Ein nicht zugeordneter Acceptance-Store-Inhalt wird nicht übernommen oder überschrieben.");
        WriteJsonAtomically(ownerPath, new
        {
            schema = 1,
            modelStorePath = modelStore,
            models = new[] { new { modelId = model.Id, digest = model.Digest } }
        });
    }

    private static bool VerifyQwenLocalStore(string modelStore, out Qwen35StoreVerification? verification)
    {
        verification = null;
        var indexPath = Path.Combine(modelStore, "manifests-v2", "ollama.com",
            "library", "qwen3.5", _qwenCandidate.RegistryTag);
        var manifestPath = Path.Combine(modelStore, "manifests", "registry.ollama.ai",
            "library", "qwen3.5", _qwenCandidate.RegistryTag);
        var indexExists = File.Exists(indexPath);
        var manifestExists = File.Exists(manifestPath);
        if (!indexExists && !manifestExists)
        {
            var blobs = Path.Combine(modelStore, "blobs");
            if (Directory.Exists(blobs) && Directory.EnumerateFileSystemEntries(blobs).Any())
                throw new InvalidDataException("Der Qwen-Store enthält unvollständige Blob-Dateien ohne Manifest; kein erneuter Download wird versucht.");
            return false;
        }

        byte[]? indexBytes = null;
        if (indexExists)
        {
            EnsureNoReparsePoints(indexPath);
            indexBytes = File.ReadAllBytes(indexPath);
            if (!HashBytes(indexBytes).Equals(Qwen35SmallManifestDigest,
                    StringComparison.OrdinalIgnoreCase))
                ValidateQwenManifestIndex(indexBytes, modelStore);
        }

        var pinnedManifestBlob = Path.Combine(modelStore, "blobs",
            "sha256-" + Qwen35SmallManifestDigest);
        byte[] pinnedManifestBytes;
        if (File.Exists(pinnedManifestBlob))
        {
            EnsureNoReparsePoints(pinnedManifestBlob);
            pinnedManifestBytes = File.ReadAllBytes(pinnedManifestBlob);
        }
        else if (indexBytes is not null &&
            HashBytes(indexBytes).Equals(Qwen35SmallManifestDigest, StringComparison.OrdinalIgnoreCase))
        {
            pinnedManifestBytes = indexBytes;
        }
        else
        {
            throw new InvalidDataException("Der Qwen3.5-2B-Manifestblob fehlt im isolierten Store.");
        }
        if (pinnedManifestBytes.Length != Qwen35SmallManifestBytes ||
            !HashBytes(pinnedManifestBytes).Equals(Qwen35SmallManifestDigest,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Der gepinnte Qwen3.5-2B-Manifestblob hat eine ungültige Größe oder einen falschen Digest.");
        using (var pinnedManifest = JsonDocument.Parse(pinnedManifestBytes))
            ValidateQwenManifestDocument(pinnedManifest.RootElement);

        if (manifestExists) EnsureNoReparsePoints(manifestPath);
        var manifestBytes = manifestExists ? File.ReadAllBytes(manifestPath) :
            indexBytes is not null &&
            HashBytes(indexBytes).Equals(Qwen35SmallManifestDigest, StringComparison.OrdinalIgnoreCase)
                ? indexBytes : pinnedManifestBytes;
        var verifiedManifestPath = manifestExists ? manifestPath :
            indexBytes is not null &&
            HashBytes(indexBytes).Equals(Qwen35SmallManifestDigest, StringComparison.OrdinalIgnoreCase)
                ? indexPath : pinnedManifestBlob;
        var manifestDigest = HashBytes(pinnedManifestBytes);
        if (HashBytes(manifestBytes).Equals(Qwen35SmallManifestDigest,
                StringComparison.OrdinalIgnoreCase))
        {
            using var manifest = JsonDocument.Parse(manifestBytes);
            ValidateQwenManifestDocument(manifest.RootElement);
        }
        else
        {
            ValidateQwenStoredManifest(manifestBytes, indexBytes, pinnedManifestBytes);
        }

        long verifiedBytes = 0;
        var verifiedCount = 0;
        var allLayers = Qwen35SmallLayers.Add(
            (Qwen35SmallConfigDigest, Qwen35SmallConfigBytes, "application/vnd.docker.container.image.v1+json"));
        foreach (var layer in allLayers)
        {
            var blobPath = Path.Combine(modelStore, "blobs", "sha256-" + layer.Digest);
            EnsureNoReparsePoints(blobPath);
            using var stream = new FileStream(blobPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != layer.Size ||
                !Convert.ToHexString(SHA256.HashData(stream)).Equals(layer.Digest,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Qwen3.5-2B-Blobgröße oder Digest ist ungültig: {layer.Digest}.");
            verifiedBytes = checked(verifiedBytes + layer.Size);
            verifiedCount++;
        }
        if (verifiedBytes != Qwen35SmallPackageBytes)
            throw new InvalidDataException("Die verifizierte Qwen3.5-2B-Gesamtgröße stimmt nicht.");

        var template = File.ReadAllText(Path.Combine(modelStore, "blobs",
            "sha256-" + Qwen35SmallTemplateDigest), Encoding.UTF8);
        if (template != "{{ .Prompt }}")
            throw new InvalidDataException("Das Qwen3.5-2B-Template weicht vom qualifizierten Ollama-Tag ab.");
        var parameters = File.ReadAllText(Path.Combine(modelStore, "blobs",
            "sha256-" + Qwen35SmallParamsDigest), Encoding.UTF8);
        var licensePath = Path.Combine(modelStore, "blobs", "sha256-" + Qwen35SmallLicenseDigest);
        var license = File.ReadAllText(licensePath, Encoding.UTF8);
        verification = new(verifiedManifestPath, manifestDigest, verifiedBytes, verifiedCount,
            template, parameters, HashFile(licensePath),
            license.Contains("Apache License", StringComparison.Ordinal) &&
            license.Contains("Version 2.0", StringComparison.Ordinal));
        if (!verification.ApacheLicenseFound)
            throw new InvalidDataException("Der gespeicherte Qwen3.5-2B-Lizenzlayer ist kein Apache-2.0-Text.");
        return true;
    }

    private static void ValidateQwenStoredManifest(byte[] manifestBytes, byte[]? indexBytes,
        byte[] pinnedManifestBytes)
    {
        if (indexBytes is null ||
            HashBytes(indexBytes).Equals(Qwen35SmallManifestDigest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Das lokal gespeicherte Qwen-Manifest hat keinen passenden Ollama-Index.");

        using var manifest = JsonDocument.Parse(manifestBytes);
        var root = manifest.RootElement;
        if (!root.TryGetProperty("schemaVersion", out var schema) || schema.GetInt32() != 2 ||
            !root.TryGetProperty("mediaType", out var mediaType) ||
            mediaType.GetString() != Qwen35ModelManifestMediaType ||
            !root.TryGetProperty("runner", out var runner) || runner.GetString() != "llamacpp" ||
            !root.TryGetProperty("format", out var format) || format.GetString() != "gguf")
            throw new InvalidDataException("Das lokale Qwen-Manifest verletzt Schema, Runner oder Format.");

        var config = root.GetProperty("config");
        if (config.GetProperty("mediaType").GetString() !=
                "application/vnd.docker.container.image.v1+json" ||
            NormalizeSha256(config.GetProperty("digest").GetString()) != Qwen35SmallConfigDigest ||
            config.GetProperty("size").GetInt64() != Qwen35SmallConfigBytes)
            throw new InvalidDataException("Die lokale Qwen-Manifestkonfiguration stimmt nicht mit dem gepinnten Paket überein.");

        var layers = root.GetProperty("layers").EnumerateArray().ToArray();
        var expectedLayers = Qwen35SmallLayers
            .Add((HashBytes(indexBytes), (long)indexBytes.Length, Qwen35ManifestListMediaType))
            .Add((Qwen35SmallManifestDigest, (long)pinnedManifestBytes.Length,
                Qwen35ModelManifestMediaType));
        if (layers.Length != expectedLayers.Length)
            throw new InvalidDataException("Das lokale Qwen-Manifest enthält eine unerwartete Anzahl von Layern.");
        foreach (var expected in expectedLayers)
        {
            var actual = layers.SingleOrDefault(layer =>
                NormalizeSha256(layer.GetProperty("digest").GetString()) == expected.Item1);
            if (actual.ValueKind == JsonValueKind.Undefined ||
                actual.GetProperty("size").GetInt64() != expected.Item2 ||
                actual.GetProperty("mediaType").GetString() != expected.Item3)
                throw new InvalidDataException($"Ein lokaler Qwen-Manifestlayer stimmt nicht überein: {expected.Item1}.");
        }
    }

    private static void ValidateQwenManifestIndex(byte[] indexBytes, string modelStore)
    {
        using var index = JsonDocument.Parse(indexBytes);
        ValidateQwenManifestIndexDocument(index.RootElement);

        var indexDigest = HashBytes(indexBytes);
        var indexBlob = Path.Combine(modelStore, "blobs", "sha256-" + indexDigest);
        EnsureNoReparsePoints(indexBlob);
        using var stream = new FileStream(indexBlob, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length != indexBytes.Length ||
            !Convert.ToHexString(SHA256.HashData(stream)).Equals(indexDigest,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Der Qwen3.5-2B-Manifestindex stimmt nicht mit seinem Inhaltsadressierten Blob überein.");
    }

    private static void ValidateQwenManifestIndexDocument(JsonElement root)
    {
        if (!root.TryGetProperty("schemaVersion", out var schema) || schema.GetInt32() != 2 ||
            !root.TryGetProperty("mediaType", out var mediaType) ||
            mediaType.GetString() != Qwen35ManifestListMediaType ||
            !root.TryGetProperty("manifests", out var manifests) ||
            manifests.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Der Qwen3.5-2B-Manifestindex verletzt den Ollama-Indexvertrag.");

        var qualified = manifests.EnumerateArray().Where(entry =>
            entry.TryGetProperty("mediaType", out var entryMediaType) &&
            entryMediaType.GetString() == Qwen35ModelManifestMediaType &&
            entry.TryGetProperty("digest", out var digest) &&
            string.Equals(digest.GetString(), "sha256:" + Qwen35SmallManifestDigest,
                StringComparison.OrdinalIgnoreCase) &&
            entry.TryGetProperty("runner", out var runner) && runner.GetString() == "llamacpp" &&
            entry.TryGetProperty("format", out var format) && format.GetString() == "gguf").ToArray();
        if (qualified.Length != 1)
            throw new InvalidDataException("Der Qwen3.5-2B-Manifestindex enthält nicht genau einen qualifizierten GGUF-Runner.");
    }

    public static int RunQwen35ManifestIndexContractTests()
    {
        var assertions = 0;
        void Check(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new InvalidOperationException(message);
        }

        var validIndex = $$"""
            {
              "schemaVersion": 2,
              "mediaType": "{{Qwen35ManifestListMediaType}}",
              "manifests": [
                {
                  "mediaType": "{{Qwen35ModelManifestMediaType}}",
                  "digest": "sha256:{{Qwen35SmallManifestDigest}}",
                  "runner": "llamacpp",
                  "format": "gguf"
                },
                {
                  "mediaType": "{{Qwen35ModelManifestMediaType}}",
                  "digest": "sha256:{{new string('a', 64)}}",
                  "runner": "mlx",
                  "format": "safetensors"
                }
              ]
            }
            """;
        using (var document = JsonDocument.Parse(validIndex))
        {
            ValidateQwenManifestIndexDocument(document.RootElement);
            Check(document.RootElement.GetProperty("manifests").GetArrayLength() == 2,
                "A valid Ollama manifest list did not preserve unrelated runner descriptors.");
        }

        var rejectedIndex = validIndex.Replace(Qwen35SmallManifestDigest,
            new string('b', 64), StringComparison.Ordinal);
        var rejected = false;
        using (var document = JsonDocument.Parse(rejectedIndex))
        {
            try { ValidateQwenManifestIndexDocument(document.RootElement); }
            catch (InvalidDataException) { rejected = true; }
        }
        Check(rejected, "A manifest list that omits the pinned Qwen digest was not rejected.");
        return assertions;
    }

    public static int RunQwen35StoreReuseContractTests()
    {
        var assertions = 0;
        void Check(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new InvalidOperationException(message);
        }

        var temporaryRoot = Path.Combine(Path.GetTempPath(),
            "AetherQwenStoreReuse-" + Guid.NewGuid().ToString("N"));
        try
        {
            var localAppData = Path.Combine(temporaryRoot, "local");
            var acceptanceRoot = Path.Combine(localAppData, "AETHER", "LocalAI.Acceptance");
            var storeRoot = Path.Combine(acceptanceRoot, "qwen35-qualified-store");
            var modelStore = Path.Combine(storeRoot, "models");
            var runId = "qwen35-run-contract-01";
            var runRoot = Path.Combine(acceptanceRoot, runId);
            Directory.CreateDirectory(modelStore);
            Directory.CreateDirectory(Path.Combine(modelStore, "blobs"));
            var model = Qwen35SmallModel();
            var ownerBytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schema = 1,
                modelStorePath = modelStore,
                models = new[] { new { modelId = model.Id, digest = model.Digest } }
            });
            var ownerPath = Path.Combine(storeRoot, AetherLocalAiStoreContract.OwnershipFileName);
            File.WriteAllBytes(ownerPath, ownerBytes);
            var profilePath = Path.Combine(temporaryRoot, "aether-localai-acceptance.json");
            var layerDigests = Qwen35SmallLayers.Select(layer => layer.Digest)
                .Append(Qwen35SmallConfigDigest).ToArray();
            var profileData = new
            {
                schema = 2,
                runId,
                runRoot,
                modelStorePath = modelStore,
                modelStoreAccess = "ReadOnly",
                expectedStoreIdentity = "sha256:" + HashBytes(ownerBytes),
                expectedStoreType = "AetherAcceptance",
                expectedStoreCreatedAtUtc = new DateTimeOffset(Directory.GetCreationTimeUtc(storeRoot),
                    TimeSpan.Zero),
                expectedModelId = model.Id,
                expectedModelDigest = model.Digest,
                expectedPackageBytes = Qwen35SmallPackageBytes,
                expectedLayerDigests = layerDigests,
                storeVerificationStatus = "Verified",
                lastVerifiedAtUtc = DateTimeOffset.UtcNow,
                ollamaHost = "127.0.0.1:11435"
            };

            void WriteProfile(object profile) =>
                File.WriteAllBytes(profilePath, JsonSerializer.SerializeToUtf8Bytes(profile));
            bool RejectProfile(object profile)
            {
                WriteProfile(profile);
                try
                {
                    _ = AetherLocalAiStoreContract.ReadAcceptanceProfileFile(profilePath, localAppData);
                    return false;
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or
                                           UnauthorizedAccessException or JsonException or ArgumentException)
                {
                    return true;
                }
            }

            WriteProfile(profileData);
            var accepted = AetherLocalAiStoreContract.ReadAcceptanceProfileFile(profilePath, localAppData);
            Check(accepted.RunRoot == runRoot && accepted.ModelStorePath == modelStore &&
                accepted.ModelStoreAccess == AetherModelStoreAccess.ReadOnly &&
                accepted.OwnershipPath == ownerPath &&
                accepted.ExpectedStoreIdentity == HashBytes(ownerBytes),
                "A valid external read-only profile did not separate the run and model-store paths.");
            ValidateQwenReadOnlyStoreProfile(accepted, model);
            Check(true, "The pinned Qwen profile was not accepted.");

            var legacyRoot = Path.Combine(acceptanceRoot, "legacy-store-01");
            var legacyPath = Path.Combine(temporaryRoot, "legacy-profile.json");
            File.WriteAllBytes(legacyPath, JsonSerializer.SerializeToUtf8Bytes(new
            {
                schema = 1,
                storeRoot = legacyRoot,
                ollamaHost = "127.0.0.1:11435"
            }));
            var legacy = AetherLocalAiStoreContract.ReadAcceptanceProfileFile(legacyPath, localAppData);
            Check(legacy.RunRoot == legacyRoot &&
                legacy.ModelStorePath == Path.Combine(legacyRoot, "models") &&
                legacy.ModelStoreAccess == AetherModelStoreAccess.ReadWrite,
                "The legacy Acceptance profile no longer defaults to StoreRoot\\models.");

            ValidateQwenGoldenBenchmarkProfile(accepted, model);
            Check(true, "A fresh qualified read-only benchmark profile was rejected.");
            CheckThrows<InvalidDataException>(() => ValidateQwenGoldenBenchmarkProfile(null, model),
                "A missing benchmark profile was accepted.");
            CheckThrows<InvalidDataException>(() => ValidateQwenGoldenBenchmarkProfile(legacy, model),
                "A schema-1 benchmark profile was accepted.");
            Directory.CreateDirectory(runRoot);
            CheckThrows<InvalidDataException>(() => ValidateQwenGoldenBenchmarkProfile(accepted, model),
                "An existing benchmark RunRoot was accepted.");

            Check(RejectProfile(profileData with { modelStorePath = "relative\\models" }),
                "A relative external model-store path was accepted.");
            Check(RejectProfile(profileData with { modelStorePath = @"\\server\share\models" }),
                "A UNC external model-store path was accepted.");
            Check(RejectProfile(profileData with { modelStorePath = "//server/share/models" }),
                "A forward-slash UNC external model-store path was accepted.");
            Check(RejectProfile(profileData with
                { runRoot = Path.Combine(acceptanceRoot, "..", "outside-run") }),
                "A traversing RunRoot was accepted.");
            Check(RejectProfile(profileData with
                { modelStorePath = Path.Combine(temporaryRoot, "foreign-store", "models") }),
                "A model store outside the AETHER Acceptance area was accepted.");
            Check(RejectProfile(profileData with { modelStoreAccess = "" }),
                "A missing access mode was interpreted as read-only.");
            Check(RejectProfile(profileData with { modelStoreAccess = "1" }),
                "A numeric access mode was interpreted as the explicit ReadOnly contract.");
            Check(RejectProfile(profileData with
                { expectedStoreIdentity = "sha256:" + new string('0', 64) }),
                "A mismatching store identity was accepted.");
            Check(RejectProfile(profileData with { expectedModelId = "phi4-mini:3.8b" }),
                "An ownership record for another model was accepted.");
            Check(RejectProfile(profileData with { expectedModelDigest = new string('f', 64) }),
                "A mismatching model digest was accepted.");
            File.Delete(ownerPath);
            Check(RejectProfile(profileData), "A store without ownership was accepted.");
            File.WriteAllBytes(ownerPath, ownerBytes);

            CheckThrows<InvalidDataException>(() => ValidateQwenReadOnlyStoreProfile(
                    accepted with { ExpectedPackageBytes = Qwen35SmallPackageBytes - 1 }, model),
                "A wrong expected package size was accepted.");
            CheckThrows<InvalidDataException>(() => ValidateQwenReadOnlyStoreProfile(
                    accepted with
                    {
                        ExpectedLayerDigests = accepted.ExpectedLayerDigests.SetItem(0, new string('f', 64))
                    }, model),
                "A mismatching layer digest set was accepted.");
            var writeRejected = false;
            try
            {
                AetherLocalAiStoreContract.EnsureWritableAccess(AetherModelStoreAccess.ReadOnly,
                    "synthetic-write-attempt");
            }
            catch (UnauthorizedAccessException) { writeRejected = true; }
            Check(writeRejected, "An AETHER write attempt was not rejected for a ReadOnly store.");

            JsonElement ReadSnapshot(string json)
            {
                using var document = JsonDocument.Parse(json);
                return document.RootElement.Clone();
            }
            var runnerPresent = ReadSnapshot(
                """{"runnerProcesses":[{"Name":"llama-server.exe","ProcessId":51,"ParentProcessId":40,"RunnerPort":12345,"CpuSeconds":1.0,"WorkingSetBytes":1000,"CommitBytes":2000}],"listeners":[]}""");
            var runnerListeningBefore = ReadSnapshot(
                """{"runnerProcesses":[{"Name":"llama-server.exe","ProcessId":51,"ParentProcessId":40,"RunnerPort":12345,"CpuSeconds":1.0,"WorkingSetBytes":1000,"CommitBytes":2000}],"listeners":[{"State":"Listen","LocalPort":12345,"OwningProcess":51}]}""");
            var runnerListeningAfter = ReadSnapshot(
                """{"runnerProcesses":[{"Name":"llama-server.exe","ProcessId":51,"ParentProcessId":40,"RunnerPort":12345,"CpuSeconds":2.0,"WorkingSetBytes":2000,"CommitBytes":3000}],"listeners":[{"State":"Listen","LocalPort":12345,"OwningProcess":51}]}""");
            var runnerWithUnknownPort = ReadSnapshot(
                """{"runnerProcesses":[{"Name":"ollama.exe","ProcessId":50,"RunnerPort":null},{"Name":"llama-server.exe","ProcessId":51,"RunnerPort":12345}],"listeners":[]}""");
            var noRunner = ReadSnapshot("""{"runnerProcesses":[],"listeners":[]}""");
            Check(ReadRunnerPort(runnerWithUnknownPort) == 12345,
                "A null runner port prevented observing a later valid runner port.");
            using (var malformedRunnerPort = JsonDocument.Parse(
                       """{"runnerProcesses":[{"Name":"llama-server.exe","RunnerPort":"27747"}]}"""))
                CheckThrows<InvalidDataException>(() => ReadRunnerPort(malformedRunnerPort.RootElement),
                    "A nonnumeric runner port was silently treated as not observed.");
            Check(ClassifyQwenColdLoadFailure(null,
                    [new(DateTimeOffset.UtcNow, runnerWithUnknownPort, null)], null,
                    runnerWithUnknownPort) == "RUNNER STARTED BUT NOT LISTENING",
                "A runner snapshot with a null port caused failure classification to abort.");
            Check(ClassifyQwenColdLoadFailure(null,
                    [new(DateTimeOffset.UtcNow, runnerPresent, null)], null, runnerPresent) ==
                "RUNNER STARTED BUT NOT LISTENING",
                "An observed runner without a port listener was not distinguished.");
            Check(ClassifyQwenColdLoadFailure(new FabricRuntimeTimeoutException("ColdLoad"),
                    [new(DateTimeOffset.UtcNow, runnerListeningBefore, null),
                     new(DateTimeOffset.UtcNow.AddSeconds(1), runnerListeningAfter, null)],
                    null, runnerListeningAfter) == "RUNNER LOAD PROGRESSING BUT SLOW",
                "A progressing runner at the bounded cold-load deadline was misclassified.");
            Check(ClassifyQwenColdLoadFailure(new FabricRuntimeTimeoutException("ColdLoad"),
                    [new(DateTimeOffset.UtcNow, runnerListeningBefore, null),
                     new(DateTimeOffset.UtcNow.AddSeconds(1), runnerListeningBefore, null)],
                    null, runnerListeningBefore) == "RUNNER LOAD STALLED",
                "A listening runner without measurable progress was misclassified.");
            Check(ClassifyQwenColdLoadFailure(new FabricRuntimeTimeoutException("ColdLoad"),
                    [new(DateTimeOffset.UtcNow, runnerPresent, null),
                     new(DateTimeOffset.UtcNow.AddSeconds(1), noRunner, null)],
                    null, noRunner) == "RUNNER EXITED DURING LOAD",
                "A runner that exited before model readiness was misclassified.");
            Check(ClassifyQwenColdLoadFailure(
                    new FabricRuntimeTimeoutException("FirstTokenAfterReady"), [], null, null) ==
                "MODEL RESIDENT BUT FIRST TOKEN BLOCKED",
                "A first-token timeout after model readiness was misclassified.");
            Check(ClassifyQwenColdLoadFailure(new OllamaStreamException(
                    OllamaStreamFailureKind.ProviderServerError, null, "tokenizer timed out",
                    OllamaProviderErrorKind.TokenizerTimeout), [], null, null) ==
                "TOKENIZER BLOCKED",
                "A tokenizer timeout was not distinguished from a stream failure.");

            var blobPath = Path.Combine(modelStore, "blobs", "synthetic");
            File.WriteAllText(blobPath, "unchanged");
            using var portProbe = new TcpListener(IPAddress.Loopback, 0);
            portProbe.Start();
            var runtimeEndpoint = new Uri($"http://127.0.0.1:{((IPEndPoint)portProbe.LocalEndpoint).Port}/");
            portProbe.Stop();
            var fixtureExecutable = Path.Combine(AppContext.BaseDirectory, "SystemCockpit.Tests.exe");
            if (!File.Exists(fixtureExecutable))
                throw new FileNotFoundException("Der synthetische Ollama-Fixture fehlt.", fixtureExecutable);
            CheckThrows<ArgumentException>(() => _ = new LocalOllamaRuntime(runtimeEndpoint,
                    runRoot, () => fixtureExecutable,
                    (_, _) => Task.FromResult((true, (string?)null)),
                    modelStorePath: modelStore, storeOwnershipPath: ownerPath,
                    modelStoreAccess: AetherModelStoreAccess.ReadOnly, runId: runId),
                "A ReadOnly runtime was constructed without a pinned store identity.");
            var fixtureRuntime = new LocalOllamaRuntime(runtimeEndpoint, runRoot,
                () => fixtureExecutable, (_, _) => Task.FromResult((true, (string?)null)),
                captureProcessOutput: true, modelStorePath: modelStore,
                storeOwnershipPath: ownerPath, modelStoreAccess: AetherModelStoreAccess.ReadOnly,
                runId: runId, expectedStoreIdentity: "sha256:" + HashBytes(ownerBytes));
            var markerPath = QwenAttemptPath(runRoot, Qwen35ProviderAttemptFileName);
            Check(Path.GetDirectoryName(fixtureRuntime.RuntimeLeasePath) == runRoot &&
                Path.GetDirectoryName(markerPath) == runRoot &&
                !fixtureRuntime.RuntimeLeasePath.StartsWith(modelStore, StringComparison.OrdinalIgnoreCase) &&
                !markerPath.StartsWith(modelStore, StringComparison.OrdinalIgnoreCase),
                "Runtime leases or one-shot markers were not rooted under RunRoot.");

            var priorRunMarker = Path.Combine(storeRoot, Qwen35ProviderAttemptFileName);
            File.WriteAllText(priorRunMarker, "pre-existing marker");
            EnsureQwenModelStoreHasNoRunArtifacts(modelStore);
            Check(File.ReadAllText(priorRunMarker) == "pre-existing marker",
                "A prior marker outside the referenced model store was changed.");
            var misplacedMarker = Path.Combine(modelStore, Qwen35ProviderAttemptFileName);
            File.WriteAllText(misplacedMarker, "must be rejected");
            CheckThrows<InvalidDataException>(
                () => EnsureQwenModelStoreHasNoRunArtifacts(modelStore),
                "A one-shot marker inside the referenced model store was accepted.");
            File.Delete(misplacedMarker);
            var before = CaptureQwenStoreSnapshot(modelStore, ownerPath);
            Check(before.FileCount == 2 && before.DirectoryCount == 2 &&
                before.TotalBytes > 0 && before.SnapshotSha256.Length == 64,
                "The full store snapshot omitted aggregate counts, size, or its canonical SHA-256.");
            var inheritedOllamaParallel = Environment.GetEnvironmentVariable("OLLAMA_NUM_PARALLEL");
            Environment.SetEnvironmentVariable("OLLAMA_NUM_PARALLEL", "999");
            try
            {
                using (var provider = new CompatibleInferenceProvider("qwen-store-reuse-fixture",
                           FabricProviderKind.Ollama, runtimeEndpoint))
                {
                    try
                    {
                        _ = fixtureRuntime.EnsureAvailableAsync(provider, model, null, CancellationToken.None)
                            .GetAwaiter().GetResult();
                        var owned = fixtureRuntime.InspectOwnedAsync(model, CancellationToken.None)
                            .GetAwaiter().GetResult();
                        Check(owned is { ProcessRunning: true, StoreVerified: true, LeaseMatches: true } &&
                            File.Exists(fixtureRuntime.RuntimeLeasePath) &&
                            !File.Exists(Path.Combine(storeRoot, AetherLocalAiStoreContract.RuntimeLeaseFileName)),
                            "A synthetic runtime lease was not isolated under RunRoot.");
                    }
                    finally
                    {
                        LocalOllamaRuntime.StopOwnedAsync().GetAwaiter().GetResult();
                    }
                    Check(!File.Exists(fixtureRuntime.RuntimeLeasePath),
                        "Synthetic runtime cleanup did not remove the RunRoot lease.");
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("OLLAMA_NUM_PARALLEL", inheritedOllamaParallel);
            }
            var fixtureOutput = fixtureRuntime.ReadCapturedOutputAsync().GetAwaiter().GetResult();
            Check(fixtureOutput.StandardError.Contains("OLLAMA_NUM_PARALLEL=[unset]",
                    StringComparison.Ordinal),
                "A ReadOnly runtime inherited an unrelated user OLLAMA_ setting.");
            var afterNoop = CaptureQwenStoreSnapshot(modelStore, ownerPath);
            Check(StoreSnapshotsEqual(before, afterNoop),
                "A no-op cleanup changed the external-store integrity snapshot.");
            File.WriteAllText(blobPath, "changed");
            var afterWrite = CaptureQwenStoreSnapshot(modelStore, ownerPath);
            Check(!StoreSnapshotsEqual(before, afterWrite),
                "A post-run model-store write was not detected by the TOCTOU snapshot.");
            File.Delete(blobPath);
            var afterRemoval = CaptureQwenStoreSnapshot(modelStore, ownerPath);
            Check(!StoreSnapshotsEqual(before, afterRemoval),
                "A removed model-store blob was not detected by the TOCTOU snapshot.");
            var selected = _qwenCandidate;
            try
            {
                _qwenCandidate = Qwen4B;
                var now = DateTime.UtcNow;
                var metadata = new QwenStoreFileSnapshot(
                    @"metadata\sha256-a9d0a3e1d8c91732a3812becd31f8d4a8ff57414903f226306069f0437e2ac50.json",
                    FileAttributes.Archive, 10227, now, now,
                    "4b6294ef68f382890259cc45f21be2db5fa84ac6c8e689460e8c84eff829eade");
                var withMetadata = before with
                {
                    Files = [.. before.Files, metadata],
                    Directories = [.. before.Directories, new("metadata", FileAttributes.Directory, now, now)]
                };
                var storeCheck = EvaluateQwenStoreIntegrity(before, withMetadata);
                Check(storeCheck.Accepted && storeCheck.ImmutablePayloadUnchanged &&
                    storeCheck.RuntimeMetadataAfter.SequenceEqual([metadata]),
                    "A precisely identified runtime metadata addition was not logged and accepted.");
                var unknown = metadata with { RelativePath = @"metadata\unexpected.json" };
                Check(!EvaluateQwenStoreIntegrity(before, withMetadata with
                    { Files = [.. withMetadata.Files, unknown] }).Accepted,
                    "An unknown runtime file was accepted.");
                Check(!EvaluateQwenStoreIntegrity(before, before with
                    { Files = before.Files.Skip(1).ToArray() }).ImmutablePayloadUnchanged,
                    "A removed immutable file was accepted.");
                var changed = before.Files[0] with { Sha256 = new string('0', 64) };
                Check(!EvaluateQwenStoreIntegrity(before, before with
                    { Files = [changed, .. before.Files.Skip(1)] }).ImmutablePayloadUnchanged,
                    "A changed immutable file was accepted.");
                Check(!EvaluateQwenStoreIntegrity(before, withMetadata with
                    { Files = [.. before.Files, metadata with { Sha256 = new string('0', 64) }] }).Accepted,
                    "Runtime metadata with unverified content was accepted.");
            }
            finally { _qwenCandidate = selected; }

            var stopped = new QwenCleanupState(true, true, true, true, true, []);
            var busy = stopped with { RunnerPortsFree = false, ActiveListenerPorts = [38531] };
            var immediate = WaitForQwenCleanupAsync(() => stopped,
                TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(5)).GetAwaiter().GetResult();
            Check(immediate.State.Complete, "Immediate runner cleanup failed.");
            var observations = 0;
            var delayed = WaitForQwenCleanupAsync(() => ++observations < 3 ? busy : stopped,
                TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(10)).GetAwaiter().GetResult();
            Check(delayed.State.Complete && observations == 3 && delayed.WaitMilliseconds > 0,
                "Delayed runner cleanup did not wait for the listener.");
            var persistent = WaitForQwenCleanupAsync(() => busy,
                TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(5)).GetAwaiter().GetResult();
            Check(!persistent.State.Complete && persistent.State.ActiveListenerPorts.Contains(38531),
                "A persistent or foreign listener did not block cleanup.");
        }
        finally
        {
            if (Directory.Exists(temporaryRoot))
                Directory.Delete(temporaryRoot, recursive: true);
        }

        return assertions;
    }

    private static void CheckThrows<TException>(Action action, string message)
        where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new InvalidOperationException(message);
    }

    public static int RunQwen35StoreVerification(string reportPath)
    {
        ValidateOutputPath(reportPath);
        var model = Qwen35SmallModel();
        var (root, modelStore, _) = ValidateQwen35AcceptanceContext();
        ValidateQwenModelStoreOwnership(root, modelStore, model);
        if (!VerifyQwenLocalStore(modelStore, out var verification) || verification is null)
            throw new InvalidDataException("Der Qwen3.5-2B-Acceptance-Store ist nicht vollständig verifiziert.");

        WriteJsonAtomically(reportPath, new
        {
            schema = 1,
            status = "QWEN3.5 2B STORE VERIFIED",
            checkedAt = DateTimeOffset.UtcNow,
            modelId = model.Id,
            modelDigest = model.Digest,
            storeRoot = root,
            modelStore,
            verification
        });
        Console.WriteLine($"QWEN3.5-2B STORE VERIFIED: {verification.VerifiedBlobCount} Blobs, " +
            $"{verification.VerifiedBlobBytes} bytes, manifest {verification.ManifestSha256}.");
        return 0;
    }

    private static string HashFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static QwenStoreSnapshot CaptureQwenStoreSnapshot(string modelStore, string ownershipPath)
    {
        if (!Directory.Exists(modelStore))
            throw new DirectoryNotFoundException("Der externe Modellstore fehlt.");
        EnsureNoReparsePoints(modelStore);
        EnsureNoReparsePoints(ownershipPath);
        if (!File.Exists(ownershipPath) || new FileInfo(ownershipPath).Length is <= 0 or > 65536)
            throw new InvalidDataException("Die externe Store-Ownership fehlt oder ist ungültig.");

        var directories = new List<QwenStoreDirectorySnapshot>();
        var files = new List<QwenStoreFileSnapshot>();
        var rootInfo = new DirectoryInfo(modelStore);
        directories.Add(new("", File.GetAttributes(modelStore), rootInfo.CreationTimeUtc,
            rootInfo.LastWriteTimeUtc));
        void Visit(string directory)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Der externe Modellstore enthält einen nicht freigegebenen Reparse-Point.");
                var relativePath = Path.GetRelativePath(modelStore, path);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    var info = new DirectoryInfo(path);
                    directories.Add(new(relativePath, attributes, info.CreationTimeUtc,
                        info.LastWriteTimeUtc));
                    Visit(path);
                }
                else
                {
                    var info = new FileInfo(path);
                    var attributesBefore = File.GetAttributes(path);
                    var lengthBefore = info.Length;
                    var creationBefore = info.CreationTimeUtc;
                    var writeBefore = info.LastWriteTimeUtc;
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    var hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
                    info.Refresh();
                    if (stream.Length != lengthBefore || info.Length != lengthBefore ||
                        File.GetAttributes(path) != attributesBefore ||
                        info.CreationTimeUtc != creationBefore || info.LastWriteTimeUtc != writeBefore)
                        throw new IOException("Eine Modellstore-Datei änderte sich während der Snapshot-Erfassung.");
                    files.Add(new(relativePath, attributesBefore, lengthBefore, creationBefore,
                        writeBefore, hash));
                }
            }
        }

        Visit(modelStore);
        using var ownershipStream = new FileStream(ownershipPath, FileMode.Open, FileAccess.Read,
            FileShare.Read);
        if (ownershipStream.Length is <= 0 or > 65536)
            throw new InvalidDataException("Die externe Store-Ownership fehlt oder ist ungültig.");
        var ownershipInfo = new FileInfo(ownershipPath);
        var directoryArray = directories.OrderBy(directory => directory.RelativePath,
            StringComparer.Ordinal).ToArray();
        var fileArray = files.OrderBy(file => file.RelativePath, StringComparer.Ordinal).ToArray();
        var ownershipAttributes = File.GetAttributes(ownershipPath);
        var ownershipCreation = ownershipInfo.CreationTimeUtc;
        var ownershipWrite = ownershipInfo.LastWriteTimeUtc;
        var ownershipLength = ownershipStream.Length;
        var ownershipHash = Convert.ToHexString(SHA256.HashData(ownershipStream)).ToLowerInvariant();
        ownershipInfo.Refresh();
        if (ownershipInfo.Length != ownershipLength ||
            File.GetAttributes(ownershipPath) != ownershipAttributes ||
            ownershipInfo.CreationTimeUtc != ownershipCreation ||
            ownershipInfo.LastWriteTimeUtc != ownershipWrite)
            throw new IOException("Die Store-Ownership änderte sich während der Snapshot-Erfassung.");
        var totalBytes = checked(fileArray.Sum(file => file.Length) + ownershipLength);
        var snapshotContent = JsonSerializer.SerializeToUtf8Bytes(new
        {
            directories = directoryArray,
            files = fileArray,
            ownershipAttributes,
            ownershipLength,
            ownershipCreation,
            ownershipWrite,
            ownershipHash
        }, FabricJson.Options);
        return new(directoryArray,
            fileArray, ownershipAttributes, ownershipLength, ownershipCreation, ownershipWrite,
            ownershipHash, fileArray.Length + 1, directoryArray.Length, totalBytes,
            HashBytes(snapshotContent));
    }

    private static bool StoreSnapshotsEqual(QwenStoreSnapshot before, QwenStoreSnapshot after) =>
        before.Directories.SequenceEqual(after.Directories) &&
        before.Files.SequenceEqual(after.Files) &&
        before.OwnershipAttributes == after.OwnershipAttributes &&
        before.OwnershipLength == after.OwnershipLength &&
        before.OwnershipCreationTimeUtc == after.OwnershipCreationTimeUtc &&
        before.OwnershipLastWriteTimeUtc == after.OwnershipLastWriteTimeUtc &&
        before.OwnershipSha256.Equals(after.OwnershipSha256, StringComparison.Ordinal) &&
        before.FileCount == after.FileCount &&
        before.DirectoryCount == after.DirectoryCount &&
        before.TotalBytes == after.TotalBytes &&
        before.SnapshotSha256.Equals(after.SnapshotSha256, StringComparison.Ordinal);

    private static QwenStoreIntegrity EvaluateQwenStoreIntegrity(QwenStoreSnapshot before,
        QwenStoreSnapshot after)
    {
        if (_qwenCandidate != Qwen4B)
        {
            var equal = StoreSnapshotsEqual(before, after);
            return new(equal, equal, equal, [], [], equal ? null : "OLLAMA MUTATED REFERENCED MODEL STORE");
        }

        var known = new Dictionary<string, (long Size, string Hash)>(StringComparer.Ordinal)
        {
            [@"metadata\sha256-a9d0a3e1d8c91732a3812becd31f8d4a8ff57414903f226306069f0437e2ac50.json"] =
                (10227, "4b6294ef68f382890259cc45f21be2db5fa84ac6c8e689460e8c84eff829eade"),
            [@"metadata\sha256-e56a899b1540860385465756dd308c84417410b94dbc1c380adffd20a921ca60.json"] =
                (1212, "890dda14735d5d6f5921f0a313757e2ff9d37ccf68c2eb95c1067e5bbbb9d2a5")
        };
        var beforeMetadata = before.Files.Where(file => known.ContainsKey(file.RelativePath)).ToArray();
        var afterMetadata = after.Files.Where(file => known.ContainsKey(file.RelativePath)).ToArray();
        var beforePayload = before.Files.Where(file => !known.ContainsKey(file.RelativePath)).ToArray();
        var afterPayload = after.Files.Where(file => !known.ContainsKey(file.RelativePath)).ToArray();
        var afterByPath = afterPayload.ToDictionary(file => file.RelativePath, StringComparer.Ordinal);
        var payloadUnchanged = beforePayload.All(file => afterByPath.TryGetValue(file.RelativePath, out var current) &&
                current == file) &&
            before.OwnershipAttributes == after.OwnershipAttributes &&
            before.OwnershipLength == after.OwnershipLength &&
            before.OwnershipCreationTimeUtc == after.OwnershipCreationTimeUtc &&
            before.OwnershipLastWriteTimeUtc == after.OwnershipLastWriteTimeUtc &&
            before.OwnershipSha256 == after.OwnershipSha256;
        var metadataValid = beforeMetadata.Concat(afterMetadata).All(file =>
            known.TryGetValue(file.RelativePath, out var expected) &&
            file.Length == expected.Size && file.Sha256 == expected.Hash) &&
            beforeMetadata.All(file => afterMetadata.Contains(file)) &&
            !beforePayload.Concat(afterPayload).Any(file =>
                file.RelativePath.StartsWith(@"metadata\", StringComparison.Ordinal)) &&
            afterPayload.Length == beforePayload.Length;
        var oldDirectories = before.Directories.ToDictionary(directory => directory.RelativePath, StringComparer.Ordinal);
        var newDirectories = after.Directories.ToDictionary(directory => directory.RelativePath, StringComparer.Ordinal);
        var metadataAdded = afterMetadata.Length > beforeMetadata.Length;
        var directoriesValid = oldDirectories.All(pair =>
            newDirectories.TryGetValue(pair.Key, out var current) &&
            (current == pair.Value ||
             metadataAdded && (pair.Key is "" or "metadata") &&
             current.Attributes == pair.Value.Attributes &&
             current.CreationTimeUtc == pair.Value.CreationTimeUtc)) &&
            newDirectories.Keys.Except(oldDirectories.Keys, StringComparer.Ordinal)
                .All(path => metadataAdded && path == "metadata");
        metadataValid &= directoriesValid;
        var accepted = payloadUnchanged && metadataValid;
        return new(payloadUnchanged, metadataValid, accepted, beforeMetadata, afterMetadata,
            !payloadUnchanged ? "OLLAMA MUTATED IMMUTABLE MODEL PAYLOAD" :
            !metadataValid ? "UNQUALIFIED MODEL STORE MUTATION" : null);
    }

    private sealed record QwenCleanupState(bool RuntimeStopped, bool RunnersStopped,
        bool RuntimePortFree, bool RunnerPortsFree, bool LeaseRemoved, int[] ActiveListenerPorts)
    {
        public bool Complete => RuntimeStopped && RunnersStopped && RuntimePortFree &&
            RunnerPortsFree && LeaseRemoved;
    }

    private static async Task<(QwenCleanupState State, double WaitMilliseconds)> WaitForQwenCleanupAsync(
        Func<QwenCleanupState> observe, TimeSpan budget, TimeSpan interval)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var state = observe();
            if (state.Complete || clock.Elapsed >= budget)
                return (state, clock.Elapsed.TotalMilliseconds);
            var remaining = budget - clock.Elapsed;
            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining < interval ? remaining : interval).ConfigureAwait(false);
        }
    }

    private static string HashBytes(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static int? ReadProcessExitCode(int? processId)
    {
        if (processId is not { } id) return null;
        try
        {
            using var process = Process.GetProcessById(id);
            return process.HasExited ? process.ExitCode : null;
        }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (Win32Exception) { return null; }
    }

    private static string QwenAttemptPath(string root, string fileName) => Path.Combine(root, fileName);

    private static void MarkQwenAttempt(string root, string fileName, string operation)
    {
        var path = QwenAttemptPath(root, fileName);
        if (File.Exists(path))
            throw new InvalidOperationException($"Der Qwen3.5-2B-Schritt {operation} wurde bereits gestartet; kein Retry.");
        WriteJsonAtomically(path, new
        {
            modelId = Qwen35SmallId,
            manifestDigest = Qwen35SmallManifestDigest,
            operation,
            startedAt = DateTimeOffset.UtcNow
        });
    }

    private static void ValidateQwenModelStoreOwnership(string root, string modelStore, FabricModel model)
    {
        var ownerPath = AetherLocalAiStoreContract.StoreOwnershipPath;
        if (!File.Exists(ownerPath) || new FileInfo(ownerPath).Length is <= 0 or > 65536)
            throw new InvalidDataException("Der Qwen-Acceptance-Store hat keinen AETHER-Herkunftsnachweis.");
        using var ownerStream = new FileStream(ownerPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (AetherLocalAiStoreContract.IsExternalReadOnlyModelStore &&
            !HashFile(ownerPath).Equals(
                NormalizeSha256(AetherLocalAiStoreContract.ExpectedStoreIdentity),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Die Qwen-Store-Ownership stimmt nicht mit der gepinnten Store-Identität überein.");
        using var owner = JsonDocument.Parse(ownerStream, new JsonDocumentOptions { MaxDepth = 8 });
        var data = owner.RootElement;
        var models = data.GetProperty("models").EnumerateArray().ToArray();
        if (data.GetProperty("schema").GetInt32() != 1 ||
            !PathEquals(data.GetProperty("modelStorePath").GetString()!, modelStore) ||
            models.Length != 1 || models[0].GetProperty("modelId").GetString() != model.Id ||
            !string.Equals(models[0].GetProperty("digest").GetString(), model.Digest,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("AETHER-Herkunftsnachweis stimmt nicht mit dem Qwen-Kandidaten überein.");
    }

    private static async Task PullQwenModelOnceAsync(Uri endpoint, List<string> statuses,
        CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint, "api/pull"))
        {
            Content = JsonContent.Create(new { model = Qwen35SmallId, stream = true })
        };
        using var response = await Qwen35LocalClient.SendAsync(request,
            HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if ((int)response.StatusCode is >= 300 and < 400)
            throw new InvalidDataException("Der isolierte Ollama-Pull wurde umgeleitet.");
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != "application/x-ndjson")
            throw new InvalidDataException("Ollama-Pull lieferte keinen NDJSON-Fortschrittsstream.");
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var sawSuccess = false;
        while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var status = JsonDocument.Parse(line);
            var root = status.RootElement;
            if (root.TryGetProperty("error", out var error))
                throw new InvalidDataException("Ollama-Pull-Fehler: " + error.GetString());
            if (root.TryGetProperty("status", out var value) && value.GetString() is { } message)
            {
                Console.WriteLine("QWEN DOWNLOAD: " + message);
                statuses.Add(message);
                sawSuccess |= message.Equals("success", StringComparison.OrdinalIgnoreCase);
            }
        }
        if (!sawSuccess)
            throw new InvalidDataException("Der einmalige Qwen-Pull endete ohne success-Abschluss.");
    }

    private static async Task<string> ReadAndCheckQwenOllamaVersionAsync(
        CompatibleInferenceProvider provider, CancellationToken token, string expectedVersion = Qwen35OllamaVersion)
    {
        var version = await provider.ReadOllamaVersionAsync(token).ConfigureAwait(false);
        if (!string.Equals(version.TrimStart('v'), expectedVersion, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"RUNTIME VERSION REVIEW REQUIRED: erwartet Ollama {expectedVersion}, gefunden {version}.");
        return version;
    }

    public static async Task<int> RunQwen35SmallTierDownloadAsync(string reportPath)
    {
        ValidateOutputPath(reportPath);
        var started = DateTimeOffset.UtcNow;
        var model = Qwen35SmallModel();
        var (root, modelStore, endpoint) = ValidateQwen35AcceptanceContext();
        EnsureQwenReadOnlyStoreMode("download");
        var remoteManifestDigest = (string?)null;
        var runtimeVersion = (string?)null;
        var pid = (int?)null;
        var pullRequestCount = 0;
        var pullStatuses = new List<string>();
        var storeVerification = (Qwen35StoreVerification?)null;
        var failure = (string?)null;
        var failureClass = (string?)null;
        var runtimeCleanupVerified = false;
        var runtimeStarted = false;
        ProviderSmokeResources? resourcesBeforeDownload = null;
        var diagnostics = new FabricRunDiagnostics();
        LocalOllamaRuntime? runtime = null;
        CompatibleInferenceProvider? bootstrap = null;

        try
        {
            EnsureQwenNoExternalOllamaOrAetherRuntime(endpoint, root);
            _ = await ReadAndValidateQwenRegistryManifestAsync(CancellationToken.None).ConfigureAwait(false);
            remoteManifestDigest = Qwen35SmallManifestDigest;
            EnsureQwenAcceptanceOwnership(root, modelStore, model);
            if (VerifyQwenLocalStore(modelStore, out storeVerification))
            {
                Console.WriteLine("QWEN3.5-2B-STORE: bereits vollständig verifiziert; Download übersprungen.");
            }
            else
            {
                var attemptPath = QwenAttemptPath(root, Qwen35PullAttemptFileName);
                if (File.Exists(attemptPath))
                    throw new InvalidOperationException("Ein früherer Qwen-Pull wurde bereits begonnen; kein erneuter Download.");
                using var resourceGate = new SemaphoreSlim(1, 1);
                resourcesBeforeDownload = await CaptureSmokeResourcesAsync(new NativeMetrics(),
                    resourceGate, CancellationToken.None).ConfigureAwait(false);
                if (resourcesBeforeDownload.FreeRamBytes is null ||
                    resourcesBeforeDownload.FreeRamBytes < (8L << 30) + Qwen35SmallPackageBytes ||
                    (resourcesBeforeDownload.Gpu is not null &&
                     (resourcesBeforeDownload.FreeVramBytes is null ||
                      resourcesBeforeDownload.FreeVramBytes < (2L << 30) + Qwen35SmallPackageBytes)) ||
                    new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace < Qwen35SmallPackageBytes)
                    throw new InvalidOperationException("RUNTIME RESOURCE BLOCKED: RAM-Reserve oder Acceptance-Storeplatz reicht nicht.");

                runtime = new LocalOllamaRuntime(endpoint, root, AetherOllamaExecutable.Find,
                    AetherOllamaExecutable.ReadSignatureAsync);
                bootstrap = new CompatibleInferenceProvider("aether.qwen35.download.bootstrap",
                    FabricProviderKind.Ollama, endpoint);
                var actualEndpoint = await runtime.EnsureAvailableAsync(bootstrap, model, diagnostics,
                    CancellationToken.None).ConfigureAwait(false);
                runtimeStarted = diagnostics.RuntimeStartedByAether == true;
                if (actualEndpoint != endpoint || diagnostics.RuntimeStartedByAether != true ||
                    diagnostics.RuntimeStoreVerified != true ||
                    diagnostics.RuntimeProcessId is not { } runtimePid ||
                    !LocalOllamaRuntime.IsListenerOwnedBy(actualEndpoint.Port, runtimePid))
                    throw new InvalidDataException("Der Download besitzt keinen eindeutigen AETHER-Runtime-Lease.");
                runtimeStarted = true;
                pid = runtimePid;
                using var versionProvider = new CompatibleInferenceProvider("aether.qwen35.download.version",
                    FabricProviderKind.Ollama, actualEndpoint);
                runtimeVersion = await ReadAndCheckQwenOllamaVersionAsync(versionProvider,
                    CancellationToken.None).ConfigureAwait(false);
                MarkQwenAttempt(root, Qwen35PullAttemptFileName, "single-pull");
                pullRequestCount = 1;
                using var pullTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
                await PullQwenModelOnceAsync(actualEndpoint, pullStatuses, pullTimeout.Token).ConfigureAwait(false);
                if (!VerifyQwenLocalStore(modelStore, out storeVerification))
                    throw new InvalidDataException("Der Qwen-Pull meldete Erfolg, aber Manifest oder Modellblobs fehlen.");
            }
        }
        catch (Exception ex)
        {
            failure = DescribeFailure(ex);
            failureClass = ex is InvalidOperationException &&
                ex.Message.StartsWith("RUNTIME VERSION REVIEW REQUIRED", StringComparison.Ordinal)
                ? "RUNTIME VERSION REVIEW REQUIRED"
                : ex.GetType().Name;
            Console.Error.WriteLine("QWEN3.5-2B DOWNLOAD BLOCKED: " + failure);
        }
        finally
        {
            if (runtimeStarted || diagnostics.RuntimeStartedByAether == true)
            {
                try
                {
                    await LocalOllamaRuntime.StopOwnedAsync(diagnostics).ConfigureAwait(false);
                    bootstrap?.Dispose();
                    var leaseRemoved = !File.Exists(Path.Combine(root,
                        AetherLocalAiStoreContract.RuntimeLeaseFileName));
                    var listenerStopped = !IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                        .Any(listener => listener.Port == endpoint.Port);
                    var processStopped = IsProcessStopped(pid);
                    runtimeCleanupVerified = leaseRemoved && listenerStopped && processStopped;
                    if (!runtimeCleanupVerified)
                        failure ??= "AETHER Runtime, Listener oder Lease wurden nach dem Download nicht sauber beendet.";
                }
                catch (Exception ex)
                {
                    failure ??= "CleanupFailure: " + DescribeFailure(ex);
                }
            }
            else
            {
                bootstrap?.Dispose();
                runtimeCleanupVerified = !File.Exists(Path.Combine(root,
                        AetherLocalAiStoreContract.RuntimeLeaseFileName)) &&
                    !IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                        .Any(listener => listener.Port == endpoint.Port);
            }
        }

        var status = failure is null && storeVerification is not null && runtimeCleanupVerified
            ? "QWEN3.5 2B STORE VERIFIED"
            : "QWEN3.5 2B TECHNICALLY BLOCKED";
        WriteJsonAtomically(reportPath, new
        {
            schema = 1,
            status,
            failureClass,
            failure,
            startedAt = started,
            completedAt = DateTimeOffset.UtcNow,
            modelId = model.Id,
            publisher = "Qwen",
            revision = "2b",
            architecture = "Qwen3_5ForConditionalGeneration",
            ollamaRunner = "llamacpp",
            format = "gguf",
            parameterCount = "2B",
            quantization = "Q8_0",
            nativeContextTokens = 262144,
            aetherContextTokens = 8192,
            manifestUri = Qwen35SmallManifestUri,
            manifestDigest = remoteManifestDigest,
            packageBytes = Qwen35SmallPackageBytes,
            packageGiB = Qwen35SmallPackageBytes / 1073741824d,
            schedulerMemoryFloorBytes = Qwen35SmallPackageBytes,
            schedulerMemoryFloorNote = "Verified package bytes, not a measured peak-memory requirement.",
            layers = Qwen35SmallLayers,
            configurationDigest = Qwen35SmallConfigDigest,
            template = storeVerification?.Template,
            defaultParameters = storeVerification?.Parameters,
            license = "Apache-2.0",
            licenseLayerDigest = Qwen35SmallLicenseDigest,
            licenseSha256 = storeVerification?.LicenseSha256,
            apacheLicenseFound = storeVerification?.ApacheLicenseFound,
            runtimeVersion,
            pullRequestCount,
            pullStatuses,
            storeVerification,
            resourcesBeforeDownload,
            operatingSystem = Environment.OSVersion.VersionString,
            processorCount = Environment.ProcessorCount,
            runtimeStartedByAether = diagnostics.RuntimeStartedByAether == true,
            runtimeExecutablePath = diagnostics.RuntimeExecutablePath,
            runtimeProcessId = pid,
            runtimeExitCode = ReadProcessExitCode(pid),
            runtimeCleanupVerified
        });
        return status == "QWEN3.5 2B STORE VERIFIED" ? 0 : 1;
    }

    public static async Task<int> RunQwen35SmallTierProviderSmokeAsync(
        string inventoryReportPath, string reportPath)
    {
        ValidateOutputPath(inventoryReportPath);
        ValidateOutputPath(reportPath);
        if (PathEquals(inventoryReportPath, reportPath))
            throw new ArgumentException("Inventory- und Provider-Smoke benötigen getrennte Ergebnisdateien.");
        var started = DateTimeOffset.UtcNow;
        var model = Qwen35SmallModel();
        var (root, modelStore, endpoint) = ValidateQwen35AcceptanceContext();
        var currentPhase = "Preflight";
        var failure = (string?)null;
        var failureClass = (string?)null;
        var version = (string?)null;
        var runtimeStarted = false;
        var runtimeCleanupVerified = false;
        var inventoryVerified = false;
        var inventoryStatus = "NOT RUN";
        var actualDigest = (string?)null;
        var inventoryCompletedAt = (DateTimeOffset?)null;
        var modelResidentBefore = false;
        var modelResidentAfter = false;
        var expectedAnswerRecognized = false;
        var formatFieldSent = false;
        var requestCount = 0;
        var firstTokenAt = (DateTimeOffset?)null;
        var completedAt = (DateTimeOffset?)null;
        var pid = (int?)null;
        var diagnostics = new FabricRunDiagnostics();
        var metrics = new NativeMetrics();
        using var resourceGate = new SemaphoreSlim(1, 1);
        ProviderSmokeResources? resourcesBefore = null;
        ProviderSmokeResources? resourcesAtFirstToken = null;
        ProviderSmokeResources? resourcesAtCompletion = null;
        RuntimeSnapshotCapture? runnerAtFirstToken = null;
        RuntimeSnapshotCapture? runnerAtCompletion = null;
        RuntimeSnapshotCapture? runnerAtFailure = null;
        int? runnerPortAtFirstToken = null;
        int? runnerPortAtCompletion = null;
        int? runnerPortAtFailure = null;
        string? runnerHealthAtFailure = null;
        bool? runnerAliveAtFirstToken = null;
        bool? runnerAliveAtCompletion = null;
        bool? runnerListeningAtFirstToken = null;
        bool? runnerListeningAtCompletion = null;
        int[] runnerProcessIds = [];
        Task<ProviderSmokeResources>? firstResourceTask = null;
        Task<ProviderSmokeResources>? finalResourceTask = null;
        Task<RuntimeSnapshotCapture>? firstRunnerTask = null;
        Task<RuntimeSnapshotCapture>? finalRunnerTask = null;
        FabricResponse? response = null;
        LocalOllamaRuntime? runtime = null;
        CompatibleInferenceProvider? bootstrap = null;
        CompatibleInferenceProvider? provider = null;
        Qwen35StoreVerification? storeVerification = null;
        QwenStoreSnapshot? storeSnapshotBefore = null;
        QwenStoreSnapshot? storeSnapshotAfter = null;
        bool? storeUnchanged = null;
        LocalOllamaRuntimeOutput? runtimeOutput = null;
        var phases = new Dictionary<string, ProviderSmokePhase>(StringComparer.Ordinal);
        void SetInstant(string name, DateTimeOffset at, string result, string? evidence = null) =>
            phases[name] = new(at, at, 0, result, evidence);
        void SetFromTiming(string name, FabricPhaseTiming timing) =>
            phases[name] = new(timing.StartedAt, timing.CompletedAt,
                timing.DurationMilliseconds, timing.Result);

        try
        {
            EnsureQwenNoExternalOllamaOrAetherRuntime(endpoint, root);
            ValidateQwenModelStoreOwnership(root, modelStore, model);
            if (!VerifyQwenLocalStore(modelStore, out storeVerification))
                throw new InvalidDataException("Der Qwen-Store ist vor dem Provider-Smoke nicht vollständig verifiziert.");
            if (AetherLocalAiStoreContract.IsExternalReadOnlyModelStore)
                storeSnapshotBefore = CaptureQwenStoreSnapshot(modelStore,
                    AetherLocalAiStoreContract.StoreOwnershipPath);
            MarkQwenAttempt(root, Qwen35InventoryAttemptFileName, "single-inventory-smoke");
            currentPhase = "ResourcesBeforeLoad";
            resourcesBefore = await CaptureSmokeResourcesAsync(metrics, resourceGate,
                CancellationToken.None).ConfigureAwait(false);
            if (resourcesBefore.FreeRamBytes is null)
                throw new InvalidDataException("Freier RAM konnte vor dem Provider-Smoke nicht gemessen werden.");

            runtime = new LocalOllamaRuntime(endpoint, root, AetherOllamaExecutable.Find,
                AetherOllamaExecutable.ReadSignatureAsync, captureProcessOutput: true,
                enableDebugLogging: true, modelStorePath: modelStore,
                storeOwnershipPath: AetherLocalAiStoreContract.StoreOwnershipPath,
                modelStoreAccess: AetherLocalAiStoreContract.ModelStoreAccess,
                runId: AetherLocalAiStoreContract.RunId,
                expectedStoreIdentity: AetherLocalAiStoreContract.ExpectedStoreIdentity);
            bootstrap = new CompatibleInferenceProvider("aether.qwen35.provider.bootstrap",
                FabricProviderKind.Ollama, endpoint);
            currentPhase = "RuntimeStart";
            var actualEndpoint = await runtime.EnsureAvailableAsync(bootstrap, model, diagnostics,
                CancellationToken.None).ConfigureAwait(false);
            if (actualEndpoint != endpoint || diagnostics.RuntimeStartedByAether != true ||
                diagnostics.RuntimeStoreVerified != true ||
                diagnostics.RuntimeProcessId is not { } runtimePid ||
                !LocalOllamaRuntime.IsListenerOwnedBy(actualEndpoint.Port, runtimePid))
                throw new InvalidDataException("Der Provider-Smoke besitzt keinen eindeutigen AETHER-Runtime-Lease.");
            runtimeStarted = true;
            pid = runtimePid;
            SetFromTiming("RuntimeStartRequested", diagnostics.RuntimeStartRequested);
            SetFromTiming("RuntimeProcessStarted", diagnostics.RuntimeProcessStarted);
            SetFromTiming("ListenerReady", diagnostics.ListenerReady);
            provider = new CompatibleInferenceProvider("aether.qwen35.provider",
                FabricProviderKind.Ollama, actualEndpoint,
                runtimePolicy: AetherModelRuntimePolicy.Default);

            currentPhase = "OllamaVersion";
            version = await ReadAndCheckQwenOllamaVersionAsync(provider,
                CancellationToken.None).ConfigureAwait(false);
            SetInstant("OllamaVersion", DateTimeOffset.UtcNow, "Passed", version);
            var inventoryStartedAt = DateTimeOffset.UtcNow;
            currentPhase = "Inventory";
            await provider.CheckModelAsync(model, CancellationToken.None).ConfigureAwait(false);
            if (provider.LastInventory is not { Reachable: true, Found: true } inventory ||
                !string.Equals(inventory.ActualDigest, model.Digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Der Provider-Smoke konnte das gepinnte Modell-Digest nicht bestätigen.");
            inventoryVerified = true;
            actualDigest = inventory.ActualDigest;
            inventoryStatus = "PASSED";
            inventoryCompletedAt = DateTimeOffset.UtcNow;
            phases["InventoryVerified"] = FabricPhaseTimingRecord(inventoryStartedAt,
                inventoryCompletedAt.Value, "Passed", "one GET /api/tags; exact model digest");
            var residentCheckStarted = DateTimeOffset.UtcNow;
            currentPhase = "ModelResidentBeforeInference";
            modelResidentBefore = await provider.IsLoadedAsync(model, CancellationToken.None)
                .ConfigureAwait(false);
            phases["ModelResidentBeforeInference"] = FabricPhaseTimingRecord(residentCheckStarted,
                DateTimeOffset.UtcNow, modelResidentBefore ? "AlreadyResident" : "NotResident");
            if (modelResidentBefore)
                throw new InvalidDataException("Qwen3.5 war vor dem einzigen Provider-Request bereits resident.");

            MarkQwenAttempt(root, Qwen35ProviderAttemptFileName, "one-minimal-provider-request");
            currentPhase = "Inference";
            const string prompt = "Antworte ausschließlich mit dem Wort AETHER.";
            const string systemInstruction = "Gib eine kurze Textantwort. Verwende keine Werkzeuge.";
            const int contextTokens = 512;
            const int maximumOutputTokens = 8;
            var request = new FabricRequest(1, Guid.NewGuid(), "provider-smoke", "de",
                prompt, PlatformJson.TextHash("aether-qwen35-2b-provider-smoke/v1\n" + prompt),
                model.Id, contextTokens, maximumOutputTokens, 60, DataClassification.Normal)
            {
                ObserveInferenceMilestone = (milestone, at) =>
                {
                    if (milestone == FabricInferenceMilestone.RequestSent)
                    {
                        requestCount++;
                        SetInstant("InferenceRequestSent", at, "Sent");
                        phases["ModelLoadRequested"] = new(at, null, null,
                            "GenerateRequestMayLoadModel", "no separate model-load request");
                    }
                    else if (milestone == FabricInferenceMilestone.FirstTokenReceived)
                    {
                        firstTokenAt = at;
                        SetInstant("FirstTokenReceived", at, "Passed");
                        phases["TokenizePhaseReached"] = FabricPhaseTimingRecord(
                            phases["InferenceRequestSent"].StartedAt!.Value, at,
                            "ReachedByFirstToken", "tokenizer is internal to the Ollama runner");
                        firstResourceTask = CaptureSmokeResourcesAsync(metrics, resourceGate,
                            CancellationToken.None);
                        firstRunnerTask = CaptureRuntimeProcessSnapshotAsync(runtimePid,
                            actualEndpoint.Port, null);
                    }
                    else if (milestone == FabricInferenceMilestone.LastTokenReceived)
                        SetInstant("LastTokenReceived", at, "Passed");
                    else if (milestone == FabricInferenceMilestone.Completed)
                    {
                        completedAt = at;
                        SetInstant("InferenceCompleted", at, "Passed");
                        if (phases["InferenceRequestSent"].StartedAt is { } sentAt)
                            phases["Generation"] = FabricPhaseTimingRecord(sentAt, at, "Completed");
                        finalResourceTask = CaptureSmokeResourcesAsync(metrics, resourceGate,
                            CancellationToken.None);
                        finalRunnerTask = CaptureRuntimeProcessSnapshotAsync(runtimePid,
                            actualEndpoint.Port, null);
                    }
                }
            };
            response = await provider.InferDiagnosticAsync(model, request, systemInstruction,
                OllamaDiagnosticFormatMode.None, CancellationToken.None,
                inventoryAlreadyVerified: true).ConfigureAwait(false);
            if (firstResourceTask is not null)
                resourcesAtFirstToken = await firstResourceTask.ConfigureAwait(false);
            if (finalResourceTask is not null)
                resourcesAtCompletion = await finalResourceTask.ConfigureAwait(false);
            if (firstRunnerTask is not null)
                runnerAtFirstToken = await firstRunnerTask.ConfigureAwait(false);
            if (finalRunnerTask is not null)
                runnerAtCompletion = await finalRunnerTask.ConfigureAwait(false);

            runnerPortAtFirstToken = ReadRunnerPort(runnerAtFirstToken?.Snapshot);
            runnerPortAtCompletion = ReadRunnerPort(runnerAtCompletion?.Snapshot);
            runnerAliveAtFirstToken = IsRunnerAliveAtSnapshot(runnerAtFirstToken?.Snapshot, firstTokenAt);
            runnerAliveAtCompletion = IsRunnerAliveAtSnapshot(runnerAtCompletion?.Snapshot, completedAt);
            runnerListeningAtFirstToken = runnerPortAtFirstToken is { } firstPort &&
                runnerAtFirstToken?.Snapshot is { } firstSnapshot &&
                HasRunnerListener(firstSnapshot, firstPort);
            runnerListeningAtCompletion = runnerPortAtCompletion is { } completionPort &&
                runnerAtCompletion?.Snapshot is { } completionSnapshot &&
                HasRunnerListener(completionSnapshot, completionPort);
            formatFieldSent = provider.LastInferenceRequestDiagnostic?.FormatSha256 is not null ||
                provider.LastInferenceRequestDiagnostic?.FormatMode != nameof(OllamaDiagnosticFormatMode.None);
            modelResidentAfter = await provider.IsLoadedAsync(model, CancellationToken.None)
                .ConfigureAwait(false);
            expectedAnswerRecognized = response.ModelId == model.Id &&
                response.Json.Length is > 0 and <= 128 &&
                response.Json.Contains("AETHER", StringComparison.OrdinalIgnoreCase);
            if (requestCount != 1)
            {
                failureClass = "StreamContractBlocked";
                throw new InvalidDataException("Der Provider-Smoke sendete nicht exakt einen Generate-Request.");
            }
            if (formatFieldSent)
            {
                failureClass = "StreamContractBlocked";
                throw new InvalidDataException("Der Provider-Smoke sendete unerwartet ein strukturiertes Format.");
            }
            if (!modelResidentAfter)
            {
                failureClass = "ModelLoadFailed";
                throw new InvalidDataException("Das Qwen-Modell wurde nach dem Generate-Request nicht resident.");
            }
            if (response.FirstTokenSeconds is null || firstTokenAt is null ||
                !phases.ContainsKey("LastTokenReceived") || completedAt is null)
            {
                failureClass = "IncompleteStream";
                throw new InvalidDataException("Der Generate-Stream lieferte keinen vollständigen Token- und Abschlussverlauf.");
            }
            if (runnerPortAtFirstToken is null || runnerPortAtCompletion is null ||
                runnerAliveAtFirstToken != true || runnerAliveAtCompletion != true)
            {
                failureClass = "RunnerExited";
                throw new InvalidDataException("Der Runnerprozess oder sein dynamischer Port wurde nicht an beiden Streammeilensteinen bestätigt.");
            }
            if (runnerListeningAtFirstToken != true || runnerListeningAtCompletion != true)
            {
                failureClass = "RunnerNotListening";
                throw new InvalidDataException("Der Runner-Port war an einem Streammeilenstein nicht im Besitz eines TCP-Listeners.");
            }
            if (!expectedAnswerRecognized || response.ModelId != model.Id)
            {
                failureClass = response.ModelId == model.Id ? "ProviderAnswerNotRecognized" : "ModelIdentityMismatch";
                throw new InvalidDataException("Der Provider meldete kein erkennbares AETHER-Token oder eine falsche Modell-ID.");
            }
        }
        catch (Exception ex)
        {
            failure = DescribeFailure(ex);
            LocalOllamaRuntimeOutput? failureOutput = null;
            if (diagnostics.RuntimeStartedByAether == true && pid is { } failedRuntimePid)
            {
                runnerPortAtFailure = ReadRunnerPort(ex);
                runnerAtFailure = await CaptureRuntimeProcessSnapshotAsync(failedRuntimePid,
                    endpoint.Port, runnerPortAtFailure).ConfigureAwait(false);
                if (runtime is not null)
                {
                    try { failureOutput = await runtime.ReadCapturedOutputAsync().ConfigureAwait(false); }
                    catch (IOException) { }
                    catch (InvalidOperationException) { }
                }
                var observedRunnerPort = runnerPortAtFailure ?? ReadRunnerPort(runnerAtFailure?.Snapshot);
                runnerHealthAtFailure = await ProbeRunnerHealthAsync(
                    runnerAtFailure?.Snapshot, observedRunnerPort).ConfigureAwait(false);
                failureClass ??= ClassifyRunnerFailure(ex, runnerAtFailure?.Snapshot,
                    failureOutput, runnerHealthAtFailure);
            }
            if (failureClass is null && currentPhase == "Inventory")
                failureClass = "InventoryFailure";
            if (failureClass is null && currentPhase == "RuntimeStart")
                failureClass = "RuntimeResourceFailure";
            failureClass ??= ClassifyProviderSmokeFailure(ex, null, "ProviderSmoke");
            Console.Error.WriteLine("QWEN3.5-2B PROVIDER SMOKE BLOCKED: " + failureClass + ": " + failure);
        }
        finally
        {
            provider?.Dispose();
            if (runtimeStarted || diagnostics.RuntimeStartedByAether == true)
            {
                try
                {
                    await LocalOllamaRuntime.StopOwnedAsync(diagnostics).ConfigureAwait(false);
                    var leaseRemoved = !File.Exists(Path.Combine(root,
                        AetherLocalAiStoreContract.RuntimeLeaseFileName));
                    var listenerStopped = !IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                        .Any(listener => listener.Port == endpoint.Port);
                    runnerProcessIds = ReadRunnerProcessIds(runnerAtFirstToken?.Snapshot)
                        .Concat(ReadRunnerProcessIds(runnerAtCompletion?.Snapshot)).Distinct().ToArray();
                    var runnersStopped = runnerProcessIds.All(id => IsProcessStopped(id));
                    runtimeCleanupVerified = leaseRemoved && listenerStopped &&
                        IsProcessStopped(pid) && runnersStopped;
                    if (!runtimeCleanupVerified)
                        failure ??= "AETHER Runtime, Runner, Listener oder Lease wurden nach dem Provider-Smoke nicht sauber beendet.";
                    if (runtime is not null)
                        runtimeOutput = await runtime.ReadCapturedOutputAsync().ConfigureAwait(false);
                }
                catch (Exception ex) { failure ??= "CleanupFailure: " + DescribeFailure(ex); }
            }
            else
                runtimeCleanupVerified = !File.Exists(Path.Combine(root,
                        AetherLocalAiStoreContract.RuntimeLeaseFileName)) &&
                    !IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                        .Any(listener => listener.Port == endpoint.Port);
            bootstrap?.Dispose();
            if (storeSnapshotBefore is not null)
            {
                try
                {
                    storeSnapshotAfter = CaptureQwenStoreSnapshot(modelStore,
                        AetherLocalAiStoreContract.StoreOwnershipPath);
                    storeUnchanged = StoreSnapshotsEqual(storeSnapshotBefore, storeSnapshotAfter);
                    if (storeUnchanged != true)
                    {
                        failureClass = "ReadOnlyStoreChanged";
                        failure = "Der externe ReadOnly-Modellstore wurde während des Laufs verändert.";
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                           InvalidDataException or JsonException)
                {
                    storeUnchanged = false;
                    failureClass = "ReadOnlyStoreVerificationFailed";
                    failure = "Der externe Modellstore konnte nach dem Lauf nicht unverändert verifiziert werden: " +
                        DescribeFailure(ex);
                }
            }
        }

        if (firstResourceTask is not null && resourcesAtFirstToken is null)
            resourcesAtFirstToken = await firstResourceTask.ConfigureAwait(false);
        if (finalResourceTask is not null && resourcesAtCompletion is null)
            resourcesAtCompletion = await finalResourceTask.ConfigureAwait(false);
        if (firstRunnerTask is not null && runnerAtFirstToken is null)
            runnerAtFirstToken = await firstRunnerTask.ConfigureAwait(false);
        if (finalRunnerTask is not null && runnerAtCompletion is null)
            runnerAtCompletion = await finalRunnerTask.ConfigureAwait(false);
        runnerPortAtFirstToken ??= ReadRunnerPort(runnerAtFirstToken?.Snapshot);
        runnerPortAtCompletion ??= ReadRunnerPort(runnerAtCompletion?.Snapshot);
        runnerAliveAtFirstToken ??= IsRunnerAliveAtSnapshot(runnerAtFirstToken?.Snapshot, firstTokenAt);
        runnerAliveAtCompletion ??= IsRunnerAliveAtSnapshot(runnerAtCompletion?.Snapshot, completedAt);
        runnerListeningAtFirstToken ??= runnerPortAtFirstToken is { } resolvedFirstPort &&
            runnerAtFirstToken?.Snapshot is { } resolvedFirstSnapshot &&
            HasRunnerListener(resolvedFirstSnapshot, resolvedFirstPort);
        runnerListeningAtCompletion ??= runnerPortAtCompletion is { } resolvedCompletionPort &&
            runnerAtCompletion?.Snapshot is { } resolvedCompletionSnapshot &&
            HasRunnerListener(resolvedCompletionSnapshot, resolvedCompletionPort);
        var status = failure is null && runtimeCleanupVerified &&
            expectedAnswerRecognized && requestCount == 1
            ? "PASSED"
            : "BLOCKED";
        WriteJsonAtomically(inventoryReportPath, new
        {
            schema = 1,
            status = inventoryStatus == "PASSED" && inventoryVerified ? "PASSED" : "BLOCKED",
            scope = "one explicit GET /api/version and one GET /api/tags; no inference or model load during inventory stage",
            startedAt = started,
            completedAt = inventoryCompletedAt,
            modelId = model.Id,
            modelDigest = model.Digest,
            actualDigest,
            ollamaVersion = version,
            runtimeEndpoint = endpoint.GetLeftPart(UriPartial.Authority),
            runtimeExecutablePath = diagnostics.RuntimeExecutablePath,
            runtimeStartedByAether = diagnostics.RuntimeStartedByAether == true,
            runtimeProcessId = pid,
            runtimeExitCode = ReadProcessExitCode(pid),
            runnerProcessIds,
            runnerExitCodes = runnerProcessIds.Select(id => new
            {
                processId = id,
                exitCode = ReadProcessExitCode(id)
            }).ToArray(),
            modelStoreIntegrityBefore = storeSnapshotBefore,
            modelStoreIntegrityAfter = storeSnapshotAfter,
            modelStoreUnchanged = storeUnchanged,
            storeVerification,
            inventoryPassedBeforeProviderRequest = inventoryVerified,
            providerRequestCountAfterInventory = requestCount,
            combinedRuntimeCleanupVerified = runtimeCleanupVerified,
            failure
        });
        WriteJsonAtomically(reportPath, new
        {
            schema = 1,
            status,
            failureClass,
            failure,
            startedAt = started,
            completedAt = DateTimeOffset.UtcNow,
            modelId = model.Id,
            modelDigest = model.Digest,
            operatingSystem = Environment.OSVersion.VersionString,
            processorCount = Environment.ProcessorCount,
            inventoryStatus,
            inventoryInspectionCount = inventoryVerified ? 1 : 0,
            actualDigest,
            quantization = model.Quantization,
            ollamaVersion = version,
            runtimeEndpoint = endpoint.GetLeftPart(UriPartial.Authority),
            runtimeExecutablePath = diagnostics.RuntimeExecutablePath,
            runtimeStartedByAether = diagnostics.RuntimeStartedByAether == true,
            runtimeProcessId = pid,
            requestCount,
            prompt = "Antworte ausschließlich mit dem Wort AETHER.",
            promptContainsSystemFacts = false,
            formatFieldSent,
            modelLoadSeconds = response?.LoadSeconds,
            firstTokenSeconds = response?.FirstTokenSeconds,
            generationSeconds = response?.GenerationSeconds,
            promptEvaluationSeconds = response?.PromptEvaluationSeconds,
            totalDurationSeconds = response?.TotalDurationSeconds,
            inputTokens = response?.InputTokens,
            outputTokens = response?.OutputTokens,
            doneReason = response?.DoneReason,
            modelResidentBefore,
            modelResidentAfter,
            expectedAnswerRecognized,
            phases,
            resourcesBefore,
            resourcesAtFirstToken,
            resourcesAtCompletion,
            runnerAtFirstToken = runnerAtFirstToken?.Snapshot,
            runnerAtCompletion = runnerAtCompletion?.Snapshot,
            runnerAtFailure = runnerAtFailure?.Snapshot,
            runnerPortAtFirstToken,
            runnerPortAtCompletion,
            runnerPortAtFailure = runnerPortAtFailure ?? ReadRunnerPort(runnerAtFailure?.Snapshot),
            runnerHealthAtFailure,
            runnerAliveAtFirstToken,
            runnerAliveAtCompletion,
            runnerListeningAtFirstToken,
            runnerListeningAtCompletion,
            modelStoreIntegrityBefore = storeSnapshotBefore,
            modelStoreIntegrityAfter = storeSnapshotAfter,
            modelStoreUnchanged = storeUnchanged,
            runtimeOutput = runtimeOutput is { } output ? SummarizeRuntimeOutput(output) : null,
            runtimeProcessStopped = IsProcessStopped(pid),
            runtimeCleanupVerified,
            storeVerification
        });
        return status == "PASSED" ? 0 : 1;
    }

    private static async Task<DateTimeOffset> WaitForQwenModelReadyAsync(
        CompatibleInferenceProvider provider, FabricModel model, Action<DateTimeOffset> ready,
        Action<string> failure, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            using var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            probeTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                if (await provider.IsLoadedAsync(model, probeTimeout.Token).ConfigureAwait(false))
                {
                    var observedAt = DateTimeOffset.UtcNow;
                    ready(observedAt);
                    return observedAt;
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                failure(DateTimeOffset.UtcNow.ToString("O") + " api/ps probe timed out");
            }
            catch (HttpRequestException ex)
            {
                failure(DateTimeOffset.UtcNow.ToString("O") + " " + DescribeFailure(ex));
            }
            await Task.Delay(TimeSpan.FromMilliseconds(500), token).ConfigureAwait(false);
        }
    }

    internal static async Task<FabricResponse> InferQwenGoldenRequestAsync(
        CompatibleInferenceProvider provider, FabricModel model, FabricRequest request,
        CancellationToken token, TimeSpan? coldLoadBudget = null,
        Func<CancellationToken, Task<DateTimeOffset>>? readiness = null)
    {
        if (!provider.IsLoopback || request.Think != false ||
            request.OllamaEndpoint != FabricOllamaEndpoint.Generate)
            throw new InvalidOperationException("Der Qwen-Golden-Request benötigt Loopback, Generate und think=false.");
        return await provider.InferDiagnosticAsync(model, request,
            AetherPromptRegistry.InstructionFor(request.Task, request.Prompt),
            OllamaDiagnosticFormatMode.AetherSchema, token,
            coldLoadTimeout: coldLoadBudget ?? Qwen35ColdLoadBudget,
            waitForModelReady: readiness ?? (readyToken => WaitForQwenModelReadyAsync(provider,
                model, _ => { }, message => Console.Error.WriteLine(message), readyToken)))
            .ConfigureAwait(false);
    }

    private static void ValidateQwenNonThinkingResponse(FabricResponse response)
    {
        static bool HasTag(string text) => Regex.IsMatch(text, @"<\s*/?\s*think\s*>",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        static bool HasTagInJson(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.String => HasTag(value.GetString() ?? ""),
            JsonValueKind.Array => value.EnumerateArray().Any(HasTagInJson),
            JsonValueKind.Object => value.EnumerateObject().Any(item => HasTagInJson(item.Value)),
            _ => false
        };
        var tagged = HasTag(response.Json);
        if (!tagged)
        {
            try
            {
               using var document = JsonDocument.Parse(response.Json);
               tagged = HasTagInJson(document.RootElement);
            }
            catch (JsonException) { }
        }
        if (tagged || response.StreamMetadata is { ThinkingCharacters: > 0 })
            throw new InvalidDataException("Der Non-Thinking-Vertrag wurde verletzt; Thinking-Inhalt wird nicht gespeichert.");
    }

    public static async Task<int> RunQwen35FinalProviderAcceptanceAsync(string reportPath)
    {
        string? runRoot = null;
        var runRootExisted = true;
        try
        {
            runRoot = Path.GetFullPath(AetherLocalAiStoreContract.RootPath);
            runRootExisted = Directory.Exists(runRoot) || File.Exists(runRoot);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("ACCEPTANCE HARNESS FAILED: acceptance profile unavailable: " +
                DescribeFailure(ex));
        }

        try
        {
            return await RunQwen35ControlledColdLoadAsync(reportPath).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                var fullReportPath = Path.GetFullPath(reportPath);
                var relativeReportPath = runRoot is null ? null :
                    Path.GetRelativePath(runRoot, fullReportPath);
                var reportIsUnderRunRoot = relativeReportPath is not null &&
                    relativeReportPath != "." && !Path.IsPathRooted(relativeReportPath) &&
                    relativeReportPath != ".." &&
                    !relativeReportPath.StartsWith(".." + Path.DirectorySeparatorChar,
                        StringComparison.Ordinal);
                if (!runRootExisted && runRoot is not null && reportIsUnderRunRoot &&
                    !File.Exists(fullReportPath) && !Directory.Exists(fullReportPath))
                {
                    Directory.CreateDirectory(runRoot);
                    WriteJsonAtomically(fullReportPath, new
                    {
                        schema = 2,
                        status = "ACCEPTANCE HARNESS FAILED",
                        runId = AetherLocalAiStoreContract.RunId,
                        runRoot,
                        startedAt = DateTimeOffset.UtcNow,
                        completedAt = DateTimeOffset.UtcNow,
                        requestCount = 0,
                        failureStage = "Preflight",
                        failure = DescribeFailure(ex)
                    });
                }
            }
            catch (Exception reportException)
            {
                Console.Error.WriteLine("ACCEPTANCE HARNESS FAILED: preflight report persistence failed: " +
                    DescribeFailure(reportException));
            }
            Console.Error.WriteLine("ACCEPTANCE HARNESS FAILED: " + DescribeFailure(ex));
            return 1;
        }
    }

    public static async Task<int> RunQwen35ControlledColdLoadAsync(string reportPath)
    {
        ValidateOutputPath(reportPath);
        var started = DateTimeOffset.UtcNow;
        var model = Qwen35SmallModel();
        var (root, modelStore, endpoint) = ValidateQwen35AcceptanceContext();
        if (!AetherLocalAiStoreContract.IsExternalReadOnlyModelStore ||
            Directory.Exists(root) || File.Exists(root))
            throw new InvalidDataException("Der kontrollierte Cold-Load benötigt das externe ReadOnly-Profil und einen noch nicht vorhandenen RunRoot.");

        bool? noForeignOllamaBeforeRun = null;
        EnsureQwenNoExternalOllamaOrAetherRuntime(endpoint, root);
        noForeignOllamaBeforeRun = true;
        ValidateQwenModelStoreOwnership(root, modelStore, model);
        if (!VerifyQwenLocalStore(modelStore, out var storeVerification) ||
            storeVerification is null)
            throw new InvalidDataException("STORE INTEGRITY FAILED BEFORE START: Der qualifizierte Modellstore ist nicht vollständig verifiziert.");

        EnsureQwenModelStoreHasNoRunArtifacts(modelStore);

        using var resourceGate = new SemaphoreSlim(1, 1);
        var metrics = new NativeMetrics();
        var resourcesBefore = await CaptureSmokeResourcesAsync(metrics, resourceGate,
            CancellationToken.None).ConfigureAwait(false);
        var resourcesSufficient = resourcesBefore.FreeRamBytes is not null &&
            resourcesBefore.FreeRamBytes >= (8L << 30) + Qwen35SmallPackageBytes &&
            (resourcesBefore.Gpu is null ||
             (resourcesBefore.FreeVramBytes is not null &&
              resourcesBefore.FreeVramBytes >= (2L << 30) + Qwen35SmallPackageBytes));

        var storeSnapshotBefore = CaptureQwenStoreSnapshot(modelStore,
            AetherLocalAiStoreContract.StoreOwnershipPath);
        var preRunIntegrity = EvaluateQwenStoreIntegrity(storeSnapshotBefore, storeSnapshotBefore);
        if (!preRunIntegrity.Accepted)
            throw new InvalidDataException(preRunIntegrity.Failure);
        Directory.CreateDirectory(root);
        EnsureNoReparsePoints(root);
        WriteJsonAtomically(Path.Combine(root, "qwen35-run-ownership.json"), new
        {
            schema = 1,
            runId = AetherLocalAiStoreContract.RunId,
            runRoot = root,
            modelStorePath = modelStore,
            modelStoreAccess = "ReadOnly",
            storeIdentity = AetherLocalAiStoreContract.ExpectedStoreIdentity,
            modelId = model.Id,
            modelDigest = model.Digest,
            startedAt = started
        });
        File.WriteAllText(Path.Combine(root, "runtime-stdout.log"), "", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(root, "runtime-stderr.log"), "", new UTF8Encoding(false));
        MarkQwenAttempt(root, Qwen35ProviderAttemptFileName,
            "single-final-provider-acceptance-request");
        WriteJsonAtomically(Path.Combine(root, "model-store-pre-run-snapshot.json"),
            storeSnapshotBefore);

        var phases = new Dictionary<string, ProviderSmokePhase>(StringComparer.Ordinal);
        var phaseGate = new object();
        void SetPhase(string name, DateTimeOffset phaseStarted, DateTimeOffset? phaseEnded,
            string result, string? evidence = null)
        {
            lock (phaseGate)
                phases[name] = new(phaseStarted, phaseEnded,
                    phaseEnded is { } end ? Math.Max(0, (end - phaseStarted).TotalMilliseconds) : null,
                    result, evidence);
        }

        var runnerSamples = new Queue<QwenRunnerObservation>();
        var runnerSamplesGate = new object();
        var readinessFailures = new List<string>();
        var readinessFailuresGate = new object();
        using var runnerObserverStop = new CancellationTokenSource();
        Task? runnerObserver = null;
        var diagnostics = new FabricRunDiagnostics();
        var observationGate = new object();
        var providerResponseObservations = new List<FabricProviderResponseObservation>();
        var streamChunkObservations = new List<FabricInferenceStreamChunk>();
        LocalOllamaRuntime? runtime = null;
        CompatibleInferenceProvider? bootstrap = null;
        CompatibleInferenceProvider? provider = null;
        LocalOllamaRuntimeOutput? runtimeOutput = null;
        JsonElement? runnerSnapshotAtFailure = null;
        ProviderSmokeResources? resourcesAtCompletion = null;
        ProviderSmokeResources? resourcesAtFailure = null;
        var resourceMeasurementFailures = new List<string>();
        FabricResponse? response = null;
        Exception? runException = null;
        string? failure = null;
        string? version = null;
        bool runtimeCleanupVerified = false;
        bool runQualified = false;
        string? finalStatus = null;
        string failureStage = "Preflight";
        bool preflightRejected = false;
        bool providerFailure = false;
        bool harnessFailure = false;
        var harnessFailures = new List<string>();
        var cleanupFailures = new List<string>();
        DateTimeOffset? cleanupStartedAt = null;
        bool? inventoryVerified = null;
        bool? runtimeVersionVerified = null;
        bool? runtimeProcessObserved = null;
        bool? runtimeListenerReady = null;
        bool? modelResidentBefore = null;
        bool? modelResidentAfter = null;
        bool modelResidentAtReadiness = false;
        bool? formatFieldSent = null;
        bool? answerRecognized = null;
        int requestCount = 0;
        int? runtimePid = null;
        int? generateHttpStatus = null;
        DateTimeOffset? generateResponseAt = null;
        DateTimeOffset? requestSentAt = null;
        DateTimeOffset? modelLoadRequestedAt = null;
        DateTimeOffset? modelReadyAt = null;
        DateTimeOffset? modelResidentObservedAt = null;
        DateTimeOffset? modelResidentAfterAt = null;
        DateTimeOffset? firstTokenAt = null;
        DateTimeOffset? lastTokenAt = null;
        DateTimeOffset? streamCompletedAt = null;
        string? observedStreamModelId = null;
        string? observedDoneReason = null;
        bool? doneTrueObserved = null;
        bool? finalChunkObserved = null;
        bool? storeUnchanged = null;
        bool storePreRunVerified = true;
        QwenStoreSnapshot? storeSnapshotAfter = null;
        QwenStoreIntegrity? storeIntegrity = null;
        double? cleanupWaitMilliseconds = null;
        string? postRunStoreSnapshotFailure = null;

        try
        {
            if (!resourcesSufficient)
            {
                preflightRejected = true;
                throw new InvalidOperationException(
                    "Vorbedingungen für die RAM-/VRAM-Reserve sind nicht erfüllt; kein Providerrequest wurde gesendet.");
            }
            failureStage = "RuntimeStartup";
            runtime = new LocalOllamaRuntime(endpoint, root, AetherOllamaExecutable.Find,
                AetherOllamaExecutable.ReadSignatureAsync, captureProcessOutput: true,
                enableDebugLogging: true, modelStorePath: modelStore,
                storeOwnershipPath: AetherLocalAiStoreContract.StoreOwnershipPath,
                modelStoreAccess: AetherLocalAiStoreContract.ModelStoreAccess,
                runId: AetherLocalAiStoreContract.RunId,
                expectedStoreIdentity: AetherLocalAiStoreContract.ExpectedStoreIdentity);
            bootstrap = new CompatibleInferenceProvider("aether.qwen35.coldload.bootstrap",
                FabricProviderKind.Ollama, endpoint);
            var actualEndpoint = await runtime.EnsureAvailableAsync(bootstrap, model, diagnostics,
                CancellationToken.None).ConfigureAwait(false);
            runtimePid = diagnostics.RuntimeProcessId;
            runtimeProcessObserved = runtimePid is not null;
            runtimeListenerReady = actualEndpoint == endpoint && runtimePid is { } listenerPid &&
                LocalOllamaRuntime.IsListenerOwnedBy(actualEndpoint.Port, listenerPid);
            if (actualEndpoint != endpoint || diagnostics.RuntimeStartedByAether != true ||
                diagnostics.RuntimeStoreVerified != true ||
                diagnostics.RuntimeProcessId is not { } startedPid ||
                runtimeListenerReady != true)
                throw new InvalidDataException("Der kontrollierte Lauf besitzt keinen eindeutigen AETHER-Runtime-Lease.");
            runtimePid = startedPid;
            runtimeProcessObserved = true;
            SetPhase("RuntimeStart", diagnostics.RuntimeStartRequested.StartedAt ?? started,
                diagnostics.RuntimeProcessStarted.CompletedAt ?? DateTimeOffset.UtcNow,
                "Passed", "AETHER-owned process");
            SetPhase("ListenerReady", diagnostics.ListenerReady.StartedAt ?? started,
                diagnostics.ListenerReady.CompletedAt ?? DateTimeOffset.UtcNow,
                "Passed", actualEndpoint.ToString());

            provider = new CompatibleInferenceProvider("aether.qwen35.coldload",
                FabricProviderKind.Ollama, actualEndpoint,
                runtimePolicy: AetherModelRuntimePolicy.Default);
            failureStage = "RuntimeVersion";
            var versionStarted = DateTimeOffset.UtcNow;
            version = await provider.ReadOllamaVersionAsync(CancellationToken.None)
                .ConfigureAwait(false);
            runtimeVersionVerified = string.Equals(version.TrimStart('v'),
                Qwen35OllamaVersion, StringComparison.Ordinal);
            if (runtimeVersionVerified != true)
                throw new InvalidOperationException(
                    $"RUNTIME VERSION REVIEW REQUIRED: erwartet Ollama {Qwen35OllamaVersion}, gefunden {version}.");
            SetPhase("RuntimeVersion", versionStarted, DateTimeOffset.UtcNow,
                "Passed", version);

            failureStage = "Inventory";
            var inventoryStarted = DateTimeOffset.UtcNow;
            await provider.CheckModelAsync(model, CancellationToken.None).ConfigureAwait(false);
            var inventory = provider.LastInventory;
            inventoryVerified = inventory is { Reachable: true, Found: true } &&
                string.Equals(inventory.ActualDigest, model.Digest,
                    StringComparison.OrdinalIgnoreCase);
            if (inventoryVerified != true)
                throw new InvalidDataException("Das Ollama-Inventar bestätigt das gepinnte Qwen-Modell nicht.");
            SetPhase("InventoryVerified", inventoryStarted, DateTimeOffset.UtcNow,
                "Passed", "one GET /api/tags; exact model digest");

            failureStage = "PreRequestAcceptance";
            var residentCheckStarted = DateTimeOffset.UtcNow;
            modelResidentBefore = await provider.IsLoadedAsync(model, CancellationToken.None)
                .ConfigureAwait(false);
            SetPhase("ModelResidentBeforeRequest", residentCheckStarted, DateTimeOffset.UtcNow,
                modelResidentBefore == true ? "UnexpectedlyResident" : "NotResident");
            if (modelResidentBefore == true)
                throw new InvalidDataException("Das Modell war vor dem einzigen Providerrequest bereits resident.");

            runnerObserver = ObserveQwenRunnerRingAsync(startedPid, actualEndpoint.Port,
                runnerSamples, runnerSamplesGate, runnerObserverStop.Token);

            Task<DateTimeOffset> WaitForModelReadyAsync(CancellationToken token) =>
                WaitForQwenModelReadyAsync(provider, model, observedAt =>
                {
                    lock (observationGate)
                    {
                        modelResidentAtReadiness = true;
                        modelResidentObservedAt = observedAt;
                    }
                }, message =>
                {
                    lock (readinessFailuresGate) readinessFailures.Add(message);
                }, token);

            const string prompt = "Antworte ausschließlich mit dem Wort AETHER.";
            const string systemInstruction = "Gib eine kurze Textantwort. Verwende keine Werkzeuge.";
            const int contextTokens = 512;
            const int maximumOutputTokens = 32;
            failureStage = "ProviderRequest";
            var request = new FabricRequest(1, Guid.NewGuid(), "provider-smoke", "de",
                prompt, PlatformJson.TextHash("aether-qwen35-controlled-coldload/v1\n" + prompt),
                model.Id, contextTokens, maximumOutputTokens, 240, DataClassification.Normal)
            {
                OllamaEndpoint = FabricOllamaEndpoint.Generate,
                Think = false,
                ObserveInferenceMilestone = (milestone, at) =>
                {
                    lock (phaseGate)
                    {
                        switch (milestone)
                        {
                            case FabricInferenceMilestone.RequestSent:
                                requestSentAt = at;
                                modelLoadRequestedAt = at;
                                requestCount++;
                                phases["ModelLoadRequested"] = new(at, null, null,
                                                        "GenerateRequestSent", "exactly one POST /api/generate with think=false");
                                break;
                            case FabricInferenceMilestone.ModelReady:
                                modelReadyAt = at;
                                phases["ModelResident"] = new(at, at, 0,
                                    "Resident", "observed through GET /api/ps");
                                if (phases.TryGetValue("ModelLoadRequested", out var loadPhase) &&
                                    loadPhase.StartedAt is { } loadStartedAt)
                                    phases["ModelLoadRequested"] = new(loadStartedAt, at,
                                        Math.Max(0, (at - loadStartedAt).TotalMilliseconds),
                                        "ModelResident", "single streaming generate request");
                                break;
                            case FabricInferenceMilestone.FirstTokenReceived:
                                firstTokenAt = at;
                                phases["FirstTokenAfterReady"] = modelReadyAt is { } ready
                                    ? new(ready, at, Math.Max(0, (at - ready).TotalMilliseconds),
                                        "Received")
                                    : new(at, at, 0, "ReadinessNotObserved");
                                phases["Generation"] = new(at, null, null, "Started");
                                break;
                            case FabricInferenceMilestone.LastTokenReceived:
                                lastTokenAt = at;
                                phases["LastTokenReceived"] = new(at, at, 0, "Received");
                                break;
                            case FabricInferenceMilestone.Completed:
                                streamCompletedAt = at;
                                phases["StreamCompleted"] = new(at, at, 0, "Done");
                                if (firstTokenAt is { } first)
                                    phases["Generation"] = new(first, at,
                                        Math.Max(0, (at - first).TotalMilliseconds), "Completed");
                                break;
                        }
                    }
                },
                ObserveProviderResponse = observation =>
                {
                    lock (observationGate)
                    {
                        providerResponseObservations.Add(observation);
                        generateHttpStatus = observation.StatusCode;
                        generateResponseAt = observation.ReceivedAt;
                    }
                },
                ObserveStreamChunk = observation =>
                {
                    lock (observationGate)
                    {
                        streamChunkObservations.Add(observation);
                        if (observation.ModelId is not null)
                            observedStreamModelId = observation.ModelId;
                        if (doneTrueObserved is null)
                            doneTrueObserved = false;
                        if (finalChunkObserved is null)
                            finalChunkObserved = false;
                        if (observation.Done is true)
                        {
                            doneTrueObserved = true;
                            finalChunkObserved = true;
                            observedDoneReason = observation.DoneReason;
                        }
                        else
                            finalChunkObserved = false;
                    }
                }
            };

            response = await provider.InferDiagnosticAsync(model, request, systemInstruction,
                OllamaDiagnosticFormatMode.None, CancellationToken.None,
                inventoryAlreadyVerified: true, coldLoadTimeout: Qwen35ColdLoadBudget,
                waitForModelReady: WaitForModelReadyAsync).ConfigureAwait(false);
            failureStage = "PostRequestDiagnostics";
            resourcesAtCompletion = await CaptureSmokeResourcesAsync(metrics, resourceGate,
                CancellationToken.None).ConfigureAwait(false);
            failureStage = "PostRequestAcceptance";
            using (var residentTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                try
                {
                    modelResidentAfter = await provider.IsLoadedAsync(model, residentTimeout.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpRequestException or
                    OperationCanceledException or InvalidDataException)
                {
                    lock (readinessFailuresGate)
                        readinessFailures.Add(DateTimeOffset.UtcNow.ToString("O") +
                            " post-request /api/ps: " + DescribeFailure(ex));
                }
            }
            modelResidentAfterAt = DateTimeOffset.UtcNow;
            formatFieldSent = provider.LastInferenceRequestDiagnostic is
                { FormatMode: not "None" } or { FormatSha256: not null };
            answerRecognized = CaptureQwen35ResponseEvidence(response.Json).ExactAnswerRecognized == true;
        }
        catch (Exception ex)
        {
            runException = ex;
            runtimePid ??= diagnostics.RuntimeProcessId;
            failure = DescribeFailure(ex);
            providerFailure = !preflightRejected && failureStage is
                "RuntimeStartup" or "RuntimeVersion" or "Inventory" or "ProviderRequest";
            if (failureStage == "PostRequestDiagnostics")
                harnessFailures.Add("PostRequestResourceMeasurement: " + failure);
            try
            {
                resourcesAtFailure = await CaptureSmokeResourcesAsync(metrics, resourceGate,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception resourceException) when (resourceException is IOException or
                UnauthorizedAccessException or InvalidOperationException or Win32Exception or
                TimeoutException or InvalidDataException)
            {
                resourceMeasurementFailures.Add("failure: " + DescribeFailure(resourceException));
            }
            if (runtimePid is { } failedPid)
            {
                try
                {
                    var failedCapture = await CaptureRuntimeProcessSnapshotAsync(failedPid,
                        endpoint.Port, null).ConfigureAwait(false);
                    runnerSnapshotAtFailure = failedCapture.Snapshot;
                    lock (runnerSamplesGate)
                    {
                        runnerSamples.Enqueue(new(DateTimeOffset.UtcNow, failedCapture.Snapshot,
                            failedCapture.Failure));
                        while (runnerSamples.Count > Qwen35RunnerSampleCapacity)
                            runnerSamples.Dequeue();
                    }
                }
                catch (Exception snapshotException) when (snapshotException is IOException or
                    InvalidOperationException or Win32Exception or TimeoutException)
                { failure += "; failure snapshot: " + DescribeFailure(snapshotException); }
            }
            Console.Error.WriteLine("QWEN3.5 FINAL PROVIDER ACCEPTANCE: " + failure);
        }
        finally
        {
            cleanupStartedAt = DateTimeOffset.UtcNow;
            try { provider?.Dispose(); }
            catch (Exception ex) { cleanupFailures.Add("ProviderDispose: " + DescribeFailure(ex)); }
            if (runtimePid is { } observedRuntimePid && diagnostics.RuntimeStartedByAether == true)
            {
                try
                {
                    var finalCapture = await CaptureRuntimeProcessSnapshotAsync(observedRuntimePid,
                        endpoint.Port, null).ConfigureAwait(false);
                    lock (runnerSamplesGate)
                    {
                        runnerSamples.Enqueue(new(DateTimeOffset.UtcNow, finalCapture.Snapshot,
                            finalCapture.Failure));
                        while (runnerSamples.Count > Qwen35RunnerSampleCapacity)
                            runnerSamples.Dequeue();
                    }
                    if (finalCapture.Snapshot is null)
                        harnessFailures.Add("FinalProcessSnapshot: " +
                            (finalCapture.Failure ?? "no snapshot returned"));
                }
                catch (Exception ex)
                {
                    harnessFailures.Add("FinalProcessSnapshot: " + DescribeFailure(ex));
                }
            }
            if (diagnostics.RuntimeStartedByAether == true)
            {
                try
                {
                    await LocalOllamaRuntime.StopOwnedAsync(diagnostics).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    cleanupFailures.Add("RuntimeStop: " + DescribeFailure(ex));
                }
            }
            if (runtime is not null)
            {
                try { runtimeOutput = await runtime.ReadCapturedOutputAsync().ConfigureAwait(false); }
                catch (Exception ex)
                {
                    harnessFailures.Add("RuntimeOutputCapture: " + DescribeFailure(ex));
                }
            }

            runnerObserverStop.Cancel();
            if (runnerObserver is not null)
            {
                try { await runnerObserver.ConfigureAwait(false); }
                catch (OperationCanceledException) when (runnerObserverStop.IsCancellationRequested) { }
                catch (Exception ex) { harnessFailures.Add("RunnerObserver: " + DescribeFailure(ex)); }
            }
            try { bootstrap?.Dispose(); }
            catch (Exception ex) { cleanupFailures.Add("BootstrapDispose: " + DescribeFailure(ex)); }

            bool? runtimeProcessStopped = null;
            bool? runtimeListenerRemoved = null;
            bool? runnerListenersRemoved = null;
            bool? noForeignOllamaAfterRun = null;
            int[] activeListenerPorts = [];

            var samples = SnapshotQwenRunnerRing(runnerSamples, runnerSamplesGate);
            var observedSnapshots = samples.Where(sample => sample.Snapshot is not null)
                .Select(sample => sample.Snapshot!.Value).ToArray();
            var runnerProcessIds = observedSnapshots.SelectMany(snapshot =>
                    ReadRunnerProcessIds(snapshot))
                .Distinct().ToArray();
            var runnerProcessObserved = runnerProcessIds.Length > 0;
            bool? runnersStopped = null;
            var runnerPorts = new HashSet<int>();
            foreach (var snapshot in observedSnapshots)
            {
                try
                {
                    if (ReadRunnerPort(snapshot) is { } port)
                        runnerPorts.Add(port);
                }
                catch (Exception ex)
                {
                    harnessFailures.Add("RunnerPortContract: " + DescribeFailure(ex));
                }
            }
            var runnerPortObserved = runnerPorts.Count > 0;
            var runnerCreatedSample = samples.FirstOrDefault(sample =>
                sample.Snapshot is { } snapshot && ReadRunnerProcessIds(snapshot).Length > 0);
            QwenRunnerObservation? runnerListeningSample = null;
            foreach (var sample in samples.Where(sample => sample.Snapshot is not null))
            {
                try
                {
                    if (HasRunnerListener(sample.Snapshot!.Value,
                            ReadRunnerPort(sample.Snapshot)))
                    {
                        runnerListeningSample = sample;
                        break;
                    }
                }
                catch (Exception ex)
                {
                    harnessFailures.Add("RunnerListenerContract: " + DescribeFailure(ex));
                }
            }
            var runnerListenerObserved = runnerListeningSample is not null;
            try
            {
                var cleanup = await WaitForQwenCleanupAsync(() =>
                {
                    var ports = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                        .Select(listener => listener.Port).Distinct().ToArray();
                    return new QwenCleanupState(runtimePid is not null && IsProcessStopped(runtimePid),
                        runnerProcessObserved && runnerProcessIds.All(processId => IsProcessStopped(processId)),
                        !ports.Contains(endpoint.Port),
                        runnerPortObserved && runnerPorts.All(port => !ports.Contains(port)),
                        !File.Exists(Path.Combine(root, AetherLocalAiStoreContract.RuntimeLeaseFileName)), ports);
                }, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
                cleanupWaitMilliseconds = cleanup.WaitMilliseconds;
                runtimeProcessStopped = cleanup.State.RuntimeStopped;
                runnersStopped = cleanup.State.RunnersStopped;
                runtimeListenerRemoved = cleanup.State.RuntimePortFree;
                runnerListenersRemoved = cleanup.State.RunnerPortsFree;
                activeListenerPorts = cleanup.State.ActiveListenerPorts;
            }
            catch (Exception ex) { harnessFailures.Add("CleanupObservation: " + DescribeFailure(ex)); }
            var runnerProgressObserved = HasQwenRunnerProgress(samples);
            var loadProgressObserved = runnerProcessObserved || runnerPortObserved ||
                runnerProgressObserved;
            try
            {
                noForeignOllamaAfterRun = !HasProcessNamed("ollama") &&
                    !activeListenerPorts.Contains(11434);
            }
            catch (Exception ex) { harnessFailures.Add("ForeignOllamaCheck: " + DescribeFailure(ex)); }

            var runRootLayoutVerified = !Directory.Exists(Path.Combine(root, "models")) &&
                !File.Exists(AetherLocalAiStoreContract.CatalogPath);
            runtimeCleanupVerified = runtimeProcessStopped == true &&
                runtimeListenerRemoved == true &&
                !File.Exists(Path.Combine(root, AetherLocalAiStoreContract.RuntimeLeaseFileName)) &&
                runnersStopped == true && runnerListenersRemoved == true &&
                noForeignOllamaAfterRun == true && runRootLayoutVerified;
            var processesStoppedForSnapshot =
                (runtimePid is null || runtimeProcessStopped == true) &&
                (runnersStopped is null || runnersStopped == true);
            try
            {
                if (!processesStoppedForSnapshot)
                    throw new InvalidOperationException(
                        "A post-run store snapshot requires the AETHER runtime and observed runners to be stopped.");
                storeSnapshotAfter = CaptureQwenStoreSnapshot(modelStore,
                    AetherLocalAiStoreContract.StoreOwnershipPath);
                storeUnchanged = StoreSnapshotsEqual(storeSnapshotBefore, storeSnapshotAfter);
                storeIntegrity = EvaluateQwenStoreIntegrity(storeSnapshotBefore, storeSnapshotAfter);
            }
            catch (Exception ex)
            {
                postRunStoreSnapshotFailure = DescribeFailure(ex);
                harnessFailures.Add("PostRunStoreSnapshot: " + postRunStoreSnapshotFailure);
            }

            if (runtimeOutput is { } output)
            {
                try
                {
                    File.WriteAllText(Path.Combine(root, "runtime-stdout.log"),
                        output.StandardOutput, new UTF8Encoding(false));
                    File.WriteAllText(Path.Combine(root, "runtime-stderr.log"),
                        output.StandardError, new UTF8Encoding(false));
                }
                catch (Exception ex) { harnessFailures.Add("RuntimeLogPersistence: " + DescribeFailure(ex)); }
            }
            if (storeSnapshotAfter is not null)
            {
                try
                {
                    WriteJsonAtomically(Path.Combine(root, "model-store-post-run-snapshot.json"),
                        storeSnapshotAfter);
                }
                catch (Exception ex) { harnessFailures.Add("PostRunSnapshotPersistence: " + DescribeFailure(ex)); }
            }
            try
            {
                WriteJsonAtomically(Path.Combine(root, "process-port-diagnostics.json"), new
                {
                    samples,
                    readinessProbeFailures = readinessFailures,
                    sampledAt = DateTimeOffset.UtcNow
                });
            }
            catch (Exception ex) { harnessFailures.Add("ProcessPortDiagnosticsPersistence: " + DescribeFailure(ex)); }

            if (runnerCreatedSample is { } created)
                SetPhase("RunnerProcessCreated", created.CapturedAt, created.CapturedAt,
                    "Observed", string.Join(",", ReadRunnerProcessIds(created.Snapshot)));
            if (runnerListeningSample is { } listening)
                SetPhase("RunnerListening", listening.CapturedAt, listening.CapturedAt,
                    "Observed", "dynamic port owner matched a runner process");
            if (loadProgressObserved && runnerCreatedSample is { } progressSample)
                SetPhase("ModelLoadProgress", progressSample.CapturedAt,
                    runnerListeningSample?.CapturedAt ?? modelReadyAt,
                    "Observed", HasQwenRunnerProgress(samples)
                        ? "runner CPU time or memory increased in the bounded sample ring"
                        : "runner process or dynamic port appeared");
            SetPhase("Cleanup", cleanupStartedAt ?? DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                runtimeCleanupVerified ? "Passed" : "Failed",
                "owned process, runner, listener, lease and RunRoot layout checked");

            var responseEvidence = response?.StreamMetadata?.ResponseFieldObserved == true
                ? CaptureQwen35ResponseEvidence(response.Json)
                : CaptureQwen35ResponseEvidence(null);
            answerRecognized = responseEvidence.ExactAnswerRecognized;
            var streamMetadata = response?.StreamMetadata;
            var inferenceRequest = provider?.LastInferenceRequestDiagnostic;
            var thinkControlSent = inferenceRequest?.Think == false;
            var generateEndpointUsed = inferenceRequest?.Path == "/api/generate";
            formatFieldSent ??= provider?.LastInferenceRequestDiagnostic is
                { FormatMode: not "None" } or { FormatSha256: not null };
            if (storeSnapshotAfter is null)
                postRunStoreSnapshotFailure ??= "Post-run store state was not captured.";
            harnessFailure = harnessFailures.Count > 0 || storeSnapshotAfter is null ||
                storeIntegrity is null;

            var coldLoadMilliseconds = modelLoadRequestedAt is { } loadRequested &&
                modelReadyAt is { } readyAt
                    ? Math.Max(0, (readyAt - loadRequested).TotalMilliseconds) : (double?)null;
            var firstTokenAfterReadyMilliseconds = modelReadyAt is { } ready &&
                firstTokenAt is { } first
                    ? (first - ready).TotalMilliseconds : (double?)null;
            var generationMilliseconds = firstTokenAt is { } generationStart &&
                streamCompletedAt is { } generationEnd
                    ? (generationEnd - generationStart).TotalMilliseconds : (double?)null;
            var totalRequestMilliseconds = requestSentAt is { } requestStart &&
                streamCompletedAt is { } requestEnd
                    ? (requestEnd - requestStart).TotalMilliseconds : (double?)null;
            var lastObservedChunk = streamChunkObservations.LastOrDefault();
            var predicates = new List<Qwen35AcceptancePredicate>();
            void AddBooleanPredicate(string name, bool expected, bool? actual,
                string? reason = null) =>
                predicates.Add(CreateQwen35Predicate(name, expected, actual,
                    actual is null ? null : actual.Value == expected, reason));
            void AddValuePredicate(string name, object expected, object? actual,
                bool passed, string? reason = null) =>
                predicates.Add(CreateQwen35Predicate(name, expected, actual, passed, reason));

            AddBooleanPredicate("StoreVerifiedBeforeRun", true, storePreRunVerified);
            AddBooleanPredicate("NoForeignOllamaBeforeRun", true, noForeignOllamaBeforeRun);
            AddValuePredicate("ModelId", model.Id, model.Id, true);
            AddValuePredicate("ModelDigest", model.Digest, model.Digest, true);
            AddBooleanPredicate("ResourcesSufficient", true, resourcesSufficient,
                resourcesSufficient ? null : "Preflight reserve was insufficient; no request was sent.");
            AddBooleanPredicate("RuntimeStartedByAether", true,
                diagnostics.RuntimeStartedByAether);
            AddBooleanPredicate("RuntimeProcessObserved", true, runtimeProcessObserved);
            AddBooleanPredicate("RuntimeListenerReady", true, runtimeListenerReady);
            AddBooleanPredicate("RuntimeVersionVerified", true, runtimeVersionVerified);
            AddValuePredicate("RuntimeVersion", Qwen35OllamaVersion, version,
                runtimeVersionVerified == true);
            AddBooleanPredicate("InventoryVerified", true, inventoryVerified);
            AddBooleanPredicate("ModelNotResidentBeforeRequest", false, modelResidentBefore);
            AddValuePredicate("GenerateRequestCount", 1, requestCount, requestCount == 1);
            AddBooleanPredicate("GenerateEndpointUsed", true,
                generateEndpointUsed ? true : inferenceRequest is null ? null : false);
            AddBooleanPredicate("ThinkFalseSent", true,
                thinkControlSent ? true : inferenceRequest is null ? null : false);
            AddValuePredicate("OutputTokenBudget", 32, inferenceRequest?.MaximumOutputTokens,
                inferenceRequest?.MaximumOutputTokens == 32);
            AddBooleanPredicate("GenerateHttpAccepted", true,
                generateHttpStatus is >= 200 and < 300,
                generateHttpStatus is null ? "No HTTP response status was observed." :
                    $"Observed HTTP status {generateHttpStatus}.");
            AddBooleanPredicate("RunnerProcessObserved", true, runnerProcessObserved);
            AddBooleanPredicate("RunnerPortObserved", true, runnerPortObserved);
            AddBooleanPredicate("RunnerListeningObserved", true, runnerListenerObserved);
            AddBooleanPredicate("ModelLoadProgressObserved", true, loadProgressObserved);
            AddBooleanPredicate("FirstTokenObserved", true, firstTokenAt is not null);
            AddBooleanPredicate("LastTokenObserved", true, lastTokenAt is not null);
            AddBooleanPredicate("NonemptyStreamChunkObserved", true,
                streamChunkObservations.Any(chunk => chunk.ResponseCharacters > 0));
            AddBooleanPredicate("NoThinkingContent", true,
                streamMetadata is null ? null :
                    streamMetadata.ThinkingCharacters == 0 &&
                    (responseEvidence.TaggedThinkingCharacters ?? 0) == 0);
            AddBooleanPredicate("DoneTrueObserved", true, doneTrueObserved);
            AddBooleanPredicate("FinalChunkObserved", true,
                finalChunkObserved == true && lastObservedChunk?.Done == true
                    ? true : finalChunkObserved);
            AddBooleanPredicate("StreamCompleted", true, streamCompletedAt is not null);
            AddBooleanPredicate("GenerationWithinBudget", true,
                generationMilliseconds is { } generation
                    ? generation >= 0 &&
                      generation <= FabricRuntimeTimeouts.Generation.TotalMilliseconds : null);
            AddBooleanPredicate("StreamModelIdentityMatched", true,
                observedStreamModelId is null ? null :
                    string.Equals(observedStreamModelId, model.Id, StringComparison.Ordinal));
            AddBooleanPredicate("ResponseObserved", true, responseEvidence.ResponseObserved);
            AddBooleanPredicate("VisibleResponseFieldObserved", true,
                streamMetadata is null ? null : streamMetadata.ResponseFieldObserved);
            AddBooleanPredicate("ResponseHashCaptured", true, responseEvidence.Sha256 is not null);
            AddBooleanPredicate("VisibleResponseNonempty", true,
                responseEvidence.CharacterCount is { } visibleCharacters
                    ? visibleCharacters > 0 : null);
            AddBooleanPredicate("ResponseWithin128Characters", true,
                responseEvidence.CharacterCount is { } responseCharacters
                    ? responseCharacters <= 128 : null);
            AddBooleanPredicate("ExactAetherAnswerRecognized", true,
                responseEvidence.ExactAnswerRecognized);
            AddBooleanPredicate("NoAdditionalAnswerText", false,
                responseEvidence.AdditionalTextDetected);
            AddBooleanPredicate("FormatFieldNotSent", false, formatFieldSent);
            AddBooleanPredicate("PostRunStoreSnapshotCaptured", true,
                storeSnapshotAfter is not null);
            AddBooleanPredicate("StoreIntegrityAccepted", true, storeIntegrity?.Accepted);
            AddBooleanPredicate("RuntimeProcessStopped", true, runtimeProcessStopped);
            AddBooleanPredicate("RunnerProcessesStopped", true, runnersStopped);
            AddBooleanPredicate("RuntimeListenerRemoved", true, runtimeListenerRemoved);
            AddBooleanPredicate("RunnerListenersRemoved", true, runnerListenersRemoved);
            AddBooleanPredicate("RuntimeLeaseRemoved", true,
                !File.Exists(Path.Combine(root, AetherLocalAiStoreContract.RuntimeLeaseFileName)));
            AddBooleanPredicate("NoForeignOllamaProcess", true, noForeignOllamaAfterRun);
            AddBooleanPredicate("RunRootLayoutVerified", true, runRootLayoutVerified);
            AddBooleanPredicate("CleanupVerified", true, runtimeCleanupVerified);

            string? providerFailureClass = null;
            if (runException is not null)
            {
                try
                {
                    providerFailureClass = ClassifyQwenColdLoadFailure(runException, samples,
                        runtimeOutput, runnerSnapshotAtFailure);
                }
                catch (Exception ex)
                {
                    harnessFailures.Add("ProviderFailureClassification: " + DescribeFailure(ex));
                }
            }
            harnessFailure = harnessFailure || harnessFailures.Count > 0;
            AddBooleanPredicate("HarnessDiagnosticsComplete", true,
                harnessFailures.Count == 0);
            var streamBlocked = runException is OllamaStreamException
                    { FailureKind: OllamaStreamFailureKind.IncompleteStream } ||
                generateHttpStatus is >= 200 and < 300 &&
                    streamCompletedAt is null &&
                    runException is FabricRuntimeTimeoutException;
            var nonThinkingFailure = ClassifyQwen35NonThinkingFailure(thinkControlSent,
                streamMetadata, responseEvidence, response?.OutputTokens, response?.DoneReason,
                streamCompletedAt is not null, streamBlocked);
            finalStatus = DecideQwen35FinalAcceptance(predicates, providerFailure,
                harnessFailure, storeIntegrity is { Accepted: false },
                nonThinkingFailure == "NON-THINKING CONTROL IGNORED",
                nonThinkingFailure == "THINKING CONSUMED OUTPUT BUDGET",
                nonThinkingFailure == "STREAM BLOCKED",
                nonThinkingFailure == "VISIBLE RESPONSE EMPTY",
                nonThinkingFailure == $"QWEN3.5 {_qwenCandidate.RegistryTag.ToUpperInvariant()} MINIMAL ANSWER MISMATCH");
            if (storeIntegrity is { Accepted: false })
                finalStatus = storeIntegrity.Failure!;
            else if (!runtimeCleanupVerified && !harnessFailure && !providerFailure)
                finalStatus = "RUNTIME CLEANUP FAILED";
            runQualified = finalStatus == $"QWEN3.5 {_qwenCandidate.RegistryTag.ToUpperInvariant()} PROVIDER PATH QUALIFIED";
            var acceptanceFailures = predicates.Where(predicate => predicate.Passed != true)
                .Select(predicate => new
                {
                    predicate.Name,
                    predicate.Expected,
                    predicate.Actual,
                    predicate.Passed,
                    predicate.FailureReason
                }).ToArray();
            var storeChanges = storeSnapshotAfter is null ? null :
                DescribeQwenStoreChanges(storeSnapshotBefore, storeSnapshotAfter);
            var report = new
            {
                schema = 3,
                runId = AetherLocalAiStoreContract.RunId,
                runRoot = root,
                modelStorePath = modelStore,
                status = finalStatus,
                nonThinkingFailure,
                startedAt = started,
                completedAt = DateTimeOffset.UtcNow,
                failureStage,
                coldLoadBudgetSeconds = Qwen35ColdLoadBudget.TotalSeconds,
                firstTokenAfterReadyBudgetSeconds = FabricRuntimeTimeouts.FirstToken.TotalSeconds,
                generationBudgetSeconds = FabricRuntimeTimeouts.Generation.TotalSeconds,
                runnerSampleIntervalMilliseconds =
                    Qwen35RunnerSampleInterval.TotalMilliseconds,
                runnerSampleRingCapacity = Qwen35RunnerSampleCapacity,
                modelId = model.Id,
                modelDigest = model.Digest,
                quantization = model.Quantization,
                ollamaVersion = version,
                runtimeEndpoint = endpoint.GetLeftPart(UriPartial.Authority),
                runtimeExecutablePath = diagnostics.RuntimeExecutablePath,
                runtimeStartedByAether = diagnostics.RuntimeStartedByAether,
                runtimeProcessId = runtimePid,
                inventoryVerified,
                qualifiedStore = storeVerification,
                requestCount,
                promptSha256 = PlatformJson.TextHash(
                    "aether-qwen35-nonthinking-acceptance/v1\nAntworte ausschließlich mit dem Wort AETHER."),
                inferenceEndpoint = inferenceRequest?.Path,
                thinkControlSent,
                requestedThinkValue = inferenceRequest?.Think,
                maximumOutputTokens = inferenceRequest?.MaximumOutputTokens,
                formatFieldSent,
                modelResidentBefore,
                modelResidentAfter,
                modelResidentAtReadiness,
                modelResidentObservedAt,
                modelResidentAfterAt,
                modelReadyObserved = modelReadyAt is not null,
                modelReadinessRequiredForStreamSuccess = false,
                modelReadinessObservationFailureType =
                    response?.ModelReadinessObservationFailureType,
                readinessFailures,
                requestSentAt,
                modelLoadRequestedAt,
                generateHttpStatus,
                generateResponseAt,
                providerResponseObservationCount = providerResponseObservations.Count,
                modelReadyAt,
                coldLoadMilliseconds,
                firstTokenAt,
                firstTokenAfterReadyMilliseconds,
                lastTokenAt,
                streamCompletedAt,
                generationMilliseconds,
                totalRequestMilliseconds,
                timestamps = new
                {
                    runtimeStartRequestedAt = diagnostics.RuntimeStartRequested.StartedAt,
                    runtimeProcessStartedAt = diagnostics.RuntimeProcessStarted.CompletedAt,
                    listenerReadyAt = diagnostics.ListenerReady.CompletedAt,
                    inventoryVerifiedAt = phases.TryGetValue("InventoryVerified", out var inventoryPhase)
                        ? inventoryPhase.CompletedAt : null,
                    runnerProcessCreatedAt = runnerCreatedSample?.CapturedAt,
                    runnerListeningAt = runnerListeningSample?.CapturedAt,
                    modelLoadProgressAt = runnerCreatedSample?.CapturedAt,
                    modelReadyAt,
                    firstTokenAt,
                    generationCompletedAt = streamCompletedAt,
                    cleanupStartedAt,
                    cleanupCompletedAt = DateTimeOffset.UtcNow
                },
                stream = new
                {
                    chunkCount = streamChunkObservations.Count,
                    nonemptyResponseChunkCount = streamChunkObservations.Count(chunk =>
                        chunk.ResponseCharacters > 0),
                    nonemptyThinkingChunkCount = streamChunkObservations.Count(chunk =>
                        chunk.ThinkingCharacters > 0),
                    responseFieldObserved = streamMetadata?.ResponseFieldObserved,
                    visibleResponseCharacters = streamMetadata?.ResponseCharacters,
                    visibleResponseBytes = streamMetadata?.ResponseBytes,
                    visibleResponseSha256 = streamMetadata?.ResponseSha256,
                    firstVisibleResponseAt = streamMetadata?.FirstResponseAt,
                    thinkingFieldObserved = streamMetadata?.ThinkingFieldObserved,
                    thinkingCharacters = streamMetadata?.ThinkingCharacters,
                    thinkingBytes = streamMetadata?.ThinkingBytes,
                    thinkingSha256 = streamMetadata?.ThinkingSha256,
                    firstThinkingAt = streamMetadata?.FirstThinkingAt,
                    taggedThinkingObserved = responseEvidence.TaggedThinkingObserved,
                    taggedThinkingCharacters = responseEvidence.TaggedThinkingCharacters,
                    taggedThinkingUtf8Bytes = responseEvidence.TaggedThinkingUtf8Bytes,
                    taggedThinkingSha256 = responseEvidence.TaggedThinkingSha256,
                    thinkingTextPersisted = false,
                    observedStreamModelId,
                    doneTrueObserved,
                    finalChunkObserved,
                    observedDoneReason,
                    promptTokens = response?.InputTokens,
                    outputTokens = response?.OutputTokens,
                    loadSeconds = response?.LoadSeconds,
                    promptEvaluationSeconds = response?.PromptEvaluationSeconds,
                    generationSeconds = response?.GenerationSeconds,
                    totalDurationSeconds = response?.TotalDurationSeconds,
                    responseDoneReason = response?.DoneReason
                },
                responseEvidence,
                answerRecognized,
                predicates,
                acceptanceFailures,
                errorClassification = new
                {
                    providerFailure,
                    providerFailureType = providerFailure ? runException?.GetType().FullName : null,
                    providerFailureClass,
                    acceptanceFailure = acceptanceFailures.Length > 0,
                    acceptanceFailurePredicates = acceptanceFailures,
                    harnessFailure,
                    harnessFailures,
                    cleanupFailures,
                    storeMutation = storeUnchanged == false,
                    storeIntegrityAccepted = storeIntegrity?.Accepted,
                    providerFailureDetail = providerFailure ? failure : null
                },
                phases,
                resourcesBefore,
                resourcesAtFailure,
                resourcesAtCompletion,
                resourceMeasurementFailures,
                runtimeOutput = runtimeOutput is { } captured ? SummarizeRuntimeOutput(captured) : null,
                runtimeCleanupVerified,
                runtimeProcessStopped,
                runtimeListenerRemoved,
                runnerProcessIds,
                runnerExitCodes = samples.Where(sample => sample.Snapshot is not null)
                    .SelectMany(sample => ReadRunnerProcessIds(sample.Snapshot))
                    .Distinct().Select(processId => new
                    {
                        processId,
                        stopped = IsProcessStopped(processId),
                        exitCode = ReadProcessExitCode(processId)
                    }).ToArray(),
                runnerProcessObserved,
                runnerPortObserved,
                runnerListenerObserved,
                loadProgressObserved,
                runnerProcessProgressObserved = runnerProgressObserved,
                runnerPorts = runnerPorts.Order().ToArray(),
                runnersStopped,
                runnerListenersRemoved,
                noForeignOllamaAfterRun,
                runRootLayoutVerified,
                activeListenerPorts,
                generateRequestCount = requestCount,
                streamChunkObservations,
                runnerAtFailure = runnerSnapshotAtFailure,
                processPortSampleCount = samples.Length,
                processPortSampleFailures = samples.Count(sample => sample.Failure is not null),
                modelStoreIntegrityBefore = new
                {
                    storeSnapshotBefore.SnapshotSha256,
                    storeSnapshotBefore.FileCount,
                    storeSnapshotBefore.DirectoryCount,
                    storeSnapshotBefore.TotalBytes,
                    storeSnapshotBefore.OwnershipSha256
                },
                modelStoreIntegrityAfter = storeSnapshotAfter is null ? null : new
                {
                    storeSnapshotAfter.SnapshotSha256,
                    storeSnapshotAfter.FileCount,
                    storeSnapshotAfter.DirectoryCount,
                    storeSnapshotAfter.TotalBytes,
                    storeSnapshotAfter.OwnershipSha256
                },
                modelStoreUnchanged = storeUnchanged,
                storeIntegrity,
                cleanupWaitMilliseconds,
                storeChanges,
                postRunStoreSnapshotFailure,
                failure,
                failureType = runException?.GetType().FullName
            };
            try
            {
                WriteJsonAtomically(reportPath, report);
            }
            catch (Exception ex)
            {
                harnessFailure = true;
                harnessFailures.Add("AcceptanceReportPersistence: " + DescribeFailure(ex));
                finalStatus = "ACCEPTANCE HARNESS FAILED";
                runQualified = false;
                try
                {
                    WriteJsonAtomically(reportPath, new
                    {
                        schema = 2,
                        status = finalStatus,
                        runId = AetherLocalAiStoreContract.RunId,
                        runRoot = root,
                        modelStorePath = modelStore,
                        startedAt = started,
                        completedAt = DateTimeOffset.UtcNow,
                        failureStage,
                        failure = DescribeFailure(ex),
                        harnessFailures
                    });
                }
                catch (Exception fallbackException)
                {
                    Console.Error.WriteLine("ACCEPTANCE HARNESS FAILED: report persistence failed: " +
                        DescribeFailure(fallbackException));
                }
            }
        }

        Console.WriteLine("AETHER QWEN35 FINAL PROVIDER ACCEPTANCE: " +
            (finalStatus ?? "ACCEPTANCE HARNESS FAILED"));
        return runQualified ? 0 : 1;
    }

    private static async Task ObserveQwenRunnerRingAsync(int runtimeProcessId, int runtimePort,
        Queue<QwenRunnerObservation> ring, object gate, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            RuntimeSnapshotCapture capture;
            try
            {
                capture = await CaptureRuntimeProcessSnapshotAsync(runtimeProcessId,
                    runtimePort, null).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or
                                       Win32Exception or TimeoutException)
            {
                capture = new(null, DescribeFailure(ex));
            }

            var capturedAt = capture.Snapshot is { } snapshot &&
                snapshot.TryGetProperty("capturedAt", out var timestamp) &&
                timestamp.ValueKind == JsonValueKind.String &&
                timestamp.TryGetDateTimeOffset(out var value)
                    ? value : DateTimeOffset.UtcNow;
            lock (gate)
            {
                ring.Enqueue(new(capturedAt, capture.Snapshot, capture.Failure));
                while (ring.Count > Qwen35RunnerSampleCapacity)
                    ring.Dequeue();
            }
            await Task.Delay(Qwen35RunnerSampleInterval, token).ConfigureAwait(false);
        }
    }

    private static QwenRunnerObservation[] SnapshotQwenRunnerRing(
        Queue<QwenRunnerObservation> ring, object gate)
    {
        lock (gate) return ring.ToArray();
    }

    private static string ClassifyQwenColdLoadFailure(Exception? exception,
        IReadOnlyList<QwenRunnerObservation> samples,
        LocalOllamaRuntimeOutput? runtimeOutput, JsonElement? snapshotAtFailure)
    {
        if (exception is FabricRuntimeTimeoutException { Phase: "FirstTokenAfterReady" })
            return "MODEL RESIDENT BUT FIRST TOKEN BLOCKED";
        if (exception is OllamaStreamException streamException)
        {
            if (streamException.ProviderErrorKind is OllamaProviderErrorKind.TokenizerTimeout or
                OllamaProviderErrorKind.TokenizerProtocolError or
                OllamaProviderErrorKind.RunnerConnectionRefused or
                OllamaProviderErrorKind.RunnerConnectionReset)
                return "TOKENIZER BLOCKED";
            return "STREAM BLOCKED";
        }
        if (exception is OllamaHttpException httpException &&
            httpException.Diagnostic.FailureKind is OllamaProviderErrorKind.TokenizerTimeout or
                OllamaProviderErrorKind.TokenizerProtocolError or
                OllamaProviderErrorKind.RunnerConnectionRefused or
                OllamaProviderErrorKind.RunnerConnectionReset)
            return "TOKENIZER BLOCKED";
        var snapshots = samples.Where(sample => sample.Snapshot is not null)
            .Select(sample => sample.Snapshot!.Value).ToArray();
        var runnerObserved = snapshots.Any(snapshot => ReadRunnerProcessIds(snapshot).Length > 0);
        var runnerListening = snapshots.Any(snapshot =>
            HasRunnerListener(snapshot, ReadRunnerPort(snapshot)));
        var runnerEverProgressed = HasQwenRunnerProgress(samples);
        var runnerStoppedBeforeFailure = runnerObserved &&
            snapshotAtFailure is { } failureSnapshot &&
            ReadRunnerProcessIds(failureSnapshot).Length == 0;

        if (runnerObserved && runnerStoppedBeforeFailure)
            return "RUNNER EXITED DURING LOAD";
        if (runnerObserved && !runnerListening)
            return "RUNNER STARTED BUT NOT LISTENING";
        if (runnerObserved && runnerEverProgressed)
            return "RUNNER LOAD PROGRESSING BUT SLOW";
        if (runnerObserved)
            return "RUNNER LOAD STALLED";
        var output = (runtimeOutput?.StandardOutput ?? "") + "\n" +
            (runtimeOutput?.StandardError ?? "");
        if (Regex.IsMatch(output,
                @"(?i)(CreateProcess|failed to start llama-server|could not start llama-server|access is denied|executable.*not found)"))
            return "RUNNER PROCESS CREATION FAILED";
        if (exception is FabricRuntimeTimeoutException { Phase: "ColdLoad" } &&
            samples.All(sample => sample.Failure is null))
            return "OBSERVATION INSUFFICIENT";
        return "OBSERVATION INSUFFICIENT";
    }

    private static bool HasQwenRunnerProgress(IReadOnlyList<QwenRunnerObservation> samples)
    {
        var previous = new Dictionary<int, (double? Cpu, double? WorkingSet, double? PrivateBytes)>();
        foreach (var sample in samples)
        {
            if (sample.Snapshot is not { } snapshot ||
                !snapshot.TryGetProperty("runnerProcesses", out var runners) ||
                runners.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var runner in runners.EnumerateArray())
            {
                if (!runner.TryGetProperty("ProcessId", out var pidValue) ||
                    !pidValue.TryGetInt32(out var pid) ||
                    !ReadNumber(runner, "CpuSeconds", out var cpu) ||
                    !ReadNumber(runner, "WorkingSetBytes", out var workingSet) ||
                    !ReadNumber(runner, "CommitBytes", out var privateBytes))
                    continue;
                previous.TryGetValue(pid, out var old);
                var progressed = cpu is { } currentCpu && old.Cpu is { } priorCpu &&
                        currentCpu > priorCpu ||
                    workingSet is { } currentWorking && old.WorkingSet is { } priorWorking &&
                        currentWorking > priorWorking ||
                    privateBytes is { } currentPrivate && old.PrivateBytes is { } priorPrivate &&
                        currentPrivate > priorPrivate;
                if (progressed) return true;
                previous[pid] = (cpu, workingSet, privateBytes);
            }
        }
        return false;

        static bool ReadNumber(JsonElement element, string property, out double? value)
        {
            value = null;
            if (!element.TryGetProperty(property, out var number) ||
                number.ValueKind != JsonValueKind.Number)
                return true;
            if (number.TryGetDouble(out var parsed) && double.IsFinite(parsed))
            {
                value = parsed;
                return true;
            }
            return false;
        }
    }

    private static object DescribeQwenStoreChanges(QwenStoreSnapshot before,
        QwenStoreSnapshot after)
    {
        var beforeFiles = before.Files.ToDictionary(file => file.RelativePath,
            StringComparer.Ordinal);
        var afterFiles = after.Files.ToDictionary(file => file.RelativePath,
            StringComparer.Ordinal);
        var addedFiles = afterFiles.Keys.Except(beforeFiles.Keys, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToArray();
        var removedFiles = beforeFiles.Keys.Except(afterFiles.Keys, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToArray();
        var contentChangedFiles = new List<string>();
        var timestampOnlyFiles = new List<string>();
        var metadataChangedFiles = new List<string>();
        foreach (var path in beforeFiles.Keys.Intersect(afterFiles.Keys, StringComparer.Ordinal))
        {
            var oldFile = beforeFiles[path];
            var newFile = afterFiles[path];
            if (oldFile.Length != newFile.Length ||
                !oldFile.Sha256.Equals(newFile.Sha256, StringComparison.Ordinal))
                contentChangedFiles.Add(path);
            else if (oldFile.Attributes != newFile.Attributes)
                metadataChangedFiles.Add(path);
            else if (oldFile.CreationTimeUtc != newFile.CreationTimeUtc ||
                     oldFile.LastWriteTimeUtc != newFile.LastWriteTimeUtc)
                timestampOnlyFiles.Add(path);
        }

        var beforeDirectories = before.Directories.ToDictionary(directory => directory.RelativePath,
            StringComparer.Ordinal);
        var afterDirectories = after.Directories.ToDictionary(directory => directory.RelativePath,
            StringComparer.Ordinal);
        var addedDirectories = afterDirectories.Keys.Except(beforeDirectories.Keys,
            StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var removedDirectories = beforeDirectories.Keys.Except(afterDirectories.Keys,
            StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var changedDirectories = beforeDirectories.Keys.Intersect(afterDirectories.Keys,
                StringComparer.Ordinal)
            .Where(path => beforeDirectories[path] != afterDirectories[path])
            .Order(StringComparer.Ordinal).ToArray();
        var ownershipContentChanged = before.OwnershipLength != after.OwnershipLength ||
            !before.OwnershipSha256.Equals(after.OwnershipSha256, StringComparison.Ordinal);
        var ownershipMetadataChanged = before.OwnershipAttributes != after.OwnershipAttributes;
        var ownershipTimestampOnly = !ownershipContentChanged && !ownershipMetadataChanged &&
            (before.OwnershipCreationTimeUtc != after.OwnershipCreationTimeUtc ||
             before.OwnershipLastWriteTimeUtc != after.OwnershipLastWriteTimeUtc);
        return new
        {
            addedFiles,
            removedFiles,
            contentChangedFiles,
            metadataChangedFiles,
            timestampOnlyFiles,
            addedDirectories,
            removedDirectories,
            changedDirectories,
            ownershipContentChanged,
            ownershipMetadataChanged,
            ownershipTimestampOnly,
            snapshotHashBefore = before.SnapshotSha256,
            snapshotHashAfter = after.SnapshotSha256,
            fileCountBefore = before.FileCount,
            fileCountAfter = after.FileCount,
            directoryCountBefore = before.DirectoryCount,
            directoryCountAfter = after.DirectoryCount,
            totalBytesBefore = before.TotalBytes,
            totalBytesAfter = after.TotalBytes
        };
    }

    public static async Task<int> RunQwen35SmallTierBenchmarkAsync(string reportPath,
        string phiBaselinePath) =>
        await RunQwen35SmallTierBenchmarkAsync(reportPath, phiBaselinePath, null).ConfigureAwait(false);

    public static async Task<int> RunQwen4BIsolatedOllama04016BenchmarkAsync(string reportPath,
        string phiBaselinePath)
    {
        if (_qwenCandidate != Qwen4B)
            throw new InvalidOperationException("The isolated runtime benchmark requires Qwen 4B.");
        var runtimeRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AETHER", "LocalAI.Acceptance", "ollama-0.40.16-isolated-cb919dfa", "runtime");
        var executable = Path.Combine(runtimeRoot, "ollama.exe");
        var runner = Path.Combine(runtimeRoot, "lib", "ollama", "llama-server.exe");
        foreach (var (path, expected) in new[]
                 {
                     (executable, "4ccefcbfecc50fb6526471adabbc20869dd614e29e351120b15083cb174b0b8a"),
                     (runner, "740af7a7897cc7848cc9d8ee58e91889c10341f364c437f9b62bf4e254b4e7ac")
                 })
        {
            EnsureNoReparsePoints(path);
            if (!File.Exists(path) || HashFile(path) != expected)
                throw new InvalidDataException("The isolated Ollama 0.40.16 executable identity does not match.");
        }
        return await RunQwen35SmallTierBenchmarkAsync(reportPath, phiBaselinePath, null,
            executable, "0.40.16").ConfigureAwait(false);
    }

    private static async Task<int> RunQwen35SmallTierBenchmarkAsync(string reportPath,
        string phiBaselinePath, QwenGoldenFixture? fixture, string? isolatedRuntimeExecutable = null,
        string expectedRuntimeVersion = Qwen35OllamaVersion)
    {
        (string ModelId, int DirectPasses, int RepairPasses, int Fallbacks) baseline;
        var started = DateTimeOffset.UtcNow;
        var model = Qwen35SmallModel();
        string root;
        string modelStore;
        Uri endpoint;
        ImmutableArray<GoldenCase> cases;
        QwenStoreSnapshot storeBefore;
        string ownershipPath;
        try
        {
            ValidateOutputPath(reportPath);
            if (!Path.IsPathFullyQualified(phiBaselinePath) || !File.Exists(phiBaselinePath))
                throw new ArgumentException("Der abgeschlossene Phi-Baselinebericht muss als absolute vorhandene Datei angegeben sein.");
            baseline = ReadPhiBaselineForQwen(phiBaselinePath);
            if (fixture is null)
            {
                (root, modelStore, endpoint) = ValidateQwen35AcceptanceContext();
                ValidateQwenGoldenBenchmarkProfile(AetherLocalAiStoreContract.CurrentAcceptanceProfile, model);
                ownershipPath = AetherLocalAiStoreContract.StoreOwnershipPath;
                ValidateQwenModelStoreOwnership(root, modelStore, model);
                if (!VerifyQwenLocalStore(modelStore, out _))
                    throw new InvalidDataException("Der Qwen-Store ist vor dem Golden-Benchmark nicht vollständig verifiziert.");
                EnsureQwenNoExternalOllamaOrAetherRuntime(endpoint, root);
            }
            else
            {
                var profile = AetherLocalAiStoreContract.ReadAcceptanceProfileFile(
                    fixture.ProfilePath, fixture.LocalAppData);
                ValidateQwenGoldenBenchmarkProfile(profile, model);
                root = profile.RunRoot;
                modelStore = profile.ModelStorePath;
                ownershipPath = profile.OwnershipPath;
                endpoint = fixture.Endpoint;
                fixture.CheckPreflight();
            }
            EnsureQwenModelStoreHasNoRunArtifacts(modelStore);
            storeBefore = CaptureQwenStoreSnapshot(modelStore, ownershipPath);
            var preRunIntegrity = EvaluateQwenStoreIntegrity(storeBefore, storeBefore);
            if (!preRunIntegrity.Accepted)
                throw new InvalidDataException(preRunIntegrity.Failure);
            var target = TargetInventory.Create("Synthetischer Qwen3.5-2B Golden Case",
                "qwen35-small-tier.invalid", TargetKind.LocalComputer, TransportKind.Simulated, simulated: true);
            cases = CreateGoldenCases(target.Id, "qwen35-2b-small-tier", started);
            ValidateGoldenCases(cases, target.Id);
            if (cases.Length != 18)
                throw new InvalidDataException($"Erwartet werden exakt 18 vorhandene Golden Cases, erhalten {cases.Length}.");
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException or
            UnauthorizedAccessException or InvalidOperationException or JsonException or
            KeyNotFoundException or FormatException or OverflowException)
        {
            Console.Error.WriteLine("PreflightBlocked: " + DescribeFailure(ex));
            return 1;
        }
        MarkQwenAttempt(root, Qwen35BenchmarkAttemptFileName, "one-reduced-context-18-case-benchmark");

        var records = ImmutableArray.CreateBuilder<Qwen35BenchmarkCase>(cases.Length);
        var generateRequests = new List<Qwen35BenchmarkRequest>();
        var requestsGate = new object();
        var schedulerDeadlines = new List<FabricDeadlineObservation>();
        var runnerSamples = new Queue<QwenRunnerObservation>();
        var runnerSamplesGate = new object();
        using var runnerSamplingCancellation = new CancellationTokenSource();
        Task? runnerSampling = null;
        DateTimeOffset? inventoryVerifiedAt = null;
        DateTimeOffset? caseStartedAt = null;
        DateTimeOffset? cleanupStartedAt = null;
        DateTimeOffset? cleanupCompletedAt = null;
        DateTimeOffset? failureRunnerSnapshotStartedAt = null;
        QwenRunnerObservation? previousRunnerSnapshot = null;
        QwenRunnerObservation? earlierRunnerSnapshot = null;
        QwenTimeoutRunnerSnapshot? timeoutRunnerSnapshot = null;
        QwenTimeoutRunnerSnapshot? postTimeoutRunnerSnapshot = null;
        QwenRunnerComparison? runnerComparison = null;
        QwenRunnerComparison? preTimeoutRunnerComparison = null;
        string? snapshotFailure = null;
        var timeoutCaptureGate = new object();
        Task<RuntimeSnapshotCapture>? timeoutCaptureTask = null;
        var runtimeDiagnostics = new FabricRunDiagnostics();
        LocalOllamaRuntime? runtime = null;
        CompatibleInferenceProvider? bootstrap = null;
        CompatibleInferenceProvider? provider = null;
        var runtimeStarted = false;
        var pid = (int?)null;
        var version = "";
        var failureClass = (string?)null;
        var failure = (string?)null;
        var cleanupVerified = false;
        var summary = (VariantReport?)null;
        ProviderSmokeResources? resourcesBefore = null;
        var recurrentFailureIntents = Array.Empty<string>();
        QwenStoreSnapshot? storeAfter = null;
        bool? storeUnchanged = null;
        QwenStoreIntegrity? benchmarkStoreIntegrity = null;
        int? failureRunnerPort = null;
        DateTimeOffset? failureObservedAt = null;
        string? failureStage = null;
        JsonElement? failureRunnerSnapshot = null;
        string? failureRunnerHealth = null;
        string? failureDiagnosticsError = null;
        object? runtimeOutputAfterCleanup = null;
        string? currentCaseId = null;
        var caseStarted = false;
        var currentReport = new Qwen35BenchmarkReport(1, Guid.NewGuid(), started, null,
            "RUNNING", null, null, model.Id, model.Digest, Environment.OSVersion.VersionString,
            Environment.ProcessorCount, model.Quantization, version, null, null,
            phiBaselinePath, baseline.ModelId, "D", baseline.DirectPasses,
            baseline.RepairPasses, baseline.Fallbacks, "Reduced",
            "temperature=0; seed=omitted; top_p=omitted; num_ctx=8192; num_predict=1536; max one existing repair",
            cases.Length, null, recurrentFailureIntents, [], null, false, "PENDING REVIEW");
        void SaveProgress()
        {
            var status = Qwen35BenchmarkStatus(records.Count, cases.Length, caseStarted, failure is not null);
            var completed = records.ToDictionary(item => item.CaseId, StringComparer.Ordinal);
            ImmutableArray<Qwen35BenchmarkRequest> requestSnapshot;
            ImmutableArray<FabricDeadlineObservation> schedulerSnapshot;
            lock (requestsGate)
            {
                requestSnapshot = generateRequests.ToImmutableArray();
                schedulerSnapshot = schedulerDeadlines.ToImmutableArray();
            }
            currentReport = currentReport with
            {
                CompletedAt = status is "Completed" or "BenchmarkTechnicallyBlocked" or "FailedAfterCases"
                    ? DateTimeOffset.UtcNow : null,
                Status = status,
                FailureClass = failureClass,
                Failure = failure,
                OllamaVersion = version,
                RuntimeExecutablePath = runtimeDiagnostics.RuntimeExecutablePath,
                RuntimeProcessId = pid,
                Summary = summary,
                RecurrentFailureIntents = recurrentFailureIntents,
                Cases = records.ToImmutable(),
                ResourcesBeforeBenchmark = resourcesBefore,
                RuntimeCleanupVerified = cleanupVerified,
                StoreUnchanged = storeUnchanged,
                StoreIntegrity = benchmarkStoreIntegrity,
                StoreSnapshotBeforeSha256 = storeBefore.SnapshotSha256,
                StoreSnapshotAfterSha256 = storeAfter?.SnapshotSha256,
                ExpectedOllamaVersion = expectedRuntimeVersion,
                SelectedRuntimeExecutablePath = isolatedRuntimeExecutable,
                GenerateSendAttempts = requestSnapshot,
                FailureObservedAt = failureObservedAt,
                FailureStage = failureStage,
                FailureRunnerPort = failureRunnerPort,
                FailureRunnerSnapshot = failureRunnerSnapshot,
                FailureRunnerHealth = failureRunnerHealth,
                FailureDiagnosticsError = failureDiagnosticsError,
                RuntimeOutputAfterCleanup = runtimeOutputAfterCleanup,
                RuntimeExitCodeAfterCleanup = runtimeDiagnostics.RuntimeProcessExitCode,
                RuntimeStartedAt = runtimeDiagnostics.RuntimeProcessStarted.CompletedAt,
                RuntimeListeningAt = runtimeDiagnostics.ListenerReady.CompletedAt,
                InventoryVerifiedAt = inventoryVerifiedAt,
                CaseStartedAt = caseStartedAt,
                CleanupStartedAt = cleanupStartedAt,
                CleanupCompletedAt = cleanupCompletedAt,
                SchedulerDeadlines = schedulerSnapshot,
                PreviousRunnerSnapshot = previousRunnerSnapshot,
                FailureRunnerSnapshotStartedAt = failureRunnerSnapshotStartedAt,
                Timeout = BuildQwenTimeoutDiagnostic(requestSnapshot, schedulerSnapshot),
                TimeoutRunnerSnapshot = timeoutRunnerSnapshot,
                PostTimeoutRunnerSnapshot = postTimeoutRunnerSnapshot,
                SnapshotFailure = snapshotFailure,
                RunnerComparison = runnerComparison,
                EarlierRunnerSnapshot = earlierRunnerSnapshot,
                PreTimeoutRunnerComparison = preTimeoutRunnerComparison,
                CurrentCaseId = currentCaseId,
                CaseStates = cases.Select(item =>
                {
                    if (completed.TryGetValue(item.Id, out var completedCase))
                    {
                        var result = completedCase.Result;
                        var caseStatus = result.Fallback ? "Fallback" :
                            !result.ModelQualityAccepted ? "ModelRejected" :
                            result.RepairRequired ? "RepairPassed" : "DirectPassed";
                        return new Qwen35BenchmarkCaseState(item.Id, item.Intent.ToString(), caseStatus);
                    }
                    return new Qwen35BenchmarkCaseState(item.Id, item.Intent.ToString(),
                        item.Id == currentCaseId
                            ? failure is null ? "Running" : "TechnicalFailure"
                            : "NotStarted");
                }).ToImmutableArray()
            };
            WriteJsonAtomically(reportPath, currentReport);
        }
        SaveProgress();
        try
        {
            var metrics = new NativeMetrics();
            using var resourceGate = new SemaphoreSlim(1, 1);
            if (fixture is null)
                resourcesBefore = await CaptureSmokeResourcesAsync(metrics, resourceGate,
                    CancellationToken.None).ConfigureAwait(false);
            Uri actualEndpoint;
            int runtimePid;
            if (fixture is null)
            {
                runtime = new LocalOllamaRuntime(endpoint, root,
                    isolatedRuntimeExecutable is null ? AetherOllamaExecutable.Find : () => isolatedRuntimeExecutable,
                    AetherOllamaExecutable.ReadSignatureAsync, captureProcessOutput: true,
                    enableDebugLogging: true, modelStorePath: modelStore,
                    storeOwnershipPath: ownershipPath,
                    modelStoreAccess: AetherLocalAiStoreContract.ModelStoreAccess,
                    runId: AetherLocalAiStoreContract.RunId,
                    expectedStoreIdentity: AetherLocalAiStoreContract.ExpectedStoreIdentity);
                bootstrap = new CompatibleInferenceProvider("aether.qwen35.benchmark.bootstrap",
                    FabricProviderKind.Ollama, endpoint);
                actualEndpoint = await runtime.EnsureAvailableAsync(bootstrap, model,
                    runtimeDiagnostics, CancellationToken.None).ConfigureAwait(false);
                runtimeStarted = runtimeDiagnostics.RuntimeStartedByAether == true;
                if (actualEndpoint != endpoint || runtimeDiagnostics.RuntimeStartedByAether != true ||
                    runtimeDiagnostics.RuntimeStoreVerified != true ||
                    runtimeDiagnostics.RuntimeProcessId is not { } startedPid ||
                    !LocalOllamaRuntime.IsListenerOwnedBy(actualEndpoint.Port, startedPid))
                    throw new InvalidDataException("Der Qwen-Golden-Benchmark besitzt keinen eindeutigen AETHER-Runtime-Lease.");
                runtimePid = startedPid;
                runtimeStarted = true;
                pid = runtimePid;
            }
            else
            {
                actualEndpoint = fixture.Start(root, model, cases);
                runtimePid = Environment.ProcessId;
            }
            provider = new CompatibleInferenceProvider("aether.qwen35.benchmark",
                FabricProviderKind.Ollama, actualEndpoint,
                runtimePolicy: AetherModelRuntimePolicy.Default);
            version = await ReadAndCheckQwenOllamaVersionAsync(provider,
                CancellationToken.None, expectedRuntimeVersion).ConfigureAwait(false);
            await provider.CheckModelAsync(model, CancellationToken.None).ConfigureAwait(false);
            if (provider.LastInventory is not { Reachable: true, Found: true } inventory ||
                !string.Equals(inventory.ActualDigest, model.Digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Der Benchmark-Provider bestätigte das Qwen-Modell-Digest nicht.");
            inventoryVerifiedAt = DateTimeOffset.UtcNow;
            if (await provider.IsLoadedAsync(model, CancellationToken.None).ConfigureAwait(false))
                throw new InvalidDataException("Qwen3.5 war vor dem Golden-Benchmark bereits resident.");
            if (fixture is null)
                runnerSampling = ObserveQwenRunnerRingAsync(runtimePid, actualEndpoint.Port,
                    runnerSamples, runnerSamplesGate, runnerSamplingCancellation.Token);

            void BeginTimeoutSnapshot(FabricDeadlineObservation observation)
            {
                if (observation.CancelledAt is not { } timeoutAt) return;
                lock (timeoutCaptureGate)
                {
                    if (timeoutCaptureTask is not null) return;
                    var validSamples = SnapshotQwenRunnerRing(runnerSamples, runnerSamplesGate)
                        .Where(sample => sample.Failure is null && sample.Snapshot is not null &&
                            sample.CapturedAt <= timeoutAt).ToArray();
                    previousRunnerSnapshot = validSamples.LastOrDefault();
                    earlierRunnerSnapshot = validSamples.Length >= 2 ? validSamples[^2] : null;
                    failureRunnerSnapshotStartedAt = DateTimeOffset.UtcNow;
                    if (fixture is null)
                    {
                        try
                        {
                            var previous = ReadQwenTimeoutSnapshot(previousRunnerSnapshot?.Snapshot,
                                null, runtimePid, actualEndpoint.Port);
                            var immediate = CaptureQwenImmediateTimeoutSnapshot(previous, observation.Phase,
                                runtimePid, actualEndpoint.Port);
                            timeoutRunnerSnapshot = immediate.Snapshot;
                            snapshotFailure = immediate.Failure;
                        }
                        catch (Exception ex) when (ex is IOException or InvalidOperationException or
                            UnauthorizedAccessException or Win32Exception or JsonException or
                            ArgumentException or NotSupportedException)
                        {
                            snapshotFailure = DescribeFailure(ex);
                        }
                    }
                    timeoutCaptureTask = fixture is null
                        ? CaptureRuntimeProcessSnapshotAsync(runtimePid, actualEndpoint.Port, null)
                        : fixture.CaptureTimeoutSnapshotAsync();
                }
            }

            var currentHardware = fixture?.Hardware ??
                await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
            using var scheduler = new AetherInferenceScheduler(
                new AetherResourceGovernor(() => currentHardware,
                    async (_, token) => currentHardware = fixture?.Hardware ??
                        await ReadHardwareAsync(token).ConfigureAwait(false)),
                new AetherModelTelemetry(), maximumConcurrentRequests: 1,
                providerControlsInferenceDeadline: true,
                acceptanceSchedulerDeadline: fixture?.SchedulerDeadline,
                observeAcceptanceDeadline: observation =>
                {
                    lock (requestsGate) schedulerDeadlines.Add(observation);
                    BeginTimeoutSnapshot(observation);
                });
            var assistant = new AetherAssistant(scheduler);
            var results = ImmutableArray.CreateBuilder<CaseResult>(cases.Length);
            var providerFailures = 0;
            for (var index = 0; index < cases.Length; index++)
            {
                var goldenCase = cases[index];
                currentCaseId = goldenCase.Id;
                caseStartedAt = DateTimeOffset.UtcNow;
                string? currentRequestStage = null;
                fixture?.SetCurrentCase(goldenCase);
                caseStarted = true;
                SaveProgress();
                var before = fixture is null ? await CaptureSmokeResourcesAsync(metrics, resourceGate,
                    CancellationToken.None).ConfigureAwait(false) : null;
                CaseResult result;
                try
                {
                    result = await RunCaseAsync(assistant, provider, model, goldenCase,
                        "D", PromptStrategy.Reduced, CancellationToken.None,
                        actorPrefix: "Qwen35SmallTier",
                        acceptanceInference: (inferenceModel, request, token) =>
                        {
                            var existingObserver = request.ObserveInferenceMilestone;
                            var existingResponseObserver = request.ObserveProviderResponse;
                            var existingChunkObserver = request.ObserveStreamChunk;
                            var existingDeadlineObserver = request.ObserveDeadline;
                            var stage = IsRepair(request.Prompt) ? "Repair" : "Initial";
                            currentRequestStage = stage;
                            var requestIndex = -1;
                            var pendingDeadlines = ImmutableArray<FabricDeadlineObservation>.Empty;
                            var observedRequest = request with
                            {
                                ObserveInferenceMilestone = (milestone, at) =>
                                {
                                    if (milestone == FabricInferenceMilestone.RequestSent)
                                    {
                                        lock (requestsGate)
                                        {
                                            requestIndex = generateRequests.Count;
                                            generateRequests.Add(new(generateRequests.Count + 1,
                                                goldenCase.Id, stage, at, request.Think == true)
                                            { ProviderDeadlines = pendingDeadlines });
                                        }
                                    }
                                    else
                                    {
                                        lock (requestsGate)
                                            if (requestIndex >= 0)
                                            {
                                                var previous = generateRequests[requestIndex];
                                                generateRequests[requestIndex] = milestone switch
                                                {
                                                    FabricInferenceMilestone.ModelReady => previous with { ModelReadyAt = at },
                                                    FabricInferenceMilestone.ResponseBodyOpened => previous with { ResponseBodyOpenedAt = at },
                                                    FabricInferenceMilestone.Completed => previous with { StreamCompletedAt = at },
                                                    _ => previous
                                                };
                                            }
                                    }
                                    existingObserver?.Invoke(milestone, at);
                                },
                                ObserveProviderResponse = observation =>
                                {
                                    lock (requestsGate)
                                        if (requestIndex >= 0)
                                            generateRequests[requestIndex] = generateRequests[requestIndex] with
                                                { HttpStatus = observation.StatusCode, ResponseHeadersAt = observation.ReceivedAt };
                                    existingResponseObserver?.Invoke(observation);
                                },
                                ObserveStreamChunk = chunk =>
                                {
                                    lock (requestsGate)
                                        if (requestIndex >= 0)
                                        {
                                            var previous = generateRequests[requestIndex];
                                            var observedAt = DateTimeOffset.UtcNow;
                                            generateRequests[requestIndex] = previous with
                                            {
                                                FirstStreamChunkAt = previous.FirstStreamChunkAt ?? observedAt,
                                                FirstThinkingAt = previous.FirstThinkingAt ??
                                                    (chunk.ThinkingFieldObserved ? observedAt : null),
                                                FirstVisibleResponseAt = previous.FirstVisibleResponseAt ??
                                                    (chunk.ResponseCharacters > 0 ? observedAt : null),
                                                FinalChunkAt = previous.FinalChunkAt ??
                                                    (chunk.Done == true ? observedAt : null),
                                                ObservedChunks = previous.ObservedChunks + 1,
                                                VisibleResponseChunks = previous.VisibleResponseChunks +
                                                    (chunk.ResponseCharacters > 0 ? 1 : 0),
                                                VisibleCharacters = previous.VisibleCharacters + chunk.ResponseCharacters,
                                                ThinkingFieldObserved = previous.ThinkingFieldObserved || chunk.ThinkingFieldObserved,
                                                ThinkingCharacters = previous.ThinkingCharacters + chunk.ThinkingCharacters,
                                                CompletionObserved = previous.CompletionObserved || chunk.Done == true
                                            };
                                        }
                                    existingChunkObserver?.Invoke(chunk);
                                },
                                ObserveDeadline = observation =>
                                {
                                    lock (requestsGate)
                                    {
                                        if (requestIndex >= 0)
                                        {
                                            var previous = generateRequests[requestIndex];
                                            generateRequests[requestIndex] = previous with
                                                { ProviderDeadlines = previous.ProviderDeadlines.Add(observation) };
                                        }
                                        else
                                            pendingDeadlines = pendingDeadlines.Add(observation);
                                    }
                                    BeginTimeoutSnapshot(observation);
                                    existingDeadlineObserver?.Invoke(observation);
                                }
                            };
                            return InferQwenGoldenRequestAsync(provider, inferenceModel,
                                observedRequest, token, fixture?.ColdLoadBudget);
                        })
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    failureObservedAt ??= DateTimeOffset.UtcNow;
                    failureStage ??= currentRequestStage;
                    providerFailures++;
                    failureClass ??= ex is OllamaStreamException streamError
                        ? streamError.FailureKind.ToString()
                        : ex.GetType().Name;
                    failure ??= DescribeFailure(ex);
                    SaveProgress();
                    if (ex is (OllamaStreamException or OllamaHttpException or
                        FabricRuntimeTimeoutException or OperationCanceledException))
                    {
                        try
                        {
                            failureRunnerPort = ReadRunnerPort(ex);
                            DateTimeOffset? timeoutAt;
                            lock (requestsGate)
                                timeoutAt = BuildQwenTimeoutDiagnostic(generateRequests.ToImmutableArray(),
                                    schedulerDeadlines.ToImmutableArray())?.TimeoutAt;
                            Task<RuntimeSnapshotCapture>? startedCapture;
                            lock (timeoutCaptureGate) startedCapture = timeoutCaptureTask;
                            if (startedCapture is null && fixture is null)
                            {
                                previousRunnerSnapshot = SnapshotQwenRunnerRing(runnerSamples, runnerSamplesGate)
                                    .LastOrDefault(sample => sample.Failure is null && sample.Snapshot is not null &&
                                        sample.CapturedAt <= (timeoutAt ?? failureObservedAt));
                                failureRunnerSnapshotStartedAt = DateTimeOffset.UtcNow;
                                startedCapture = CaptureRuntimeProcessSnapshotAsync(runtimePid,
                                    actualEndpoint.Port, failureRunnerPort);
                            }
                            var capture = startedCapture is null
                                ? new RuntimeSnapshotCapture(null, "SnapshotNotStarted")
                                : await startedCapture.ConfigureAwait(false);
                            failureRunnerSnapshot = capture.Snapshot;
                            failureDiagnosticsError = capture.Failure;
                            if (capture.Failure is not null)
                                snapshotFailure = snapshotFailure is null ? capture.Failure :
                                    snapshotFailure + "; " + capture.Failure;
                            failureRunnerPort ??= ReadRunnerPort(capture.Snapshot);
                            if (fixture is null)
                                failureRunnerHealth = await ProbeRunnerHealthAsync(capture.Snapshot,
                                    failureRunnerPort).ConfigureAwait(false);
                            var previous = ReadQwenTimeoutSnapshot(previousRunnerSnapshot?.Snapshot,
                                null, runtimePid, actualEndpoint.Port);
                            var earlier = ReadQwenTimeoutSnapshot(earlierRunnerSnapshot?.Snapshot,
                                null, runtimePid, actualEndpoint.Port);
                            if (earlier is not null && previousRunnerSnapshot?.Snapshot is not null)
                            {
                                previous = ReadQwenTimeoutSnapshot(previousRunnerSnapshot.Snapshot,
                                    null, runtimePid, actualEndpoint.Port, earlier);
                                preTimeoutRunnerComparison = CompareQwenRunnerSnapshots(earlier, previous, timeoutAt);
                            }
                            string? timeoutPhase;
                            lock (requestsGate)
                                timeoutPhase = BuildQwenTimeoutDiagnostic(generateRequests.ToImmutableArray(),
                                    schedulerDeadlines.ToImmutableArray())?.TimeoutPhase;
                            postTimeoutRunnerSnapshot = ReadQwenTimeoutSnapshot(capture.Snapshot,
                                timeoutPhase, runtimePid, actualEndpoint.Port, previous);
                            if (capture.Snapshot is not null && postTimeoutRunnerSnapshot is null)
                                snapshotFailure ??= "RunnerSnapshotInvalidOrAmbiguous";
                            if (timeoutRunnerSnapshot is not null)
                                timeoutRunnerSnapshot = timeoutRunnerSnapshot with { TimeoutPhase = timeoutPhase };
                            runnerComparison = CompareQwenRunnerSnapshots(previous, timeoutRunnerSnapshot, timeoutAt);
                        }
                        catch (Exception diagnosticError) when (diagnosticError is IOException or
                            InvalidOperationException or HttpRequestException or UnauthorizedAccessException or
                            Win32Exception or JsonException)
                        {
                            failureDiagnosticsError = DescribeFailure(diagnosticError);
                            snapshotFailure = failureDiagnosticsError;
                            runnerComparison = CompareQwenRunnerSnapshots(null, null, null);
                        }
                    }
                    if (results.Count > 0)
                        summary = SummarizeVariant("D", PromptStrategy.Reduced.ToString(),
                            "temperature=0; seed=omitted; top_p=omitted; num_ctx=8192; num_predict=1536",
                            results.ToImmutable(), cases.Length, providerFailures);
                    SaveProgress();
                    break;
                }
                if (result.Transcripts.Count(trace => trace.Stage == "Repair") > 1)
                    throw new InvalidDataException("Der bestehende AETHER-Repairvertrag wurde im Qwen-Lauf überschritten.");
                records.Add(new(goldenCase.Id, result, before, null, null)
                    { CaseStartedAt = caseStartedAt });
                results.Add(result);
                currentCaseId = null;
                Console.WriteLine($"D/{goldenCase.Id}: {result.AnswerSource}; " +
                    $"modelQuality={result.ModelQualityAccepted}; product={result.ProductAnswerAccepted}; " +
                    $"context={result.ContextCharacters}; tokens={TokenTotal(result.InitialInputTokens, result.InitialOutputTokens, result.RepairInputTokens, result.RepairOutputTokens)}");
                summary = SummarizeVariant("D", PromptStrategy.Reduced.ToString(),
                    "temperature=0; seed=omitted; top_p=omitted; num_ctx=8192; num_predict=1536",
                    results.ToImmutable(), cases.Length, providerFailures);
                SaveProgress();
                var after = fixture is null ? await CaptureSmokeResourcesAsync(metrics, resourceGate,
                    CancellationToken.None).ConfigureAwait(false) : null;
                var runnerSnapshot = fixture is null
                    ? await CaptureRuntimeProcessSnapshotAsync(runtimePid, actualEndpoint.Port, null).ConfigureAwait(false)
                    : new RuntimeSnapshotCapture(null, null);
                records[index] = records[index] with
                {
                    ResourcesAfter = after,
                    RunnerSnapshotAfter = runnerSnapshot.Snapshot
                };
                SaveProgress();
                if (fixture is null)
                    currentHardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
                if (failure is not null) break;
            }
            if (failure is null && records.Count != cases.Length)
                throw new InvalidDataException($"Der Lauf endete nach {records.Count} von 18 Cases.");
            if (failure is null)
            {
                recurrentFailureIntents = records.Select(item => item.Result)
                    .Where(item => !item.ModelQualityAccepted)
                    .GroupBy(item => item.Intent, StringComparer.Ordinal)
                    .Where(group => group.Select(item => item.CaseId).Distinct(StringComparer.Ordinal).Count() >= 2)
                    .Select(group => group.Key).Order(StringComparer.Ordinal).ToArray();
                summary = SummarizeVariant("D", PromptStrategy.Reduced.ToString(),
                    "temperature=0; seed=omitted; top_p=omitted; num_ctx=8192; num_predict=1536",
                    records.Select(item => item.Result).ToImmutableArray(), cases.Length, providerFailures);
                currentReport = currentReport with
                {
                    Status = "COMPLETED",
                    CompletedAt = DateTimeOffset.UtcNow,
                    FailureClass = null,
                    Failure = null,
                    OllamaVersion = version,
                    Summary = summary,
                    RecurrentFailureIntents = recurrentFailureIntents,
                    Cases = records.ToImmutable(),
                    Decision = "PENDING MANUAL QUALITY REVIEW"
                };
                SaveProgress();
            }
        }
        catch (Exception ex)
        {
            failureClass ??= ex.GetType().Name;
            failure ??= DescribeFailure(ex);
            Console.Error.WriteLine("QWEN3.5-2B GOLDEN BENCHMARK BLOCKED: " + failureClass + ": " + failure);
        }
        finally
        {
            cleanupStartedAt = DateTimeOffset.UtcNow;
            runnerSamplingCancellation.Cancel();
            if (runnerSampling is not null)
            {
                try { await runnerSampling.ConfigureAwait(false); }
                catch (OperationCanceledException) when (runnerSamplingCancellation.IsCancellationRequested) { }
            }
            provider?.Dispose();
            if (fixture is not null)
                cleanupVerified = await fixture.StopAsync(root).ConfigureAwait(false);
            else if (runtimeStarted || runtimeDiagnostics.RuntimeStartedByAether == true)
            {
                try
                {
                    pid ??= runtimeDiagnostics.RuntimeProcessId;
                    await LocalOllamaRuntime.StopOwnedAsync(runtimeDiagnostics).ConfigureAwait(false);
                    if (failure is not null && runtime is not null)
                    {
                        try
                        {
                            runtimeOutputAfterCleanup = SummarizeRuntimeOutput(
                                await runtime.ReadCapturedOutputAsync().ConfigureAwait(false));
                        }
                        catch (Exception diagnosticError) when (diagnosticError is IOException or
                            InvalidOperationException)
                        {
                            var outputError = DescribeFailure(diagnosticError);
                            failureDiagnosticsError = failureDiagnosticsError is null
                                ? outputError : failureDiagnosticsError + "; " + outputError;
                        }
                    }
                    var leaseRemoved = !File.Exists(Path.Combine(root,
                        AetherLocalAiStoreContract.RuntimeLeaseFileName));
                    var listenerStopped = !IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                        .Any(listener => listener.Port == endpoint.Port);
                    cleanupVerified = leaseRemoved && listenerStopped && IsProcessStopped(pid);
                    if (!cleanupVerified)
                    {
                        failureClass ??= "CleanupFailure";
                        failure ??= "AETHER Runtime, Listener oder Lease wurden nach dem Benchmark nicht sauber beendet.";
                    }
                }
                catch (Exception ex)
                {
                    cleanupVerified = false;
                    failureClass ??= "CleanupFailure";
                    failure ??= DescribeFailure(ex);
                }
            }
            else
                cleanupVerified = !File.Exists(Path.Combine(root,
                        AetherLocalAiStoreContract.RuntimeLeaseFileName)) &&
                    !IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                        .Any(listener => listener.Port == endpoint.Port);
            bootstrap?.Dispose();
            cleanupCompletedAt = DateTimeOffset.UtcNow;
            try
            {
                if (!cleanupVerified)
                    throw new InvalidOperationException("Der Store-Snapshot erfordert eine beendete Runtime.");
                storeAfter = CaptureQwenStoreSnapshot(modelStore, ownershipPath);
                storeUnchanged = StoreSnapshotsEqual(storeBefore, storeAfter);
                benchmarkStoreIntegrity = EvaluateQwenStoreIntegrity(storeBefore, storeAfter);
                if (!benchmarkStoreIntegrity.Accepted)
                    throw new InvalidDataException(benchmarkStoreIntegrity.Failure);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                InvalidOperationException or ArgumentException)
            {
                failureClass ??= "StoreIntegrityFailure";
                failure ??= DescribeFailure(ex);
            }
            currentReport = currentReport with
            {
                CompletedAt = DateTimeOffset.UtcNow,
                Status = failure is null && records.Count == cases.Length ? "COMPLETED" : "ABORTED",
                FailureClass = failureClass,
                Failure = failure,
                OllamaVersion = version,
                Summary = summary,
                RecurrentFailureIntents = recurrentFailureIntents,
                Cases = records.ToImmutable(),
                ResourcesBeforeBenchmark = resourcesBefore,
                RuntimeCleanupVerified = cleanupVerified
            };
            SaveProgress();
        }
        return failure is null && cleanupVerified && records.Count == 18 ? 0 : 1;
    }

    private static (string ModelId, int DirectPasses, int RepairPasses, int Fallbacks)
        ReadPhiBaselineForQwen(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = document.RootElement;
        var modelId = root.GetProperty("modelId").GetString()
            ?? throw new InvalidDataException("Der Phi-Baselinebericht enthält keine Modell-ID.");
        var variants = root.GetProperty("variants").EnumerateArray().ToArray();
        var baseline = variants.SingleOrDefault(item =>
            item.GetProperty("id").GetString() == "D");
        if (baseline.ValueKind == JsonValueKind.Undefined)
            throw new InvalidDataException("Der Phi-Baselinebericht enthält keine Reduced-Context-D-Variante.");
        if (baseline.GetProperty("caseCount").GetInt32() != 18 ||
            baseline.GetProperty("promptStrategy").GetString() != "Reduced")
            throw new InvalidDataException("Die Phi-D-Baseline ist nicht mit den 18 Reduced-Context-Cases vergleichbar.");
        return (modelId, baseline.GetProperty("directModelPasses").GetInt32(),
            baseline.GetProperty("repairPasses").GetInt32(),
            baseline.GetProperty("fallbacks").GetInt32());
    }
}
