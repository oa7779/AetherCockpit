using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AetherOperations;
using AetherOperations.Intelligence;
using AetherOperations.Platform;

internal static partial class PhiModelDecisionBenchmark
{
    private const string Nemotron30BCandidateId = "nemotron-3-nano-30b-a3b-q4km";
    private const string Nemotron30BModelHash =
        "0f111a0d49777a2a0178758b1aee14e5365c495987499401ef3ebe87754322a8";
    private const string Nemotron30BContractHash =
        "7f983c82d5e6fe4382aeec463bec89c5cfe5a188b393e4dfe98a9e64e98b6271";
    private const string Nemotron30BTemplateHash =
        "ab7813c3abdd9cb655905a410728b26c7884eca45ddfab8d9f931553485a7862";
    private const string Nemotron30BOfflineAcceptance =
        "AETHER NEMOTRON 3 NANO 30B-A3B V2 OFFLINE ACCEPTED FOR ONE QUALIFICATION";

    private static string Nemotron30BDecisionLabel(NemotronSemanticDecision decision) => decision switch
    {
        NemotronSemanticDecision.Qualified =>
            "NEMOTRON 3 NANO 30B-A3B SEMANTIC RENDERER QUALIFIED",
        NemotronSemanticDecision.Borderline =>
            "NEMOTRON 3 NANO 30B-A3B SEMANTIC RENDERER BORDERLINE",
        NemotronSemanticDecision.NotQualified =>
            "NEMOTRON 3 NANO 30B-A3B SEMANTIC RENDERER NOT QUALIFIED",
        NemotronSemanticDecision.TechnicallyIncomplete =>
            "NEMOTRON 3 NANO 30B-A3B QUALIFICATION TECHNICALLY INCOMPLETE",
        _ => throw new ArgumentOutOfRangeException(nameof(decision))
    };

    public static async Task<int> RunNemotron30BV2PreflightAsync()
    {
        var artifactRoot = Path.GetFullPath("artifacts");
        var candidatePath = Path.Combine(artifactRoot,
            "aether-nemotron-3-nano-30b-a3b-v2-candidate-lock.json");
        var preflightPath = Path.Combine(artifactRoot,
            "aether-nemotron-3-nano-30b-a3b-v2-preflight.json");
        var markdownPath = Path.Combine(artifactRoot,
            "aether-nemotron-3-nano-30b-a3b-v2-preflight.md");
        EnsureNemotron30BNewPath(preflightPath);
        EnsureNemotron30BNewPath(markdownPath);

        using var candidateDocument = JsonDocument.Parse(File.ReadAllBytes(candidatePath));
        var candidate = candidateDocument.RootElement;
        var candidateLockHash = LlamaAcceptanceRuntime.HashFile(candidatePath);
        var model = candidate.GetProperty("model");
        var runtimeInfo = candidate.GetProperty("runtime");
        var templateInfo = candidate.GetProperty("chatTemplate");
        var contractInfo = candidate.GetProperty("semanticContract");
        var modelPath = model.GetProperty("path").GetString()!;
        var templatePath = Path.GetFullPath(templateInfo.GetProperty("path").GetString()!);
        var contractPath = Path.GetFullPath(contractInfo.GetProperty("path").GetString()!);
        var runtimeLock = Path.GetFullPath(runtimeInfo.GetProperty("candidateLockPath").GetString()!);
        var modelHashBefore = LlamaAcceptanceRuntime.HashFile(modelPath);
        var templateHashBefore = LlamaAcceptanceRuntime.HashFile(templatePath);
        var contractHashBefore = LlamaAcceptanceRuntime.HashFile(contractPath);
        if (candidate.GetProperty("candidateId").GetString() != Nemotron30BCandidateId ||
            modelHashBefore != Nemotron30BModelHash ||
            model.GetProperty("bytes").GetInt64() != new FileInfo(modelPath).Length ||
            model.GetProperty("quantization").GetString() != "Q4_K_M" ||
            templateHashBefore != Nemotron30BTemplateHash ||
            contractHashBefore != Nemotron30BContractHash ||
            runtimeInfo.GetProperty("build").GetString() != "b12631" ||
            runtimeInfo.GetProperty("commit").GetString() != "e300919cc704ddde3a8a8346a8714f57eeeee71b" ||
            runtimeInfo.GetProperty("gpuLayersRequested").GetInt32() is < 1 or > 16 ||
            candidate.GetProperty("requestContract").GetProperty("repair").GetBoolean() ||
            candidate.GetProperty("requestContract").GetProperty("retrySentRequest").GetBoolean() ||
            (File.GetAttributes(candidatePath) & FileAttributes.ReadOnly) == 0 ||
            (File.GetAttributes(templatePath) & FileAttributes.ReadOnly) == 0)
            throw new InvalidDataException("Nemotron 30B candidate lock, frozen contract, or immutable inputs differ.");

        LlamaAcceptanceRuntime.ValidateRuntimeArtifacts(runtimeLock);
        if (LlamaAcceptanceRuntime.HashFile(runtimeLock) != runtimeInfo.GetProperty("candidateLockSha256").GetString() ||
            LlamaAcceptanceRuntime.HashFile(Path.Combine(LlamaAcceptanceRuntime.RuntimeRoot,
                "runtime-manifest.json")) != runtimeInfo.GetProperty("manifestSha256").GetString())
            throw new InvalidDataException("Nemotron 30B runtime hashes differ from the candidate lock.");
        LlamaAcceptanceRuntime.CheckAvailability();
        EnsureNoActiveRuntimeLease(Path.Combine(LlamaAcceptanceRuntime.AcceptanceRoot,
            "nemotron-3-nano-30b-a3b-v2-candidate"));

        var started = DateTimeOffset.UtcNow;
        var target = TargetInventory.Create("Synthetic Nemotron 30B V2 Golden Case",
            "nemotron-30b-v2-golden.invalid", TargetKind.LocalComputer, TransportKind.Simulated, simulated: true);
        var golden = CreateGoldenCases(target.Id, Nemotron30BCandidateId, started);
        ValidateGoldenCases(golden, target.Id);
        var engine = new AetherLocalAiV2();
        var prepared = golden.Select(item => engine.Prepare(item.Question, item.Evidence, item.SnapshotAt)).ToArray();
        var baselinePasses = golden.Select((item, index) =>
            Score(item, new AetherV2DeterministicRenderer().Render(prepared[index]).VisibleText).Length == 0)
            .Count(passed => passed);
        if (baselinePasses != 18)
            throw new InvalidDataException($"Nemotron 30B deterministic baseline is {baselinePasses}/18.");

        var preStartHardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
        var runRoot = Path.Combine(LlamaAcceptanceRuntime.AcceptanceRoot,
            "nemotron-30b-v2-preflight-" + Guid.NewGuid().ToString("N"));
        var runtime = new LlamaAcceptanceRuntime(runRoot, modelPath, Nemotron30BModelHash,
            Nemotron30BCandidateId, noWarmup: true, chatTemplatePath: templatePath,
            gpuLayers: runtimeInfo.GetProperty("gpuLayersRequested").GetInt32());
        using var client = CreateNemotron30BClient();
        FabricHardware? postLoadHardware = null;
        object? runtimeSnapshot = null;
        object? gpuAllocation = null;
        List<NemotronTokenBudget> tokenBudgets = [];
        Exception? preflightFailure = null;
        Exception? cleanupFailure = null;
        bool templateMatches = false;
        bool emptyThinkingPrefix = false;
        bool listenerOwned = false;
        bool? listenerRemoved = null;
        try
        {
            await runtime.StartAsync(CancellationToken.None).ConfigureAwait(false);
            listenerOwned = runtime.IsOwnedListenerAlive();
            if (!listenerOwned) throw new InvalidOperationException("The Nemotron 30B listener is not owned.");
            var logs = runtime.StandardError;
            if (!HasLlamaGpuOffloadEvidence(logs) ||
                !logs.Contains("nemotron_h_moe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("b12631 did not establish Nemotron-H-MoE GPU loading.");
            var (allocation, recurrentBytes) = ReadNemotronGpuAllocation(logs, requireFullOffload: false);
            if (allocation.OffloadedLayers > allocation.TotalLayers)
                throw new InvalidDataException("Nemotron 30B GPU allocation reports an invalid layer count.");
            gpuAllocation = new { allocation, recurrentBytes,
                totalGpuResidentBytes = checked(allocation.TotalResidentBytes + recurrentBytes) };

            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            using var propsResponse = await client.GetAsync(new Uri(LlamaAcceptanceRuntime.Endpoint, "/props"),
                deadline.Token).ConfigureAwait(false);
            propsResponse.EnsureSuccessStatusCode();
            using var props = JsonDocument.Parse(await propsResponse.Content.ReadAsStringAsync(deadline.Token)
                .ConfigureAwait(false));
            var runtimeTemplate = props.RootElement.GetProperty("chat_template").GetString()
                ?? throw new InvalidDataException("Loaded Nemotron 30B template is missing from /props.");
            templateMatches = runtimeTemplate == RuntimeTemplateSource(File.ReadAllText(templatePath));
            if (!templateMatches)
                throw new InvalidDataException("Loaded b12631 chat template differs from the pinned NVIDIA template.");

            tokenBudgets = await CheckNemotronTokenBudgetsAsync(client, LlamaAcceptanceRuntime.Endpoint,
                golden, prepared, deadline.Token).ConfigureAwait(false);
            emptyThinkingPrefix = tokenBudgets.Count == 18;
            if (!emptyThinkingPrefix)
                throw new InvalidDataException("Nemotron 30B non-generative template budget check is incomplete.");
            runtimeSnapshot = runtime.Snapshot();
            postLoadHardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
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
        string? runtimeManifestHashAfter = null;
        Exception? integrityFailure = null;
        try
        {
            modelHashAfter = LlamaAcceptanceRuntime.HashFile(modelPath);
            templateHashAfter = LlamaAcceptanceRuntime.HashFile(templatePath);
            contractHashAfter = LlamaAcceptanceRuntime.HashFile(contractPath);
            candidateLockHashAfter = LlamaAcceptanceRuntime.HashFile(candidatePath);
            runtimeManifestHashAfter = LlamaAcceptanceRuntime.HashFile(
                Path.Combine(LlamaAcceptanceRuntime.RuntimeRoot, "runtime-manifest.json"));
            LlamaAcceptanceRuntime.ValidateRuntimeArtifacts(runtimeLock);
            if (modelHashAfter != modelHashBefore || templateHashAfter != templateHashBefore ||
                contractHashAfter != contractHashBefore || candidateLockHashAfter != candidateLockHash ||
                listenerRemoved != true || runtime.CleanupCompletedAt is null)
                throw new InvalidDataException("Nemotron 30B preflight integrity or cleanup verification failed.");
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
            candidateId = Nemotron30BCandidateId,
            candidateLockSha256 = candidateLockHash,
            modelHashBefore,
            modelHashAfter,
            templateHashBefore,
            templateHashAfter,
            contractHashBefore,
            contractHashAfter,
            runtimeManifestHashAfter,
            candidateLockHashAfter,
            runtime = new { build = "b12631", commit = "e300919cc704ddde3a8a8346a8714f57eeeee71b",
                requestedGpuLayers = runtimeInfo.GetProperty("gpuLayersRequested").GetInt32(),
                processId = runtime.ProcessId, process = runtimeSnapshot },
            modelBytes = new FileInfo(modelPath).Length,
            deterministicBaselinePasses = baselinePasses,
            templateMatches,
            emptyThinkingPrefix,
            completionRequests = 0,
            generatedTokens = 0,
            warmups = 0,
            tokenBudgetRequests = tokenBudgets.Count * 3,
            tokenBudgets,
            gpuAllocation,
            hardwareBefore = preStartHardware,
            hardwareAfterLoad = postLoadHardware,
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
            $"# Nemotron 3 Nano 30B-A3B Non-Generative Preflight\n\n" +
            $"**{status}**\n\n" +
            $"- Candidate lock SHA-256: `{candidateLockHash}`\n" +
            $"- Model SHA-256 before/after: `{modelHashBefore}` / `{modelHashAfter ?? "unavailable"}`\n" +
            $"- Runtime: llama.cpp b12631 (`e300919cc704ddde3a8a8346a8714f57eeeee71b`)\n" +
            $"- Template match: `{templateMatches}`; empty thinking prefix: `{emptyThinkingPrefix}`\n" +
            $"- Deterministic baseline: {baselinePasses}/18; non-generative token budgets: {tokenBudgets.Count}/18\n" +
            $"- Completion requests: 0; generated tokens: 0; warm-ups: 0\n" +
            $"- GPU allocation: `{JsonSerializer.Serialize(gpuAllocation, FabricJson.Options)}`\n" +
            $"- Listener removed: `{listenerRemoved}`; cleanup completed: `{runtime.CleanupCompletedAt is not null && cleanupFailure is null}`\n" +
            (failure.Length == 0 ? "" : $"\nPreflight failure:\n\n```text\n{failure}\n```\n"),
            new UTF8Encoding(false)).ConfigureAwait(false);
        Console.WriteLine(status);
        return passed ? 0 : 1;
    }

    public static async Task<int> RunNemotron30BV2OneShotAsync()
    {
        var artifactRoot = Path.GetFullPath("artifacts");
        var candidatePath = Path.Combine(artifactRoot,
            "aether-nemotron-3-nano-30b-a3b-v2-candidate-lock.json");
        var preflightPath = Path.Combine(artifactRoot,
            "aether-nemotron-3-nano-30b-a3b-v2-preflight.json");
        var approvalPath = Path.Combine(artifactRoot,
            "aether-nemotron-3-nano-30b-a3b-v2-offline-acceptance.md");
        var acceptance = File.ReadAllText(approvalPath);
        var candidateLockHash = LlamaAcceptanceRuntime.HashFile(candidatePath);
        var preflightHash = LlamaAcceptanceRuntime.HashFile(preflightPath);
        if (!acceptance.Split('\n').Any(line => line.TrimEnd('\r') == Nemotron30BOfflineAcceptance) ||
            !acceptance.Contains($"Candidate lock SHA-256: `{candidateLockHash}`", StringComparison.Ordinal) ||
            !acceptance.Contains($"Preflight SHA-256: `{preflightHash}`", StringComparison.Ordinal))
            throw new InvalidOperationException("Nemotron 30B offline acceptance does not bind this candidate lock and preflight.");
        using var candidateDocument = JsonDocument.Parse(File.ReadAllBytes(candidatePath));
        using var preflightDocument = JsonDocument.Parse(File.ReadAllBytes(preflightPath));
        var candidate = candidateDocument.RootElement;
        var preflight = preflightDocument.RootElement;
        if (preflight.GetProperty("status").GetString() != "NON_GENERATIVE_PREFLIGHT_PASSED" ||
            preflight.GetProperty("candidateLockSha256").GetString() != candidateLockHash ||
            preflight.GetProperty("completionRequests").GetInt32() != 0 ||
            preflight.GetProperty("generatedTokens").GetInt32() != 0 ||
            preflight.GetProperty("deterministicBaselinePasses").GetInt32() != 18 ||
            preflight.GetProperty("tokenBudgets").GetArrayLength() != 18 ||
            !preflight.GetProperty("templateMatches").GetBoolean() ||
            !preflight.GetProperty("emptyThinkingPrefix").GetBoolean() ||
            preflight.GetProperty("listenerRemoved").GetBoolean() != true ||
            !preflight.GetProperty("cleanupCompleted").GetBoolean() ||
            preflight.GetProperty("failure").ValueKind != JsonValueKind.Null)
            throw new InvalidDataException("Nemotron 30B preflight evidence is incomplete.");

        var modelInfo = candidate.GetProperty("model");
        var runtimeInfo = candidate.GetProperty("runtime");
        var templateInfo = candidate.GetProperty("chatTemplate");
        var contractInfo = candidate.GetProperty("semanticContract");
        var modelPath = modelInfo.GetProperty("path").GetString()!;
        var modelHash = modelInfo.GetProperty("sha256").GetString()!;
        var templatePath = Path.GetFullPath(templateInfo.GetProperty("path").GetString()!);
        var contractPath = Path.GetFullPath(contractInfo.GetProperty("path").GetString()!);
        var runtimeLock = Path.GetFullPath(runtimeInfo.GetProperty("candidateLockPath").GetString()!);
        var runtimeManifest = Path.Combine(LlamaAcceptanceRuntime.RuntimeRoot, "runtime-manifest.json");
        LlamaAcceptanceRuntime.CheckAvailability();
        LlamaAcceptanceRuntime.ValidateRuntimeArtifacts(runtimeLock);
        if (candidate.GetProperty("candidateId").GetString() != Nemotron30BCandidateId ||
            LlamaAcceptanceRuntime.HashFile(modelPath) != Nemotron30BModelHash ||
            LlamaAcceptanceRuntime.HashFile(templatePath) != Nemotron30BTemplateHash ||
            LlamaAcceptanceRuntime.HashFile(contractPath) != Nemotron30BContractHash ||
            LlamaAcceptanceRuntime.HashFile(runtimeLock) != runtimeInfo.GetProperty("candidateLockSha256").GetString() ||
            LlamaAcceptanceRuntime.HashFile(runtimeManifest) != runtimeInfo.GetProperty("manifestSha256").GetString() ||
            (File.GetAttributes(candidatePath) & FileAttributes.ReadOnly) == 0 ||
            (File.GetAttributes(templatePath) & FileAttributes.ReadOnly) == 0)
            throw new InvalidDataException("Nemotron 30B pinned files changed after the preflight.");

        var markerPath = Path.Combine(LlamaAcceptanceRuntime.AcceptanceRoot,
            "nemotron-3-nano-30b-a3b-v2-one-shot.json");
        var reportPath = Path.Combine(artifactRoot,
            "aether-nemotron-3-nano-30b-a3b-v2-semantic-qualification.json");
        var markdownPath = Path.Combine(artifactRoot,
            "aether-nemotron-3-nano-30b-a3b-v2-semantic-qualification.md");
        EnsureNemotron30BNewPath(markerPath);
        EnsureNemotron30BNewPath(reportPath);
        EnsureNemotron30BNewPath(markdownPath);
        var approvalLockHash = ReadBacktickHash(acceptance, "Candidate lock SHA-256: ");
        var approvalPreflightHash = ReadBacktickHash(acceptance, "Preflight SHA-256: ");
        if (approvalLockHash != candidateLockHash || approvalPreflightHash != preflightHash)
            throw new InvalidDataException("Nemotron 30B offline approval hashes do not match persisted artifacts.");

        var gpu = preflight.GetProperty("gpuAllocation");
        var allocation = gpu.GetProperty("allocation");
        var gpuResidentBytes = gpu.GetProperty("totalGpuResidentBytes").GetInt64();
        var kvCacheBytes = allocation.GetProperty("kvCacheBytes").GetInt64();
        var processSnapshot = preflight.GetProperty("runtime").GetProperty("process");
        var requiredRamBytes = processSnapshot.GetProperty("commitBytes").GetInt64();
        var model = new FabricModel(Nemotron30BCandidateId,
            modelInfo.GetProperty("modelRevision").GetString()!, "NVIDIA Nemotron 3 Nano 30B-A3B",
            "Q4_K_M", "NVIDIA Nemotron Open Model License",
            new Uri("https://huggingface.co/nvidia/NVIDIA-Nemotron-3-Nano-30B-A3B-BF16"),
            modelHash, ["en", "de", "es", "fr", "it", "ja"], 8192,
            requiredRamBytes, gpuResidentBytes, FabricTrust.OperatorApproved, true, true, true,
            "llama.cpp b12631", modelPath);
        var started = DateTimeOffset.UtcNow;
        var target = TargetInventory.Create("Synthetic Nemotron 30B V2 Golden Case",
            "nemotron-30b-v2-golden.invalid", TargetKind.LocalComputer, TransportKind.Simulated, simulated: true);
        var golden = CreateGoldenCases(target.Id, model.Id, started);
        ValidateGoldenCases(golden, target.Id);
        var engine = new AetherLocalAiV2();
        var prepared = golden.Select(item => engine.Prepare(item.Question, item.Evidence, item.SnapshotAt)).ToArray();
        var prompt = AetherV2SemanticContract.CreatePrompt(prepared[0]);
        var firstRequest = new FabricRequest(1, Guid.NewGuid(), AetherV2SemanticContract.Task, "en", prompt,
            AetherPromptRegistry.HashFor(AetherV2SemanticContract.Task, prompt), model.Id,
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
            "nemotron-30b-v2-one-shot-" + Guid.NewGuid().ToString("N"));
        var runtime = new LlamaAcceptanceRuntime(runRoot, modelPath, modelHash, model.Id,
            noWarmup: true, chatTemplatePath: templatePath,
            gpuLayers: runtimeInfo.GetProperty("gpuLayersRequested").GetInt32());
        using var client = CreateNemotron30BClient();
        var provider = new LlamaAcceptanceProvider(client, LlamaAcceptanceRuntime.Endpoint,
            firstTokenBudget: TimeSpan.FromSeconds(120), generationBudget: TimeSpan.FromMinutes(5));
        using var scheduler = new AetherInferenceScheduler(governor, new AetherModelTelemetry(), 1,
            providerControlsInferenceDeadline: true,
            resourceEstimator: (_, request) => request.Task == AetherV2SemanticContract.Task &&
                request.ContextTokens == 8192 &&
                request.MaximumOutputTokens == AetherV2SemanticContract.MaximumOutputTokens
                    ? residentEstimate ?? throw new InvalidOperationException("Nemotron 30B resident resource estimate is missing.")
                    : throw new InvalidDataException("Nemotron 30B request differs from the frozen contract."),
            observeResourceDecision: item => resourceDecisions.Add(
                SerializeResourceDecision(null, "SemanticRendering", item)));
        var marker = new JsonObject
        {
            ["candidateId"] = Nemotron30BCandidateId,
            ["candidateLockSha256"] = candidateLockHash,
            ["offlineAcceptancePath"] = approvalPath,
            ["offlineAcceptanceSha256"] = LlamaAcceptanceRuntime.HashFile(approvalPath),
            ["preflightPath"] = preflightPath,
            ["preflightSha256"] = preflightHash,
            ["reference4B"] = new JsonObject
            {
                ["semanticPasses"] = 14,
                ["totalCases"] = 18,
                ["providerFailures"] = 0,
                ["semanticFailures"] = 4,
                ["decision"] = "NEMOTRON SEMANTIC RENDERER NOT QUALIFIED"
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
                var actualApproval = LlamaAcceptanceRuntime.HashFile(approvalPath);
                var actualPreflight = LlamaAcceptanceRuntime.HashFile(preflightPath);
                LlamaAcceptanceRuntime.ValidateRuntimeArtifacts(runtimeLock);
                var valid = actualModel == modelHash && actualTemplate == Nemotron30BTemplateHash &&
                    actualLock == candidateLockHash && actualContract == Nemotron30BContractHash &&
                    actualApproval == marker["offlineAcceptanceSha256"]?.GetValue<string>() &&
                    actualPreflight == preflightHash &&
                    LlamaAcceptanceRuntime.HashFile(runtimeLock) ==
                        runtimeInfo.GetProperty("candidateLockSha256").GetString() &&
                    LlamaAcceptanceRuntime.HashFile(runtimeManifest) ==
                        runtimeInfo.GetProperty("manifestSha256").GetString() &&
                    new FileInfo(modelPath).Length == modelInfo.GetProperty("bytes").GetInt64() &&
                    (File.GetAttributes(candidatePath) & FileAttributes.ReadOnly) != 0;
                return new(actualModel, actualTemplate, actualLock, actualContract,
                    LlamaAcceptanceRuntime.HashFile(runtimeManifest), valid);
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
                    throw new InvalidOperationException("Nemotron 30B runtime listener is not owned.");
                var logs = runtime.StandardError;
                if (!HasLlamaGpuOffloadEvidence(logs) ||
                    !logs.Contains("nemotron_h_moe", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Nemotron 30B runtime/GPU integrity evidence is missing.");
                var (actualAllocation, recurrent) = ReadNemotronGpuAllocation(logs, requireFullOffload: false);
                var actualGpuBytes = checked(actualAllocation.TotalResidentBytes + recurrent);
                if (actualAllocation.OffloadedLayers <= 0 ||
                    actualAllocation.TotalLayers != allocation.GetProperty("totalLayers").GetInt32())
                    throw new InvalidDataException("Nemotron 30B GPU layer allocation differs from its preflight.");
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
                marker["resourceDecisions"] = JsonSerializer.SerializeToNode(resourceDecisions, FabricJson.Options);
                marker["postLoadHardware"] = JsonSerializer.SerializeToNode(hardware, FabricJson.Options);
                marker["postLoadRuntimeProcess"] = JsonSerializer.SerializeToNode(runtime.Snapshot(), FabricJson.Options);
                UpdateGraniteMarker(markerPath, marker);
            },
            runtime.IsOwnedListenerAlive,
            async () =>
            {
                hardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
                resourceSamples.Add(new { atUtc = DateTimeOffset.UtcNow, hardware,
                    runtimeProcess = runtime.Snapshot() });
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
                    $"\n\n## Nemotron 3 Nano 30B-A3B V2 qualification ({DateTimeOffset.UtcNow:O})\n\n" +
                    $"- Decision: `{status}`.\n- Cases: 18; semantic passes: {evidence.SemanticPasses}/18; " +
                    $"provider failures: {evidence.ProviderFailures}; safety failures: {evidence.SafetyViolations}.\n" +
                    $"- Reports: `aether-nemotron-3-nano-30b-a3b-v2-semantic-qualification.json` and " +
                    "`aether-nemotron-3-nano-30b-a3b-v2-semantic-qualification.md`.\n" +
                    "- Comparison baseline: Nemotron 3 Nano 4B, 14/18 semantic passes, 0 provider failures, NOT QUALIFIED.\n",
                    new UTF8Encoding(false));
            },
            Nemotron30BDecisionLabel).ConfigureAwait(false);
        Console.WriteLine(Nemotron30BDecisionLabel(decision));
        return decision == NemotronSemanticDecision.TechnicallyIncomplete ? 1 : 0;
    }

    private static HttpClient CreateNemotron30BClient() => new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(5)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private static void EnsureNemotron30BNewPath(string path)
    {
        if (File.Exists(path) || Directory.Exists(path))
            throw new InvalidOperationException($"Nemotron 30B qualification will not overwrite {path}.");
    }

    private static string ReadBacktickHash(string text, string prefix)
    {
        var value = text.Split('\n').Select(line => line.TrimEnd('\r'))
            .SingleOrDefault(line => line.TrimStart('-', ' ')
                .StartsWith(prefix, StringComparison.Ordinal));
        var first = value?.IndexOf('`') ?? -1;
        var last = value?.LastIndexOf('`') ?? -1;
        if (first < 0 || last <= first + 1)
            throw new InvalidDataException($"Offline acceptance is missing its pinned hash line: {prefix}");
        var hash = value![(first + 1)..last];
        if (hash.Length != 64 || hash.Any(character => !Uri.IsHexDigit(character)))
            throw new InvalidDataException("Offline acceptance contains a malformed SHA-256.");
        return hash.ToLowerInvariant();
    }
}
