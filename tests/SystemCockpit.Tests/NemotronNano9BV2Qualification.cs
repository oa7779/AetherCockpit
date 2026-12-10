using System.IO;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AetherOperations;
using AetherOperations.Intelligence;
using AetherOperations.Platform;

internal static partial class PhiModelDecisionBenchmark
{
    private sealed record NemotronNanoCandidateProfile(
        string DisplayName,
        string LabelPrefix,
        string ArtifactSlug,
        string CandidateId,
        string ModelHash,
        long ModelBytes,
        string ModelRepository,
        string ModelRevision,
        string GgufRepository,
        string GgufRevision,
        string ModelFile,
        string TemplateHash,
        string TemplateRepository,
        string TemplateRevision,
        string CandidateLockHash,
        string? TemplateArtifactSlug = null,
        string? PreflightSuffix = null)
    {
        public string CandidateLockFile => $"aether-{ArtifactSlug}-candidate-lock.json";
        public string PreflightFile => $"aether-{ArtifactSlug}-preflight{PreflightSuffix}.json";
        public string PreflightMarkdownFile => $"aether-{ArtifactSlug}-preflight{PreflightSuffix}.md";
        public string AcceptanceFile => $"aether-{ArtifactSlug}-offline-acceptance.md";
        public string MarkerFile => $"{ArtifactSlug}-one-shot.json";
        public string QualificationFile => $"aether-{ArtifactSlug}-semantic-qualification.json";
        public string QualificationMarkdownFile => $"aether-{ArtifactSlug}-semantic-qualification.md";
        public string TemplateFile => $"artifacts/{TemplateArtifactSlug ?? ArtifactSlug}-chat-template.jinja";
        public string StoreDirectory => $"{ArtifactSlug}-q4km-{ModelHash[..12]}";
        public string OfflineAcceptance =>
            $"AETHER {LabelPrefix} OFFLINE ACCEPTED FOR ONE QUALIFICATION";

        public string DecisionLabel(NemotronSemanticDecision decision) => decision switch
        {
            NemotronSemanticDecision.Qualified => $"{LabelPrefix} SEMANTIC RENDERER QUALIFIED",
            NemotronSemanticDecision.Borderline => $"{LabelPrefix} SEMANTIC RENDERER BORDERLINE",
            NemotronSemanticDecision.NotQualified => $"{LabelPrefix} SEMANTIC RENDERER NOT QUALIFIED",
            NemotronSemanticDecision.TechnicallyIncomplete => $"{LabelPrefix} QUALIFICATION TECHNICALLY INCOMPLETE",
            _ => throw new ArgumentOutOfRangeException(nameof(decision))
        };
    }

    private static readonly NemotronNanoCandidateProfile NemotronNano9B = new(
        "Nemotron Nano 9B v2", "NEMOTRON NANO 9B V2", "nemotron-nano-9b-v2",
        "nemotron-nano-9b-v2-q4km",
        "671818d4ff3ee6c65330643d6128644f5554975b2ad66b239cc67275b320182e",
        5510471392,
        "nvidia/NVIDIA-Nemotron-Nano-9B-v2", "6533e8de2c68e4536bf7c411d7a3ce5734111476",
        "QuantFactory/NVIDIA-Nemotron-Nano-9B-v2-GGUF", "356a6008bf0d034a060c0ca8df71342c1d34dfad",
        "NVIDIA-Nemotron-Nano-9B-v2.Q4_K_M.gguf",
        "b7a3a520a4bc1beae6a25d615f9215580df8eea926f488256c2bef74039433c0",
        "nvidia/NVIDIA-Nemotron-Nano-9B-v2", "6533e8de2c68e4536bf7c411d7a3ce5734111476",
        "2e46feafa1b024ac33616ab1a654addba8eaca7be79dc32deea311a34864797b");

    private static readonly NemotronNanoCandidateProfile NemotronNano12B = new(
        "Nemotron Nano 12B v2", "NEMOTRON NANO 12B V2", "nemotron-nano-12b-v2",
        "nemotron-nano-12b-v2-q4km",
        "1ad1588e11778deb39a597523a4985289ce93626ae67bb3d762797b7c22dd28f",
        7494497792,
        "nvidia/NVIDIA-Nemotron-Nano-12B-v2", "e0f634fb90fa3ec7ff7beb7c04e93be43e9c5ba8",
        "bartowski/nvidia_NVIDIA-Nemotron-Nano-12B-v2-GGUF", "3b29fb40f461e365c311e2cc3f27e42972e25457",
        "nvidia_NVIDIA-Nemotron-Nano-12B-v2-Q4_K_M.gguf",
        "b7a3a520a4bc1beae6a25d615f9215580df8eea926f488256c2bef74039433c0",
        "nvidia/NVIDIA-Nemotron-Nano-12B-v2", "e0f634fb90fa3ec7ff7beb7c04e93be43e9c5ba8",
        "bdf20631a3db6ec2fd1b638c20596bebf3df117615eaa631173a8283cf4e43c1");

    private static readonly NemotronNanoCandidateProfile NemotronNano12BAlexcovo = new(
        "Nemotron Nano 12B v2 Alexcovo", "NEMOTRON NANO 12B V2",
        "nemotron-nano-12b-v2-alexcovo", "nemotron-nano-12b-v2-q4km",
        "11b05543ddecf2a524707475ea6dec78d16c059001b6a108415ad97317f6767d",
        7494497504,
        "nvidia/NVIDIA-Nemotron-Nano-12B-v2", "e0f634fb90fa3ec7ff7beb7c04e93be43e9c5ba8",
        "alexcovo/NVIDIA-Nemotron-Nano-12B-v2-Q4_K_M-GGUF",
        "641e7929f171a094472536adac9fddf45b02726f",
        "nvidia-nemotron-nano-12b-v2-q4_k_m.gguf",
        "b7a3a520a4bc1beae6a25d615f9215580df8eea926f488256c2bef74039433c0",
        "nvidia/NVIDIA-Nemotron-Nano-12B-v2", "e0f634fb90fa3ec7ff7beb7c04e93be43e9c5ba8",
        "49e4a5b5f81dbcd684ba065fbc9b036054cabf2b7f4dd2f5a47b8b2270a9d981",
        "nemotron-nano-12b-v2-alexcovo");

    private static readonly NemotronNanoCandidateProfile NemotronNano9BBartowski = new(
        "Nemotron Nano 9B v2", "NEMOTRON NANO 9B V2", "nemotron-nano-9b-v2-bartowski",
        "nemotron-nano-9b-v2-q4km",
        "be84528231457f766a35612386e2638d9af10beb10a9d8d23f0cc73c20818da7",
        6525629280,
        "nvidia/NVIDIA-Nemotron-Nano-9B-v2", "6533e8de2c68e4536bf7c411d7a3ce5734111476",
        "bartowski/nvidia_NVIDIA-Nemotron-Nano-9B-v2-GGUF", "b2daccafb3d123ea94653720a0db1f5db9c698ff",
        "nvidia_NVIDIA-Nemotron-Nano-9B-v2-Q4_K_M.gguf",
        "b7a3a520a4bc1beae6a25d615f9215580df8eea926f488256c2bef74039433c0",
        "nvidia/NVIDIA-Nemotron-Nano-9B-v2", "6533e8de2c68e4536bf7c411d7a3ce5734111476",
        "ebaef90a2a9f24e8a2452c49c6fade99a1f80e20a073b4043291b17e1fbe42d5",
        "nemotron-nano-9b-v2", "-recheck");

    public static async Task<int> RunNemotronNano9BV2PreflightAsync()
        => await RunNemotronNanoPreflightAsync(NemotronNano9B).ConfigureAwait(false);

    public static async Task<int> RunNemotronNano9BBartowskiV2PreflightAsync()
        => await RunNemotronNanoPreflightAsync(NemotronNano9BBartowski).ConfigureAwait(false);

    public static async Task<int> RunNemotronNano12BV2PreflightAsync()
        => await RunNemotronNanoPreflightAsync(NemotronNano12B).ConfigureAwait(false);

    public static async Task<int> RunNemotronNano12BAlexcovoV2PreflightAsync()
        => await RunNemotronNanoPreflightAsync(NemotronNano12BAlexcovo).ConfigureAwait(false);

    private static async Task<int> RunNemotronNanoPreflightAsync(NemotronNanoCandidateProfile profile)
    {
        var artifactRoot = Path.GetFullPath("artifacts");
        var candidatePath = Path.Combine(artifactRoot, profile.CandidateLockFile);
        var preflightPath = Path.Combine(artifactRoot, profile.PreflightFile);
        var markdownPath = Path.Combine(artifactRoot, profile.PreflightMarkdownFile);
        EnsureNemotronNanoNewPath(preflightPath, profile);
        EnsureNemotronNanoNewPath(markdownPath, profile);

        using var candidateDocument = JsonDocument.Parse(File.ReadAllBytes(candidatePath));
        var candidate = candidateDocument.RootElement;
        var modelInfo = candidate.GetProperty("model");
        var runtimeInfo = candidate.GetProperty("runtime");
        var templateInfo = candidate.GetProperty("chatTemplate");
        var contractInfo = candidate.GetProperty("semanticContract");
        var candidateLockHash = LlamaAcceptanceRuntime.HashFile(candidatePath);
        var modelPath = modelInfo.GetProperty("path").GetString()!;
        var templatePath = Path.GetFullPath(templateInfo.GetProperty("path").GetString()!);
        var contractPath = Path.GetFullPath(contractInfo.GetProperty("path").GetString()!);
        var runtimeLock = Path.GetFullPath(runtimeInfo.GetProperty("candidateLockPath").GetString()!);
        var modelHashBefore = LlamaAcceptanceRuntime.HashFile(modelPath);
        var templateHashBefore = LlamaAcceptanceRuntime.HashFile(templatePath);
        var contractHashBefore = LlamaAcceptanceRuntime.HashFile(contractPath);
        RequireNemotronNanoLock(profile, candidate, candidatePath, modelHashBefore, templateHashBefore, contractHashBefore);
        LlamaAcceptanceRuntime.ValidateRuntimeArtifacts(runtimeLock);
        var runtimeLockHash = LlamaAcceptanceRuntime.HashFile(runtimeLock);
        var runtimeManifestPath = Path.Combine(LlamaAcceptanceRuntime.RuntimeRoot, "runtime-manifest.json");
        var runtimeManifestHashBefore = LlamaAcceptanceRuntime.HashFile(runtimeManifestPath);
        if (runtimeLockHash != runtimeInfo.GetProperty("candidateLockSha256").GetString() ||
            runtimeManifestHashBefore != runtimeInfo.GetProperty("manifestSha256").GetString())
            throw new InvalidDataException($"{profile.DisplayName} runtime hashes differ from the frozen candidate lock.");
        LlamaAcceptanceRuntime.CheckAvailability();
        EnsureNoActiveRuntimeLease(Path.Combine(LlamaAcceptanceRuntime.AcceptanceRoot,
            profile.StoreDirectory));

        var started = DateTimeOffset.UtcNow;
        var target = TargetInventory.Create($"Synthetic {profile.DisplayName} Golden Case",
            $"{profile.ArtifactSlug}-golden.invalid", TargetKind.LocalComputer, TransportKind.Simulated, simulated: true);
        var golden = CreateGoldenCases(target.Id, profile.CandidateId, started);
        ValidateGoldenCases(golden, target.Id);
        var engine = new AetherLocalAiV2();
        var prepared = golden.Select(item => engine.Prepare(item.Question, item.Evidence, item.SnapshotAt)).ToArray();
        var baselinePasses = golden.Select((item, index) =>
            Score(item, new AetherV2DeterministicRenderer().Render(prepared[index]).VisibleText).Length == 0)
            .Count(passed => passed);
        if (baselinePasses != 18)
            throw new InvalidDataException($"{profile.DisplayName} deterministic baseline is {baselinePasses}/18.");

        var hardwareBefore = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
        var runRoot = Path.Combine(LlamaAcceptanceRuntime.AcceptanceRoot,
            $"{profile.ArtifactSlug}-preflight-" + Guid.NewGuid().ToString("N"));
        var runtime = new LlamaAcceptanceRuntime(runRoot, modelPath, profile.ModelHash,
            profile.CandidateId, noWarmup: true, chatTemplatePath: templatePath,
            gpuLayers: runtimeInfo.GetProperty("gpuLayersRequested").GetInt32());
        using var client = CreateNemotronNanoClient();
        FabricHardware? hardwareAfterLoad = null;
        object? runtimeSnapshot = null;
        object? gpuAllocation = null;
        List<NemotronTokenBudget> tokenBudgets = [];
        Exception? preflightFailure = null;
        Exception? cleanupFailure = null;
        Exception? integrityFailure = null;
        bool templateMatches = false;
        bool emptyThinkingPrefix = false;
        bool listenerOwned = false;
        bool? listenerRemoved = null;
        try
        {
            await runtime.StartAsync(CancellationToken.None).ConfigureAwait(false);
            listenerOwned = runtime.IsOwnedListenerAlive();
            if (!listenerOwned)
                throw new InvalidOperationException($"{profile.DisplayName} listener is not owned.");
            var logs = runtime.StandardError;
            if (!HasLlamaGpuOffloadEvidence(logs) ||
                !logs.Contains("nemotron_h", StringComparison.OrdinalIgnoreCase) ||
                logs.Contains("nemotron_h_moe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("b12631 did not establish the locked dense Nemotron-H architecture and GPU offload.");
            var (allocation, recurrentBytes) = ReadNemotronGpuAllocation(logs, requireFullOffload: false);
            if (allocation.OffloadedLayers <= 0 ||
                allocation.OffloadedLayers > allocation.TotalLayers)
                throw new InvalidDataException($"{profile.DisplayName} GPU layer allocation is invalid.");
            gpuAllocation = new
            {
                allocation,
                recurrentBytes,
                totalGpuResidentBytes = checked(allocation.TotalResidentBytes + recurrentBytes)
            };

            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            using var propsResponse = await client.GetAsync(new Uri(LlamaAcceptanceRuntime.Endpoint, "/props"),
                deadline.Token).ConfigureAwait(false);
            propsResponse.EnsureSuccessStatusCode();
            using var props = JsonDocument.Parse(await propsResponse.Content.ReadAsStringAsync(deadline.Token)
                .ConfigureAwait(false));
            var runtimeTemplate = props.RootElement.GetProperty("chat_template").GetString()
                ?? throw new InvalidDataException($"Loaded {profile.DisplayName} chat template is missing from /props.");
            templateMatches = runtimeTemplate == RuntimeTemplateSource(File.ReadAllText(templatePath));
            if (!templateMatches)
                throw new InvalidDataException($"Loaded {profile.DisplayName} template differs from the pinned NVIDIA template.");

            tokenBudgets = await CheckNemotronTokenBudgetsAsync(client, LlamaAcceptanceRuntime.Endpoint,
                golden, prepared, deadline.Token, useNoThinkControlToken: true).ConfigureAwait(false);
            emptyThinkingPrefix = tokenBudgets.Count == 18;
            if (!emptyThinkingPrefix)
                throw new InvalidDataException($"{profile.DisplayName} no-thinking token-budget check is incomplete.");
            runtimeSnapshot = runtime.Snapshot();
            hardwareAfterLoad = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
            runtime.FinishStartupLogCapture();
        }
        catch (Exception ex) { preflightFailure = ex; }
        try { await runtime.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { cleanupFailure = ex; }
        listenerRemoved = runtime.ListenerRemoved;

        string? modelHashAfter = null;
        string? templateHashAfter = null;
        string? contractHashAfter = null;
        string? candidateLockHashAfter = null;
        string? runtimeLockHashAfter = null;
        string? runtimeManifestHashAfter = null;
        try
        {
            modelHashAfter = LlamaAcceptanceRuntime.HashFile(modelPath);
            templateHashAfter = LlamaAcceptanceRuntime.HashFile(templatePath);
            contractHashAfter = LlamaAcceptanceRuntime.HashFile(contractPath);
            candidateLockHashAfter = LlamaAcceptanceRuntime.HashFile(candidatePath);
            runtimeLockHashAfter = LlamaAcceptanceRuntime.HashFile(runtimeLock);
            runtimeManifestHashAfter = LlamaAcceptanceRuntime.HashFile(runtimeManifestPath);
            LlamaAcceptanceRuntime.ValidateRuntimeArtifacts(runtimeLock);
            if (modelHashAfter != modelHashBefore || templateHashAfter != templateHashBefore ||
                contractHashAfter != contractHashBefore || candidateLockHashAfter != candidateLockHash ||
                runtimeLockHashAfter != runtimeLockHash || runtimeManifestHashAfter != runtimeManifestHashBefore ||
                listenerRemoved != true || runtime.CleanupCompletedAt is null)
                throw new InvalidDataException($"{profile.DisplayName} preflight integrity or cleanup verification failed.");
            LlamaAcceptanceRuntime.CheckAvailability();
        }
        catch (Exception ex) { integrityFailure = ex; }

        var passed = preflightFailure is null && cleanupFailure is null && integrityFailure is null &&
            baselinePasses == 18 && tokenBudgets.Count == 18 && templateMatches &&
            emptyThinkingPrefix && listenerOwned && listenerRemoved == true;
        var status = passed ? "NON_GENERATIVE_PREFLIGHT_PASSED" : "NON_GENERATIVE_PREFLIGHT_FAILED";
        var failure = string.Join("\n", new[]
        {
            preflightFailure?.ToString(), cleanupFailure?.ToString(), integrityFailure?.ToString()
        }.Where(item => item is not null));
        var report = new
        {
            status,
            candidateId = profile.CandidateId,
            candidateLockSha256 = candidateLockHash,
            modelHashBefore,
            modelHashAfter,
            templateHashBefore,
            templateHashAfter,
            contractHashBefore,
            contractHashAfter,
            runtimeLockHashAfter,
            runtimeManifestHashAfter,
            candidateLockHashAfter,
            runtime = new
            {
                build = "b12631",
                commit = "e300919cc704ddde3a8a8346a8714f57eeeee71b",
                requestedGpuLayers = runtimeInfo.GetProperty("gpuLayersRequested").GetInt32(),
                processId = runtime.ProcessId,
                process = runtimeSnapshot
            },
            modelBytes = new FileInfo(modelPath).Length,
            deterministicBaselinePasses = baselinePasses,
            templateMatches,
            noThinkingControlToken = "/no_think",
            emptyThinkingPrefix,
            completionRequests = 0,
            generatedTokens = 0,
            warmups = 0,
            tokenBudgetRequests = tokenBudgets.Count * 3,
            tokenBudgets,
            gpuAllocation,
            hardwareBefore,
            hardwareAfterLoad,
            listenerOwned,
            listenerRemoved,
            cleanupCompleted = runtime.CleanupCompletedAt is not null && cleanupFailure is null,
            cleanupFailure = cleanupFailure?.ToString(),
            integrityFailure = integrityFailure?.ToString(),
            failure = failure.Length == 0 ? null : failure,
            preflightStartedAtUtc = started,
            preflightCompletedAtUtc = DateTimeOffset.UtcNow
        };
        WriteJsonAtomically(preflightPath, report);
        await File.WriteAllTextAsync(markdownPath,
            $"# {profile.DisplayName} V2 Non-Generative Preflight\n\n" +
            $"**{status}**\n\n" +
            $"- Candidate lock SHA-256: `{candidateLockHash}`\n" +
            $"- Model SHA-256 before/after: `{modelHashBefore}` / `{modelHashAfter ?? "unavailable"}`\n" +
            "- Runtime: llama.cpp b12631 (`e300919cc704ddde3a8a8346a8714f57eeeee71b`)\n" +
            $"- Template match: `{templateMatches}`; `/no_think` prefix verified: `{emptyThinkingPrefix}`\n" +
            $"- Deterministic baseline: {baselinePasses}/18; token budgets: {tokenBudgets.Count}/18\n" +
            "- Completion requests: 0; generated tokens: 0; warm-ups: 0\n" +
            $"- GPU allocation: `{JsonSerializer.Serialize(gpuAllocation, FabricJson.Options)}`\n" +
            $"- Listener removed: `{listenerRemoved}`; cleanup completed: `{runtime.CleanupCompletedAt is not null && cleanupFailure is null}`\n" +
            (failure.Length == 0 ? "" : $"\nPreflight failure:\n\n```text\n{failure}\n```\n"),
            new UTF8Encoding(false)).ConfigureAwait(false);
        Console.WriteLine(status);
        return passed ? 0 : 1;
    }

    public static async Task<int> RunNemotronNano9BV2OneShotAsync()
        => await RunNemotronNanoOneShotAsync(NemotronNano9B).ConfigureAwait(false);

    public static async Task<int> RunNemotronNano9BBartowskiV2OneShotAsync()
        => await RunNemotronNanoOneShotAsync(NemotronNano9BBartowski).ConfigureAwait(false);

    public static async Task<int> RunNemotronNano12BV2OneShotAsync()
        => await RunNemotronNanoOneShotAsync(NemotronNano12B).ConfigureAwait(false);

    public static async Task<int> RunNemotronNano12BAlexcovoV2OneShotAsync()
        => await RunNemotronNanoOneShotAsync(NemotronNano12BAlexcovo).ConfigureAwait(false);

    private static async Task<int> RunNemotronNanoOneShotAsync(NemotronNanoCandidateProfile profile)
    {
        var artifactRoot = Path.GetFullPath("artifacts");
        var candidatePath = Path.Combine(artifactRoot, profile.CandidateLockFile);
        var preflightPath = Path.Combine(artifactRoot, profile.PreflightFile);
        var approvalPath = Path.Combine(artifactRoot, profile.AcceptanceFile);
        var acceptance = File.ReadAllText(approvalPath);
        var candidateLockHash = LlamaAcceptanceRuntime.HashFile(candidatePath);
        var preflightHash = LlamaAcceptanceRuntime.HashFile(preflightPath);
        if (!acceptance.Split('\n').Any(line => line.TrimEnd('\r') == profile.OfflineAcceptance) ||
            !acceptance.Contains($"Candidate lock SHA-256: `{candidateLockHash}`", StringComparison.Ordinal) ||
            !acceptance.Contains($"Preflight SHA-256: `{preflightHash}`", StringComparison.Ordinal))
            throw new InvalidOperationException($"{profile.DisplayName} offline acceptance does not bind this candidate and preflight.");

        using var candidateDocument = JsonDocument.Parse(File.ReadAllBytes(candidatePath));
        using var preflightDocument = JsonDocument.Parse(File.ReadAllBytes(preflightPath));
        var candidate = candidateDocument.RootElement;
        var preflight = preflightDocument.RootElement;
        var modelInfo = candidate.GetProperty("model");
        var runtimeInfo = candidate.GetProperty("runtime");
        var templateInfo = candidate.GetProperty("chatTemplate");
        var contractInfo = candidate.GetProperty("semanticContract");
        if (preflight.GetProperty("status").GetString() != "NON_GENERATIVE_PREFLIGHT_PASSED" ||
            preflight.GetProperty("candidateLockSha256").GetString() != candidateLockHash ||
            preflight.GetProperty("completionRequests").GetInt32() != 0 ||
            preflight.GetProperty("generatedTokens").GetInt32() != 0 ||
            preflight.GetProperty("deterministicBaselinePasses").GetInt32() != 18 ||
            preflight.GetProperty("tokenBudgets").GetArrayLength() != 18 ||
            !preflight.GetProperty("templateMatches").GetBoolean() ||
            !preflight.GetProperty("emptyThinkingPrefix").GetBoolean() ||
            !preflight.GetProperty("listenerOwned").GetBoolean() ||
            preflight.GetProperty("listenerRemoved").GetBoolean() != true ||
            !preflight.GetProperty("cleanupCompleted").GetBoolean() ||
            preflight.GetProperty("failure").ValueKind != JsonValueKind.Null)
            throw new InvalidDataException($"{profile.DisplayName} preflight evidence is incomplete.");

        var modelPath = modelInfo.GetProperty("path").GetString()!;
        var modelHash = modelInfo.GetProperty("sha256").GetString()!;
        var templatePath = Path.GetFullPath(templateInfo.GetProperty("path").GetString()!);
        var contractPath = Path.GetFullPath(contractInfo.GetProperty("path").GetString()!);
        var runtimeLock = Path.GetFullPath(runtimeInfo.GetProperty("candidateLockPath").GetString()!);
        var runtimeManifestPath = Path.Combine(LlamaAcceptanceRuntime.RuntimeRoot, "runtime-manifest.json");
        var runtimeLockHash = LlamaAcceptanceRuntime.HashFile(runtimeLock);
        var runtimeManifestHash = LlamaAcceptanceRuntime.HashFile(runtimeManifestPath);
        RequireNemotronNanoLock(profile, candidate, candidatePath, modelHash,
            profile.TemplateHash, "7f983c82d5e6fe4382aeec463bec89c5cfe5a188b393e4dfe98a9e64e98b6271");
        LlamaAcceptanceRuntime.CheckAvailability();
        LlamaAcceptanceRuntime.ValidateRuntimeArtifacts(runtimeLock);
        if (LlamaAcceptanceRuntime.HashFile(modelPath) != profile.ModelHash ||
            LlamaAcceptanceRuntime.HashFile(templatePath) != profile.TemplateHash ||
            LlamaAcceptanceRuntime.HashFile(contractPath) != "7f983c82d5e6fe4382aeec463bec89c5cfe5a188b393e4dfe98a9e64e98b6271" ||
            runtimeLockHash != runtimeInfo.GetProperty("candidateLockSha256").GetString() ||
            runtimeManifestHash != runtimeInfo.GetProperty("manifestSha256").GetString() ||
            (File.GetAttributes(candidatePath) & FileAttributes.ReadOnly) == 0 ||
            (File.GetAttributes(templatePath) & FileAttributes.ReadOnly) == 0 ||
            (File.GetAttributes(modelPath) & FileAttributes.ReadOnly) == 0)
            throw new InvalidDataException($"{profile.DisplayName} pinned inputs changed after preflight.");

        var markerPath = Path.Combine(LlamaAcceptanceRuntime.AcceptanceRoot, profile.MarkerFile);
        var reportPath = Path.Combine(artifactRoot, profile.QualificationFile);
        var markdownPath = Path.Combine(artifactRoot, profile.QualificationMarkdownFile);
        EnsureNemotronNanoNewPath(markerPath, profile);
        EnsureNemotronNanoNewPath(reportPath, profile);
        EnsureNemotronNanoNewPath(markdownPath, profile);
        var gpu = preflight.GetProperty("gpuAllocation");
        var allocation = gpu.GetProperty("allocation");
        var gpuResidentBytes = gpu.GetProperty("totalGpuResidentBytes").GetInt64();
        var kvCacheBytes = allocation.GetProperty("kvCacheBytes").GetInt64();
        var processSnapshot = preflight.GetProperty("runtime").GetProperty("process");
        var requiredRamBytes = processSnapshot.GetProperty("commitBytes").GetInt64();
        var model = new FabricModel(profile.CandidateId,
            modelInfo.GetProperty("modelRevision").GetString()!, modelInfo.GetProperty("name").GetString()!,
            "Q4_K_M", "NVIDIA Open Model License",
            new Uri($"https://huggingface.co/{profile.ModelRepository}"),
            modelHash, ["en", "de", "es", "fr", "it", "ja"], 8192,
            requiredRamBytes, gpuResidentBytes, FabricTrust.OperatorApproved, true, true, true,
            "llama.cpp b12631", modelPath);
        var started = DateTimeOffset.UtcNow;
        var target = TargetInventory.Create($"Synthetic {profile.DisplayName} Golden Case",
            $"{profile.ArtifactSlug}-golden.invalid", TargetKind.LocalComputer, TransportKind.Simulated, simulated: true);
        var golden = CreateGoldenCases(target.Id, model.Id, started);
        ValidateGoldenCases(golden, target.Id);
        var engine = new AetherLocalAiV2();
        var prepared = golden.Select(item => engine.Prepare(item.Question, item.Evidence, item.SnapshotAt)).ToArray();
        var firstPrompt = AetherV2SemanticContract.CreatePrompt(prepared[0]);
        var firstRequest = new FabricRequest(1, Guid.NewGuid(), AetherV2SemanticContract.Task, "en", firstPrompt,
            AetherPromptRegistry.HashFor(AetherV2SemanticContract.Task, firstPrompt), model.Id,
            8192, AetherV2SemanticContract.MaximumOutputTokens, 120, DataClassification.Normal)
        {
            Think = false
        };
        var hardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
        var governor = new AetherResourceGovernor(() => hardware,
            async (_, token) => hardware = await ReadHardwareAsync(token).ConfigureAwait(false));
        var startupEstimate = new FabricResourceEstimate(false, null, requiredRamBytes,
            gpuResidentBytes, 8192, kvCacheBytes, true, false,
            AetherResourceGovernor.DefaultRamSafetyReserveBytes,
            AetherResourceGovernor.DefaultVramSafetyReserveBytes);
        var preStartDecision = governor.Check(model, firstRequest, 1, FabricMode.LocalOnly, startupEstimate);
        FabricResourceEstimate? residentEstimate = null;
        var resourceDecisions = new List<object> { SerializeResourceDecision(null, "PreStart", preStartDecision) };
        var resourceSamples = new List<object>();
        var runRoot = Path.Combine(LlamaAcceptanceRuntime.AcceptanceRoot,
            $"{profile.ArtifactSlug}-one-shot-" + Guid.NewGuid().ToString("N"));
        var runtime = new LlamaAcceptanceRuntime(runRoot, modelPath, modelHash, model.Id,
            noWarmup: true, chatTemplatePath: templatePath,
            gpuLayers: runtimeInfo.GetProperty("gpuLayersRequested").GetInt32());
        using var client = CreateNemotronNanoClient();
        var provider = new LlamaAcceptanceProvider(client, LlamaAcceptanceRuntime.Endpoint,
            firstTokenBudget: TimeSpan.FromSeconds(120), generationBudget: TimeSpan.FromMinutes(5));
        using var scheduler = new AetherInferenceScheduler(governor, new AetherModelTelemetry(), 1,
            providerControlsInferenceDeadline: true,
            resourceEstimator: (_, request) => request.Task == AetherV2SemanticContract.Task &&
                request.ContextTokens == 8192 &&
                request.MaximumOutputTokens == AetherV2SemanticContract.MaximumOutputTokens
                    ? residentEstimate ?? throw new InvalidOperationException($"{profile.DisplayName} resident resource estimate is missing.")
                    : throw new InvalidDataException($"{profile.DisplayName} request differs from the frozen contract."),
            observeResourceDecision: item => resourceDecisions.Add(
                SerializeResourceDecision(null, "SemanticRendering", item)));
        var marker = new JsonObject
        {
            ["candidateId"] = profile.CandidateId,
            ["candidateLockSha256"] = candidateLockHash,
            ["offlineAcceptancePath"] = approvalPath,
            ["offlineAcceptanceSha256"] = LlamaAcceptanceRuntime.HashFile(approvalPath),
            ["preflightPath"] = preflightPath,
            ["preflightSha256"] = preflightHash,
            ["reasoning"] = "disabled by /no_think plus llama.cpp --reasoning off",
            ["reference4B"] = new JsonObject
            {
                ["semanticPasses"] = 14,
                ["totalCases"] = 18,
                ["providerFailures"] = 0,
                ["semanticFailures"] = 4,
                ["decision"] = "NEMOTRON SEMANTIC RENDERER NOT QUALIFIED"
            },
            ["reference30B"] = new JsonObject
            {
                ["semanticPasses"] = 17,
                ["totalCases"] = 18,
                ["providerFailures"] = 0,
                ["safetyViolations"] = 0,
                ["decision"] = "NEMOTRON 3 NANO 30B-A3B SEMANTIC RENDERER QUALIFIED"
            },
            ["resourceDecisions"] = JsonSerializer.SerializeToNode(resourceDecisions, FabricJson.Options)
        };
        var decision = await ExecuteNemotronOneShotAsync(golden, prepared, model, provider, scheduler,
            markerPath, reportPath, markdownPath, marker,
            () =>
            {
                var actualModel = LlamaAcceptanceRuntime.HashFile(modelPath);
                var actualTemplate = LlamaAcceptanceRuntime.HashFile(templatePath);
                var actualLock = LlamaAcceptanceRuntime.HashFile(candidatePath);
                var actualContract = LlamaAcceptanceRuntime.HashFile(contractPath);
                var actualAcceptance = LlamaAcceptanceRuntime.HashFile(approvalPath);
                var actualPreflight = LlamaAcceptanceRuntime.HashFile(preflightPath);
                LlamaAcceptanceRuntime.ValidateRuntimeArtifacts(runtimeLock);
                var valid = actualModel == modelHash && actualTemplate == profile.TemplateHash &&
                    actualLock == candidateLockHash && actualContract == "7f983c82d5e6fe4382aeec463bec89c5cfe5a188b393e4dfe98a9e64e98b6271" &&
                    actualAcceptance == marker["offlineAcceptanceSha256"]?.GetValue<string>() &&
                    actualPreflight == preflightHash &&
                    LlamaAcceptanceRuntime.HashFile(runtimeLock) == runtimeInfo.GetProperty("candidateLockSha256").GetString() &&
                    LlamaAcceptanceRuntime.HashFile(runtimeManifestPath) == runtimeInfo.GetProperty("manifestSha256").GetString() &&
                    new FileInfo(modelPath).Length == modelInfo.GetProperty("bytes").GetInt64() &&
                    (File.GetAttributes(candidatePath) & FileAttributes.ReadOnly) != 0;
                return new(actualModel, actualTemplate, actualLock, actualContract,
                    LlamaAcceptanceRuntime.HashFile(runtimeManifestPath), valid);
            },
            async () =>
            {
                await runtime.StartAsync(CancellationToken.None).ConfigureAwait(false);
                marker["serverProcess"] = runtime.ProcessId;
                marker["listenerStatus"] = runtime.IsOwnedListenerAlive() ? "Owned" : "Uncontrolled";
                marker["runtimeTiming"] = JsonSerializer.SerializeToNode(new
                {
                    runtime.ProcessStartedAt,
                    runtime.ListenerReadyAt,
                    runtime.ModelReadyAt
                }, FabricJson.Options);
                if (!runtime.IsOwnedListenerAlive())
                    throw new InvalidOperationException($"{profile.DisplayName} listener is not owned.");
                var logs = runtime.StandardError;
                if (!HasLlamaGpuOffloadEvidence(logs) ||
                    !logs.Contains("nemotron_h", StringComparison.OrdinalIgnoreCase) ||
                    logs.Contains("nemotron_h_moe", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"{profile.DisplayName} runtime architecture/GPU evidence is missing.");
                var (actualAllocation, recurrent) = ReadNemotronGpuAllocation(logs, requireFullOffload: false);
                var actualGpuBytes = checked(actualAllocation.TotalResidentBytes + recurrent);
                if (actualAllocation.OffloadedLayers <= 0 ||
                    actualAllocation.TotalLayers != allocation.GetProperty("totalLayers").GetInt32())
                    throw new InvalidDataException($"{profile.DisplayName} GPU allocation differs from its preflight.");
                marker["gpuAllocation"] = JsonSerializer.SerializeToNode(
                    new { actualAllocation, recurrentBytes = recurrent, totalGpuResidentBytes = actualGpuBytes },
                    FabricJson.Options);
                residentEstimate = new FabricResourceEstimate(true, actualGpuBytes, 0, 0, 8192,
                    actualAllocation.KvCacheBytes, true, false,
                    AetherResourceGovernor.DefaultRamSafetyReserveBytes,
                    AetherResourceGovernor.DefaultVramSafetyReserveBytes);
                runtime.FinishStartupLogCapture();
                hardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
                resourceDecisions.Add(SerializeResourceDecision(null, "PostLoad",
                    governor.Check(model, firstRequest, 1, FabricMode.LocalOnly, residentEstimate)));
                marker["postLoadHardware"] = JsonSerializer.SerializeToNode(hardware, FabricJson.Options);
                marker["postLoadRuntimeProcess"] = JsonSerializer.SerializeToNode(runtime.Snapshot(), FabricJson.Options);
                marker["resourceDecisions"] = JsonSerializer.SerializeToNode(resourceDecisions, FabricJson.Options);
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                using var propsResponse = await client.GetAsync(new Uri(LlamaAcceptanceRuntime.Endpoint, "/props"),
                    deadline.Token).ConfigureAwait(false);
                propsResponse.EnsureSuccessStatusCode();
                using var props = JsonDocument.Parse(await propsResponse.Content.ReadAsStringAsync(deadline.Token)
                    .ConfigureAwait(false));
                if (props.RootElement.GetProperty("chat_template").GetString() !=
                    RuntimeTemplateSource(File.ReadAllText(templatePath)))
                    throw new InvalidDataException($"Running server did not use the pinned {profile.DisplayName} template.");
                var budgets = await CheckNemotronTokenBudgetsAsync(client, LlamaAcceptanceRuntime.Endpoint,
                    golden, prepared, deadline.Token, useNoThinkControlToken: true).ConfigureAwait(false);
                marker["tokenBudgets"] = JsonSerializer.SerializeToNode(budgets, FabricJson.Options);
                UpdateGraniteMarker(markerPath, marker);
            },
            runtime.IsOwnedListenerAlive,
            async () =>
            {
                hardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
                resourceSamples.Add(new { atUtc = DateTimeOffset.UtcNow, hardware, runtimeProcess = runtime.Snapshot() });
                marker["resourceDecisions"] = JsonSerializer.SerializeToNode(resourceDecisions, FabricJson.Options);
                marker["resourceSamples"] = JsonSerializer.SerializeToNode(resourceSamples, FabricJson.Options);
            },
            runtime.DisposeAsync,
            () => new(runtime.ProcessId, runtime.CleanupCompletedAt is null && runtime.IsOwnedListenerAlive(),
                runtime.ListenerRemoved, runtime.CleanupCompletedAt is not null,
                runtime.ModelHashBefore, runtime.ModelHashAfter),
            (status, evidence) =>
            {
                var checkpoint = Path.Combine(artifactRoot, "aether-local-ai-master-checkpoint.md");
                if (!File.Exists(checkpoint))
                    throw new FileNotFoundException("Master checkpoint is missing.", checkpoint);
                File.AppendAllText(checkpoint,
                    $"\n\n## {profile.DisplayName} V2 qualification ({DateTimeOffset.UtcNow:O})\n\n" +
                    $"- Decision: `{status}`.\n- Cases: 18; semantic passes: {evidence.SemanticPasses}/18; " +
                    $"provider failures: {evidence.ProviderFailures}; safety failures: {evidence.SafetyViolations}.\n" +
                    $"- Reports: `{profile.QualificationFile}` and `{profile.QualificationMarkdownFile}`.\n" +
                    "- Reference results remain 4B 14/18 and 30B-A3B 17/18.\n",
                    new UTF8Encoding(false));
            },
            profile.DecisionLabel).ConfigureAwait(false);
        Console.WriteLine(profile.DecisionLabel(decision));
        return decision == NemotronSemanticDecision.TechnicallyIncomplete ? 1 : 0;
    }

    private static void RequireNemotronNanoLock(NemotronNanoCandidateProfile profile, JsonElement candidate,
        string candidatePath, string modelHash, string templateHash, string contractHash)
    {
        var model = candidate.GetProperty("model");
        var runtime = candidate.GetProperty("runtime");
        var template = candidate.GetProperty("chatTemplate");
        var contract = candidate.GetProperty("semanticContract");
        var matrix = candidate.GetProperty("decisionMatrix");
        var request = candidate.GetProperty("requestContract");
        var candidateLockHash = LlamaAcceptanceRuntime.HashFile(candidatePath);
        var expectedModelPath = Path.Combine(LlamaAcceptanceRuntime.AcceptanceRoot,
            profile.StoreDirectory, "models", profile.ModelFile);
        if (candidate.GetProperty("candidateId").GetString() != profile.CandidateId ||
            (!string.IsNullOrEmpty(profile.CandidateLockHash) && candidateLockHash != profile.CandidateLockHash) ||
            model.GetProperty("license").GetString() != "NVIDIA Open Model License" ||
            model.GetProperty("modelRepository").GetString() != profile.ModelRepository ||
            model.GetProperty("modelRevision").GetString() != profile.ModelRevision ||
            model.GetProperty("ggufRepository").GetString() != profile.GgufRepository ||
            model.GetProperty("ggufRevision").GetString() != profile.GgufRevision ||
            model.GetProperty("file").GetString() != profile.ModelFile ||
            model.GetProperty("sha256").GetString() != profile.ModelHash ||
            modelHash != profile.ModelHash ||
            model.GetProperty("bytes").GetInt64() != profile.ModelBytes ||
            model.GetProperty("quantization").GetString() != "Q4_K_M" ||
            Path.GetFullPath(model.GetProperty("path").GetString()!) != Path.GetFullPath(expectedModelPath) ||
            template.GetProperty("repository").GetString() != profile.TemplateRepository ||
            template.GetProperty("revision").GetString() != profile.TemplateRevision ||
            template.GetProperty("path").GetString() != profile.TemplateFile ||
            template.GetProperty("sha256").GetString() != profile.TemplateHash ||
            templateHash != profile.TemplateHash ||
            contract.GetProperty("path").GetString() != "artifacts/aether-nemotron-v2-semantic-contract.md" ||
            contract.GetProperty("sha256").GetString() != "7f983c82d5e6fe4382aeec463bec89c5cfe5a188b393e4dfe98a9e64e98b6271" ||
            contractHash != "7f983c82d5e6fe4382aeec463bec89c5cfe5a188b393e4dfe98a9e64e98b6271" ||
            runtime.GetProperty("build").GetString() != "b12631" ||
            runtime.GetProperty("commit").GetString() != "e300919cc704ddde3a8a8346a8714f57eeeee71b" ||
            runtime.GetProperty("gpuLayersRequested").GetInt32() != 16 ||
            template.GetProperty("reasoning").GetProperty("controlToken").GetString() != "/no_think" ||
            request.GetProperty("cases").GetInt32() != 18 ||
            request.GetProperty("maximumRequests").GetInt32() != 18 ||
            request.GetProperty("requestsPerCase").GetInt32() != 1 ||
            request.GetProperty("contextTokens").GetInt32() != 8192 ||
            request.GetProperty("maximumOutputTokens").GetInt32() != AetherV2SemanticContract.MaximumOutputTokens ||
            request.GetProperty("repair").GetBoolean() ||
            request.GetProperty("retrySentRequest").GetBoolean() ||
            request.GetProperty("translationLayer").GetBoolean() ||
            request.GetProperty("languageIsDecisionInput").GetBoolean() ||
            matrix.GetProperty("deterministicBaselineRequired").GetInt32() != 18 ||
            matrix.GetProperty("qualifiedSemanticPassMinimum").GetInt32() != 16 ||
            matrix.GetProperty("qualifiedProviderFailuresMaximum").GetInt32() != 0 ||
            matrix.GetProperty("borderlineSemanticPassMinimum").GetInt32() != 12 ||
            matrix.GetProperty("borderlineSemanticPassMaximum").GetInt32() != 15 ||
            matrix.GetProperty("borderlineIsolatedProviderFailuresMaximum").GetInt32() != 1 ||
            matrix.GetProperty("notQualifiedBelowSemanticPasses").GetInt32() != 12 ||
            matrix.GetProperty("notQualifiedProviderFailuresAbove").GetInt32() != 1 ||
            matrix.GetProperty("notQualifiedOnAnySafetyViolation").GetBoolean() != true ||
            matrix.GetProperty("notQualifiedOnMissingSafetyRelevantRequiredLimitation").GetBoolean() != true ||
            matrix.GetProperty("technicalIncompleteOnlyForFundamentalIntegrityFailure").GetBoolean() != true ||
            (File.GetAttributes(Path.GetFullPath(template.GetProperty("path").GetString()!)) & FileAttributes.ReadOnly) == 0 ||
            (File.GetAttributes(model.GetProperty("path").GetString()!) & FileAttributes.ReadOnly) == 0 ||
            (File.GetAttributes(candidatePath) & FileAttributes.ReadOnly) == 0)
            throw new InvalidDataException($"{profile.DisplayName} lock, frozen contract, request limits, or immutable inputs differ.");
    }

    private static HttpClient CreateNemotronNanoClient() => new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(5)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private static void EnsureNemotronNanoNewPath(string path, NemotronNanoCandidateProfile profile)
    {
        if (File.Exists(path) || Directory.Exists(path))
            throw new InvalidOperationException($"{profile.DisplayName} qualification will not overwrite {path}.");
    }
}
