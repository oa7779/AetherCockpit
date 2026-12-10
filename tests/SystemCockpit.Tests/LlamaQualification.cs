using System.Collections.Immutable;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using AetherOperations;
using AetherOperations.Intelligence;
using AetherOperations.Platform;
using SystemCockpit.Services;

internal static partial class PhiModelDecisionBenchmark
{
    private sealed record LlamaCaseRecord(string CaseId, CaseResult Result, object? ResourcesBefore,
        object? ResourcesAfter, object ServerAfter);
    private sealed record LlamaRequestRecord(int Number, string CaseId, string Stage, LlamaStreamObservation Observation);
    private sealed record LlamaPhaseRecord(string Name, string Root, int? ProcessId, DateTimeOffset? ProcessStartedAt,
        DateTimeOffset? ListenerReadyAt, DateTimeOffset? ModelReadyAt, DateTimeOffset? CleanupStartedAt,
        DateTimeOffset? CleanupCompletedAt, int? ExitCode, bool? ListenerRemoved, string? ModelHashBefore,
        string? ModelHashAfter, string? CleanupFailure, object? FinalServerSnapshot, string? Failure);

    private static bool HasLlamaGpuOffloadEvidence(string logs)
    {
        var matches = Regex.Matches(logs, @"offload(?:ed|ing)\s+(?<layers>\d+)(?:/\d+)?[^\r\n]*(?:GPU|CUDA)",
            RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
        return logs.Contains("CUDA", StringComparison.OrdinalIgnoreCase) && matches.Any(match =>
            int.TryParse(match.Groups["layers"].Value, out var layers) && layers > 0);
    }

    public static async Task<int> RunLlamaQualificationAsync(string root, string lockPath, string baselinePath)
    {
        SelectQwen4B();
        if (!Path.IsPathFullyQualified(root) || Directory.Exists(root) || File.Exists(root) ||
            !PathEquals(Path.GetDirectoryName(root)!, LlamaAcceptanceRuntime.AcceptanceRoot))
            throw new ArgumentException("The qualification needs a new run root under LocalAI.Acceptance.");
        if (!Path.IsPathFullyQualified(lockPath) || !Path.IsPathFullyQualified(baselinePath))
            throw new ArgumentException("Lock and baseline paths must be absolute.");
        var baseline = ReadPhiBaselineForQwen(baselinePath);
        Directory.CreateDirectory(root);
        var reportPath = Path.Combine(root, "qualification-report.json");
        var started = DateTimeOffset.UtcNow;
        var model = Qwen35SmallModel();
        var phases = new List<LlamaPhaseRecord>();
        var results = new List<LlamaCaseRecord>();
        var requests = new List<LlamaRequestRecord>();
        var currentPhase = "Preflight";
        string? currentCase = null, currentStage = null, failure = null;
        string? decision = null, modelDecision = null;
        object? resourcesAtFailure = null, serverAtFailure = null;
        var target = TargetInventory.Create("Synthetischer Qwen3.5-2B Golden Case",
            "qwen35-small-tier.invalid", TargetKind.LocalComputer, TransportKind.Simulated, simulated: true);
        var cases = CreateGoldenCases(target.Id, "qwen35-2b-small-tier", started);
        ValidateGoldenCases(cases, target.Id);
        if (cases.Length != 18) throw new InvalidDataException("Expected exactly 18 Golden Cases.");
        var metrics = new NativeMetrics();
        using var resourceGate = new SemaphoreSlim(1, 1);
        using var client = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(5)
        }) { Timeout = Timeout.InfiniteTimeSpan };
        var provider = new LlamaAcceptanceProvider(client, LlamaAcceptanceRuntime.Endpoint);

        void Save() => WriteJsonAtomically(reportPath, new
        {
            schema = 1, runId = Path.GetFileName(root), startedAt = started,
            updatedAt = DateTimeOffset.UtcNow, status = decision is null ? "Running" : "Finished",
            runtimeDecision = decision, modelDecision, currentPhase, currentCase, currentStage, failure,
            runtime = new
            {
                executable = LlamaAcceptanceRuntime.Executable,
                executableSha256 = "f3b28aba6339d8c966765131c6b47f5503ab8588e82f45b30d737b5837b2f73d",
                build = "b12631", commit = "e300919cc704ddde3a8a8346a8714f57eeeee71b",
                candidateLock = lockPath, candidateLockSha256 = LlamaAcceptanceRuntime.LockDigest,
                manifestSha256 = LlamaAcceptanceRuntime.ManifestDigest, endpoint = LlamaAcceptanceRuntime.Endpoint
            },
            model = new { model.Id, blob = LlamaAcceptanceRuntime.ModelPath, blobSha256 = LlamaAcceptanceRuntime.ModelDigest },
            nonThinking = new { chat_template_kwargs = new { enable_thinking = false }, reasoning_format = "deepseek" },
            sampling = new
            {
                temperature = 0, topK = 20, topP = 0.95, minP = 0, presencePenalty = 1.5,
                repeatPenalty = 1, repeatLastN = 64, seed = (int?)null, contextTokens = 8192,
                maximumOutputTokens = 1536, evidence = "Qualified model parameters and prior runtime defaults; seed omitted."
            },
            baselineQwen2B = new { cases = 18, directPasses = 0, repairPasses = 0, fallbacks = 17 },
            baselinePhiD = new { baseline.ModelId, baseline.DirectPasses, baseline.RepairPasses, baseline.Fallbacks },
            goldenCaseCount = cases.Length, completedCases = results.Count,
            summary = results.Count == 0 ? null : SummarizeVariant("D", "Reduced",
                "temperature=0; top_k=20; top_p=0.95; min_p=0; presence_penalty=1.5; repeat_penalty=1; seed omitted; ctx=8192; max=1536",
                results.Select(item => item.Result).ToImmutableArray(), cases.Length, failure is null ? 0 : 1),
            intentBreakdown = results.GroupBy(item => item.Result.Intent).Select(group => new
            {
                intent = group.Key, cases = group.Count(),
                modelQualityPasses = group.Count(item => item.Result.ModelQualityAccepted),
                fallbacks = group.Count(item => item.Result.Fallback)
            }).ToArray(),
            modelDecisionCriteria = "Qualified: 18 model-quality passes and no fallback; borderline: at least one model-quality pass; otherwise not qualified.",
            phases, requests, cases = results, resourcesAtFailure, serverAtFailure
        });

        async Task RunPhaseAsync(string name, Func<LlamaAcceptanceRuntime, Task> work)
        {
            currentPhase = name;
            LlamaAcceptanceRuntime.ValidateArtifacts(lockPath);
            var runtime = new LlamaAcceptanceRuntime(Path.Combine(root, name));
            Exception? original = null;
            object? lastSnapshot = null;
            try
            {
                await runtime.StartAsync(CancellationToken.None).ConfigureAwait(false);
                if (!HasLlamaGpuOffloadEvidence(runtime.StandardError))
                    throw new InvalidDataException("CUDA backend and GPU offload were not observed in the startup log.");
                runtime.FinishStartupLogCapture();
                await work(runtime).ConfigureAwait(false);
                lastSnapshot = runtime.Snapshot();
                if (!runtime.IsOwnedListenerAlive())
                    throw new InvalidOperationException("The owned llama-server or listener was lost.");
            }
            catch (Exception ex)
            {
                original = ex;
                try { lastSnapshot = runtime.Snapshot(); }
                catch (Exception diagnosticError) when (diagnosticError is InvalidOperationException or System.ComponentModel.Win32Exception)
                { lastSnapshot = new { snapshotFailure = diagnosticError.ToString() }; }
                serverAtFailure = lastSnapshot;
                try { resourcesAtFailure = await CaptureSmokeResourcesAsync(metrics, resourceGate, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception diagnosticError) when (diagnosticError is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
                { resourcesAtFailure = new { snapshotFailure = diagnosticError.ToString() }; }
                throw;
            }
            finally
            {
                string? cleanupError = null;
                try { await runtime.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or
                    System.ComponentModel.Win32Exception or TimeoutException)
                {
                    cleanupError = ex.ToString();
                    if (original is null) failure = cleanupError;
                }
                phases.Add(new(name, Path.Combine(root, name), runtime.ProcessId, runtime.ProcessStartedAt,
                    runtime.ListenerReadyAt, runtime.ModelReadyAt, runtime.CleanupStartedAt,
                    runtime.CleanupCompletedAt, runtime.ExitCode, runtime.ListenerRemoved, runtime.ModelHashBefore,
                    runtime.ModelHashAfter, cleanupError ?? runtime.CleanupFailure, lastSnapshot, original?.ToString()));
                Save();
                if (original is null && cleanupError is not null)
                    throw new InvalidOperationException("llama-server cleanup failed: " + cleanupError);
            }
        }

        Save();
        try
        {
            LlamaAcceptanceRuntime.ValidateArtifacts(lockPath);
            LlamaAcceptanceRuntime.CheckAvailability();
            await RunPhaseAsync("preflight", _ => Task.CompletedTask).ConfigureAwait(false);
            await RunPhaseAsync("smoke", async _ =>
            {
                currentCase = "smoke";
                currentStage = "Initial";
                var prompt = "Antworte ausschließlich mit dem Wort AETHER.";
                var request = new FabricRequest(1, Guid.NewGuid(), "inventory-review", "de", prompt, "smoke",
                    model.Id, 8192, 64, 60, DataClassification.Normal) { Think = false };
                FabricResponse response;
                try { response = await provider.CompleteAsync(model, request, "", null, CancellationToken.None).ConfigureAwait(false); }
                finally { requests.Add(new(requests.Count + 1, currentCase, currentStage, provider.LastObservation)); Save(); }
                ValidateQwenNonThinkingResponse(response);
                if (response.InputTokens is null || response.OutputTokens is null ||
                    !string.Equals(response.DoneReason, "stop", StringComparison.Ordinal) ||
                    !string.Equals(response.Json.Trim(), "AETHER", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The smoke response violated its content, completion or token contract.");
                currentCase = null;
                currentStage = null;
                Save();
            }).ConfigureAwait(false);
            await RunPhaseAsync("golden", async runtime =>
            {
                var hardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
                using var scheduler = new AetherInferenceScheduler(
                    new AetherResourceGovernor(() => hardware,
                        async (_, token) => hardware = await ReadHardwareAsync(token).ConfigureAwait(false)),
                    new AetherModelTelemetry(), 1, providerControlsInferenceDeadline: true);
                var assistant = new AetherAssistant(scheduler);
                foreach (var item in cases)
                {
                    currentCase = item.Id;
                    var before = await CaptureSmokeResourcesAsync(metrics, resourceGate, CancellationToken.None).ConfigureAwait(false);
                    Save();
                    async Task<FabricResponse> Inference(FabricModel requestedModel, FabricRequest request, CancellationToken token)
                    {
                        currentStage = IsRepair(request.Prompt) ? "Repair" : "Initial";
                        try { return await provider.InferAsync(requestedModel, request, token).ConfigureAwait(false); }
                        finally { requests.Add(new(requests.Count + 1, item.Id, currentStage, provider.LastObservation)); Save(); }
                    }
                    var result = await RunCaseAsync(assistant, provider, model, item, "D", PromptStrategy.Reduced,
                        CancellationToken.None, actorPrefix: "Qwen35SmallTier", acceptanceInference: Inference,
                        modelResident: (_, _) => Task.FromResult(runtime.IsOwnedListenerAlive())).ConfigureAwait(false);
                    if (result.Transcripts.Count(trace => trace.Stage == "Repair") > 1)
                        throw new InvalidDataException("The single repair contract was exceeded.");
                    var after = await CaptureSmokeResourcesAsync(metrics, resourceGate, CancellationToken.None).ConfigureAwait(false);
                    results.Add(new(item.Id, result, before, after, runtime.Snapshot()));
                    currentCase = null;
                    currentStage = null;
                    Save();
                    hardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
            if (results.Count != 18) throw new InvalidDataException("The Golden benchmark did not complete all cases.");
            var summary = SummarizeVariant("D", "Reduced", "temperature=0; top_k=20; top_p=0.95; min_p=0; presence_penalty=1.5; repeat_penalty=1; seed omitted; ctx=8192; max=1536",
                results.Select(item => item.Result).ToImmutableArray(), cases.Length, 0);
            modelDecision = summary.ModelQualityPasses == 18 && summary.Fallbacks == 0
                ? "QWEN3.5 4B SMALL-TIER QUALIFIED"
                : summary.ModelQualityPasses > 0 ? "QWEN3.5 4B BORDERLINE" : "QWEN3.5 4B NOT QUALIFIED";
            decision = "LLAMA.CPP RUNTIME QUALIFIED FOR AETHER LOCAL AI";
        }
        catch (Exception ex)
        {
            failure = ex.ToString();
            decision = "LLAMA.CPP RUNTIME QUALIFICATION FAILED";
        }
        Save();
        Console.WriteLine($"{decision}; cases={results.Count}/18; report={reportPath}");
        return decision == "LLAMA.CPP RUNTIME QUALIFIED FOR AETHER LOCAL AI" ? 0 : 1;
    }
}
