using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;

namespace AetherOperations.Intelligence;

public enum FabricSnapshotFreshness { Current, Expiring, Expired, Unavailable }

public sealed class AetherModelTelemetry
{
    private readonly ConcurrentQueue<FabricMetric> _metrics = new();
    private readonly ConcurrentQueue<FabricRoleMetric> _roleMetrics = new();
    public ImmutableArray<FabricMetric> Snapshot => _metrics.ToImmutableArray();
    public ImmutableArray<FabricRoleMetric> RoleSnapshot => _roleMetrics.ToImmutableArray();
    public void Record(FabricMetric metric)
    {
        _metrics.Enqueue(metric);
        while (_metrics.Count > 512) _metrics.TryDequeue(out _);
    }
    public void RecordRoleOutcome(FabricRoleMetric metric)
    {
        ArgumentNullException.ThrowIfNull(metric);
        if (string.IsNullOrWhiteSpace(metric.Model) || metric.Model.Length > 256 ||
            !Enum.IsDefined(metric.Role) || !double.IsFinite(metric.Milliseconds) || metric.Milliseconds < 0)
            throw new ArgumentException("Ungültige Rollenmessung.", nameof(metric));
        _roleMetrics.Enqueue(metric);
        while (_roleMetrics.Count > 256) _roleMetrics.TryDequeue(out _);
    }
}

public sealed record FabricResourceEstimate(
    bool ModelResident,
    long? ModelResidentBytes,
    long AdditionalRequiredRamBytes,
    long AdditionalRequiredVramBytes,
    int ContextTokens,
    long? EstimatedKvCacheBytes,
    bool TextOnly,
    bool ProjectorRequired,
    long RamSafetyReserveBytes,
    long VramSafetyReserveBytes);

public sealed record FabricResourceDecision(
    long? FreeRamBytes,
    long? FreeVramBytes,
    long? ModelResidentBytes,
    long AdditionalRequiredRamBytes,
    long AdditionalRequiredVramBytes,
    int ContextTokens,
    long? EstimatedKvCacheBytes,
    int ParallelSlots,
    long RamSafetyReserveBytes,
    long VramSafetyReserveBytes,
    long RequiredTotalRamBytes,
    long RequiredTotalVramBytes,
    FabricSnapshotFreshness SnapshotFreshness,
    string ResourceDecision,
    string ResourceDecisionReason)
{
    public FabricResourceAmounts SafetyReserveBytes =>
        new(RamSafetyReserveBytes, VramSafetyReserveBytes);
    public FabricResourceAmounts RequiredTotalBytes =>
        new(RequiredTotalRamBytes, RequiredTotalVramBytes);
    public bool VramMeasurementRequired { get; init; }
    public DateTimeOffset? SnapshotCapturedAt { get; init; }
    public DateTimeOffset? VramMeasuredAt { get; init; }
    public DateTimeOffset ResourceCheckAt { get; init; }
    public TimeSpan? SnapshotAge { get; init; }
    public bool SnapshotRefreshed { get; init; }
}

public sealed record FabricResourceAmounts(long RamBytes, long VramBytes);

public sealed class AetherResourceGovernor(Func<FabricHardware> hardware,
    Func<FabricModel, CancellationToken, Task>? refreshHardware = null,
    Func<DateTimeOffset>? utcNow = null)
{
    public const int MaximumContextCharacters = 262144;
    public const long DefaultRamSafetyReserveBytes = 8L << 30;
    public const long DefaultVramSafetyReserveBytes = 2L << 30;
    public const string LocalAcceptanceTransportSmokeTask = "local-transport-smoke";
    public static readonly TimeSpan SnapshotLifetime = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan SnapshotExpiringAfter = TimeSpan.FromSeconds(45);
    public FabricHardware Hardware => hardware();
    public bool CanRefreshHardware => refreshHardware is not null;
    internal DateTimeOffset UtcNow => utcNow?.Invoke() ?? DateTimeOffset.UtcNow;
    public Task RefreshAsync(FabricModel model, CancellationToken token) =>
        refreshHardware is null ? Task.CompletedTask : refreshHardware(model, token);

    internal async Task<bool> RefreshIfRequiredAsync(FabricModel model,
        FabricResourceEstimate? estimate, CancellationToken token)
    {
        if (model.Id == AetherModelRegistry.Fallback.Id) return false;
        var requiresVram = model.RequiredVramBytes > 0 ||
            estimate?.AdditionalRequiredVramBytes > 0 || estimate?.ModelResidentBytes is > 0;
        var freshness = GetSnapshotFreshness(Hardware, UtcNow, requiresVram);
        if (freshness is FabricSnapshotFreshness.Current or FabricSnapshotFreshness.Expiring ||
            !CanRefreshHardware)
            return false;
        await RefreshAsync(model, token).ConfigureAwait(false);
        return true;
    }

    public static FabricSnapshotFreshness GetSnapshotFreshness(FabricHardware state, DateTimeOffset now, bool requireVram)
    {
        if (state.At == default || state.At > now || state.AvailableRamBytes is null)
            return FabricSnapshotFreshness.Unavailable;
        var age = now - state.At;
        if (requireVram)
        {
            if (state.VramMeasuredAt is not { } measured || measured > now || state.AvailableVramBytes is null)
                return FabricSnapshotFreshness.Unavailable;
            age = age > now - measured ? age : now - measured;
        }
        if (age > SnapshotLifetime) return FabricSnapshotFreshness.Expired;
        return age >= SnapshotExpiringAfter ? FabricSnapshotFreshness.Expiring : FabricSnapshotFreshness.Current;
    }

    public FabricResourceDecision Check(FabricModel model, FabricRequest request, int concurrency,
        FabricMode mode, FabricResourceEstimate? estimate = null, bool snapshotRefreshed = false)
    {
        var localTransportSmoke = request.Task == LocalAcceptanceTransportSmokeTask;
        if (!Enum.IsDefined(mode) || mode == FabricMode.Disabled || concurrency is < 1 or > 4 || request.Schema != 1 ||
            request.Id == Guid.Empty || request.TimeoutSeconds is < 1 or > 120 ||
            request.MaximumOutputTokens < 1 ||
            request.MaximumOutputTokens > (localTransportSmoke ? 64 :
                request.Task == AetherV2SemanticContract.Task ? AetherV2SemanticContract.MaximumOutputTokens :
                request.Task == "diagnosis-report" ? 2048 :
                request.Task == "assistant-report" ? 1536 : 1024) ||
            request.Prompt.Length > MaximumContextCharacters ||
            request.Task is not ("inventory-review" or "undecidable" or "assistant-report" or "diagnosis-report" or
                "guardian-summary" or AetherV2LanguageRenderingContract.Task or AetherV2SemanticContract.Task) && !localTransportSmoke ||
            localTransportSmoke && (mode != FabricMode.LocalOnly || request.ExternalConsent ||
                request.Classification != DataClassification.Normal || request.ContextTokens > 8192) ||
            request.ContextTokens is < 0 or > 65536 || request.Language is not ("de" or "en") ||
            request.PromptHash != AetherPromptRegistry.HashFor(request.Task, request.Prompt))
            throw new InvalidOperationException("Inferenzmodus oder Ressourcenvertrag ist ungültig.");
        if (model.Id == AetherModelRegistry.Fallback.Id)
            return new(null, null, null, 0, 0, request.ContextTokens, null, concurrency,
                0, 0, 0, 0, FabricSnapshotFreshness.Current, "Allowed",
                "Deterministic fallback does not reserve model memory.");
        if (model.RequiredRamBytes <= 0 || !model.StructuredOutput || !model.Languages.Contains(request.Language) ||
            request.ContextTokens < 1 || request.ContextTokens > model.DeclaredContextTokens ||
            mode is FabricMode.LocalOnly or FabricMode.CpuOnly && !model.Offline ||
            mode == FabricMode.CpuOnly && model.RequiredVramBytes != 0)
            throw new InvalidOperationException("Modellfähigkeiten oder Offline-/CPU-Vorgabe nicht belegt.");
        estimate ??= new FabricResourceEstimate(false, null, model.RequiredRamBytes,
            model.RequiredVramBytes, request.ContextTokens, null, false, false,
            DefaultRamSafetyReserveBytes, DefaultVramSafetyReserveBytes);
        if (estimate.AdditionalRequiredRamBytes < 0 || estimate.AdditionalRequiredVramBytes < 0 ||
            estimate.ContextTokens != request.ContextTokens || estimate.EstimatedKvCacheBytes is < 0 ||
            estimate.RamSafetyReserveBytes < 0 || estimate.VramSafetyReserveBytes < 0 ||
            estimate.ModelResidentBytes is < 0 ||
            estimate.ModelResident && estimate.ModelResidentBytes is null ||
            estimate.ProjectorRequired && estimate.TextOnly)
            throw new InvalidOperationException("Ressourcenschätzung ist unvollständig oder widersprüchlich.");
        var state = Hardware;
        var now = UtcNow;
        var requiresVram = model.RequiredVramBytes > 0 || estimate.AdditionalRequiredVramBytes > 0 ||
            estimate.ModelResidentBytes is > 0;
        var freshness = GetSnapshotFreshness(state, now, requiresVram);
        var snapshotAge = state.At == default || state.At > now
            ? (TimeSpan?)null
            : now - state.At;
        if (requiresVram && state.VramMeasuredAt is { } vramMeasuredAt)
        {
            if (vramMeasuredAt > now)
                snapshotAge = null;
            else if (snapshotAge is { } currentAge && now - vramMeasuredAt > currentAge)
                snapshotAge = now - vramMeasuredAt;
        }
        else if (requiresVram)
        {
            snapshotAge = null;
        }
        var availableRam = state.AvailableRamBytes;
        var availableVram = state.AvailableVramBytes;
        var requiredRam = checked(estimate.AdditionalRequiredRamBytes * concurrency +
            estimate.RamSafetyReserveBytes);
        var requiredVram = checked(estimate.AdditionalRequiredVramBytes * concurrency +
            estimate.VramSafetyReserveBytes);
        var reason = freshness switch
        {
            FabricSnapshotFreshness.Expired => "Hardwaremessung ist abgelaufen.",
            FabricSnapshotFreshness.Unavailable => availableRam is null
                ? "RAM-Messwert fehlt."
                : requiresVram && availableVram is null
                    ? "VRAM-Messwert fehlt." : "Zeitstempel der Hardwaremessung fehlt.",
            _ when availableRam is null =>
                "RAM-Messwert fehlt.",
            _ when availableRam.Value < requiredRam =>
                $"RAM zu knapp: gemessen frei {availableRam.Value} Bytes, erforderlich {requiredRam} Bytes.",
            _ when requiresVram && availableVram is null =>
                "VRAM-Messwert fehlt.",
            _ when requiresVram && availableVram is { } vram && vram < requiredVram =>
                $"VRAM zu knapp: gemessen frei {vram} Bytes, erforderlich {requiredVram} Bytes.",
            _ => "Messwerte aktuell; zusätzliche Anforderungen inklusive Sicherheitsreserve erfüllt."
        };
        var allowed = (freshness is FabricSnapshotFreshness.Current or FabricSnapshotFreshness.Expiring) &&
            availableRam is { } ram && ram >= requiredRam &&
            (!requiresVram || availableVram is { } availableGpu && availableGpu >= requiredVram) &&
            (!estimate.ModelResident || estimate.ModelResidentBytes is not null);
        var decision = new FabricResourceDecision(state.AvailableRamBytes, state.AvailableVramBytes,
            estimate.ModelResidentBytes, estimate.AdditionalRequiredRamBytes,
            estimate.AdditionalRequiredVramBytes, estimate.ContextTokens,
            estimate.EstimatedKvCacheBytes, concurrency, estimate.RamSafetyReserveBytes,
            estimate.VramSafetyReserveBytes, requiredRam, requiredVram, freshness,
            allowed ? "Allowed" : "Blocked", reason)
        {
            VramMeasurementRequired = requiresVram,
            SnapshotCapturedAt = state.At == default ? null : state.At,
            VramMeasuredAt = state.VramMeasuredAt,
            ResourceCheckAt = now,
            SnapshotAge = snapshotAge,
            SnapshotRefreshed = snapshotRefreshed
        };
        if (!allowed)
            throw new FabricResourceException(decision.ResourceDecisionReason, decision);
        return decision;
    }
}

public sealed class AetherInferenceScheduler : IDisposable
{
    private readonly AetherResourceGovernor governor;
    private readonly AetherModelTelemetry telemetry;
    private readonly SemaphoreSlim _slots;
    private readonly SemaphoreSlim _large = new(1, 1);
    private readonly bool _providerControlsInferenceDeadline;
    private readonly TimeSpan? _acceptanceSchedulerDeadline;
    private readonly Action<FabricDeadlineObservation>? _observeAcceptanceDeadline;
    private readonly Func<FabricModel, FabricRequest, FabricResourceEstimate?>? _resourceEstimator;
    private readonly Action<FabricResourceDecision>? _observeResourceDecision;
    private readonly object _resources = new();
    private long _reservedRam, _reservedVram;
    private int _queued, _active;
    public AetherInferenceScheduler(AetherResourceGovernor governor, AetherModelTelemetry telemetry,
        int maximumConcurrentRequests = 4)
    {
        if (maximumConcurrentRequests is < 1 or > 4)
            throw new ArgumentOutOfRangeException(nameof(maximumConcurrentRequests));
        this.governor = governor;
        this.telemetry = telemetry;
        _slots = new(maximumConcurrentRequests, maximumConcurrentRequests);
    }
    internal AetherInferenceScheduler(AetherResourceGovernor governor, AetherModelTelemetry telemetry,
        int maximumConcurrentRequests, bool providerControlsInferenceDeadline,
        TimeSpan? acceptanceSchedulerDeadline = null,
        Action<FabricDeadlineObservation>? observeAcceptanceDeadline = null,
        Func<FabricModel, FabricRequest, FabricResourceEstimate?>? resourceEstimator = null,
        Action<FabricResourceDecision>? observeResourceDecision = null)
        : this(governor, telemetry, maximumConcurrentRequests)
    {
        if (acceptanceSchedulerDeadline is { } deadline && deadline <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(acceptanceSchedulerDeadline));
        _providerControlsInferenceDeadline = providerControlsInferenceDeadline;
        _acceptanceSchedulerDeadline = acceptanceSchedulerDeadline;
        _observeAcceptanceDeadline = observeAcceptanceDeadline;
        _resourceEstimator = resourceEstimator;
        _observeResourceDecision = observeResourceDecision;
    }
    public int Queued => Volatile.Read(ref _queued);
    public int Active => Volatile.Read(ref _active);
    internal void RecordRoleOutcome(string model, FabricModelRole role, bool validated, double milliseconds) =>
        telemetry.RecordRoleOutcome(new(model, role, validated, milliseconds));
    public Task<FabricResponse> RunAsync(FabricModel model, IAetherInferenceProvider provider,
        FabricRequest request, FabricMode mode, CancellationToken token) =>
        RunCoreAsync(model, provider, request, mode, token);

    internal Task<FabricResponse> RetryWithoutRefreshAsync(FabricModel model, IAetherInferenceProvider provider,
        FabricRequest request, FabricMode mode, CancellationToken token) =>
        RunCoreAsync(model, provider, request, mode, token);

    private async Task<FabricResponse> RunCoreAsync(FabricModel model, IAetherInferenceProvider provider,
        FabricRequest request, FabricMode mode, CancellationToken token)
    {
        if (Interlocked.Increment(ref _queued) > 16)
        { Interlocked.Decrement(ref _queued); throw new InvalidOperationException("Inferenzwarteschlange voll."); }
        var waiting = true; var slot = false; var large = false;
        var budget = _acceptanceSchedulerDeadline ??
            TimeSpan.FromSeconds(request.TimeoutSeconds is >= 1 and <= 120 ? request.TimeoutSeconds : 1);
        var deadlineStartedAt = DateTimeOffset.UtcNow;
        var schedulerDeadline = new FabricDeadlineObservation("Scheduler", "Preflight", budget.TotalMilliseconds,
            deadlineStartedAt, deadlineStartedAt + budget, null, null, null);
        using var deadline = new CancellationTokenSource(budget);
        _observeAcceptanceDeadline?.Invoke(schedulerDeadline);
        using var deadlineRegistration = deadline.Token.Register(() =>
            _observeAcceptanceDeadline?.Invoke(schedulerDeadline with
            {
                CancelledAt = DateTimeOffset.UtcNow,
                OuterCancellationRequested = token.IsCancellationRequested
            }));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        var watch = Stopwatch.StartNew();
        var before = Environment.WorkingSet;
        string result = "Fehler"; FabricResponse? response = null;
        try
        {
            if (model.RequiredRamBytes >= 4L * 1024 * 1024 * 1024 || model.RequiredVramBytes > 0)
            { await _large.WaitAsync(linked.Token).ConfigureAwait(false); large = true; }
            await _slots.WaitAsync(linked.Token).ConfigureAwait(false); slot = true;
            Interlocked.Decrement(ref _queued); waiting = false;
            Interlocked.Increment(ref _active);
            var reserved = false;
            long reservedRamBytes = 0;
            long reservedVramBytes = 0;
            try
            {
                var estimate = _resourceEstimator?.Invoke(model, request);
                var snapshotRefreshed = await governor.RefreshIfRequiredAsync(model,
                    estimate, linked.Token).ConfigureAwait(false);
                FabricResourceDecision resourceDecision;
                try
                {
                    resourceDecision = governor.Check(model, request, 1, mode,
                        estimate, snapshotRefreshed);
                }
                catch (FabricResourceException ex)
                {
                    if (ex.Decision is { } blockedDecision)
                        _observeResourceDecision?.Invoke(blockedDecision);
                    throw;
                }
                _observeResourceDecision?.Invoke(resourceDecision);
                if (model.Id != AetherModelRegistry.Fallback.Id)
                    lock (_resources)
                    {
                        var hardware = governor.Hardware;
                        if (hardware.AvailableRamBytes is not { } ram ||
                            _reservedRam + resourceDecision.AdditionalRequiredRamBytes >
                                ram - resourceDecision.RamSafetyReserveBytes ||
                            resourceDecision.VramMeasurementRequired &&
                                (hardware.AvailableVramBytes is not { } vram ||
                                 _reservedVram + resourceDecision.AdditionalRequiredVramBytes >
                                    vram - resourceDecision.VramSafetyReserveBytes))
                            throw new InvalidOperationException("Gemeinsames Inferenz-Speicherbudget bereits reserviert.");
                        _reservedRam += resourceDecision.AdditionalRequiredRamBytes;
                        _reservedVram += resourceDecision.AdditionalRequiredVramBytes;
                        reservedRamBytes = resourceDecision.AdditionalRequiredRamBytes;
                        reservedVramBytes = resourceDecision.AdditionalRequiredVramBytes;
                        reserved = true;
                    }
                var providerRequest = request;
                if (_providerControlsInferenceDeadline)
                {
                    var observe = request.ObserveInferenceMilestone;
                    providerRequest = request with
                    {
                        ObserveInferenceMilestone = (milestone, at) =>
                        {
                            if (milestone == FabricInferenceMilestone.RequestSent &&
                                !deadline.IsCancellationRequested)
                            {
                                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                                _observeAcceptanceDeadline?.Invoke(schedulerDeadline with
                                    { Phase = "DisabledAfterRequest", DeadlineAt = null });
                            }
                            observe?.Invoke(milestone, at);
                        }
                    };
                }
                response = await provider.InferAsync(model, providerRequest, linked.Token).ConfigureAwait(false);
                if (request.ModelId != model.Id || response.ModelId != model.Id || response.Json.Length > (provider.Info.Kind == FabricProviderKind.Deterministic ? 65536 : 16384) ||
                    response.InputTokens < 0 || response.OutputTokens < 0 || response.OutputTokens > request.MaximumOutputTokens ||
                    response.GenerationSeconds is { } seconds && (!double.IsFinite(seconds) || seconds < 0) ||
                    response.LoadSeconds is { } load && (!double.IsFinite(load) || load < 0) ||
                    response.FirstTokenSeconds is { } first && (!double.IsFinite(first) || first < 0))
                    throw new InvalidDataException("Providerergebnis verletzt Identitäts-/Ausgabevertrag.");
                result = "Erfolgreich";
                return response;
            }
            finally
            {
                if (reserved) lock (_resources)
                {
                    _reservedRam -= reservedRamBytes;
                    _reservedVram -= reservedVramBytes;
                }
                Interlocked.Decrement(ref _active);
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        { result = token.IsCancellationRequested ? "Abgebrochen" : "Zeitlimit"; throw; }
        finally
        {
            if (waiting) Interlocked.Decrement(ref _queued);
            if (slot) _slots.Release();
            if (large) _large.Release();
            telemetry.Record(new(request.Id, provider.Info.Id, model.Id, request.Task, watch.Elapsed.TotalMilliseconds,
                response?.InputTokens, response?.OutputTokens, before, Environment.WorkingSet, result,
                provider.Info.Kind == FabricProviderKind.Mock));
        }
    }
    public void Dispose()
    {
        if (Active != 0 || Queued != 0) throw new InvalidOperationException("Inferenz zuerst abbrechen und abwarten.");
        _slots.Dispose(); _large.Dispose();
    }
}

public sealed class AetherModelRouter(AetherModelRegistry registry, AetherModelTelemetry telemetry)
{
    private const int MinimumRoleObservationsPerCandidate = 1;
    public Guid RegistryDiagnosticId => registry.DiagnosticId;
    public (FabricModel Model, IAetherInferenceProvider Provider, string Reason) Route(string language,
        FabricMode mode, DataClassification classification, string? preference = null, int minimumContextTokens = 0,
        FabricHardware? hardware = null, bool automaticOnly = false,
        FabricModelRole role = FabricModelRole.DiagnosticReasoner)
    {
        if (mode == FabricMode.Disabled || !Enum.IsDefined(role))
            throw new InvalidOperationException("KI, deterministischer Assistent oder Modellrolle ist ungültig.");
        var scores = telemetry.Snapshot;
        if (preference == AetherModelRegistry.Fallback.Id)
        {
            var fixedPath = registry.Entries.Single(e => e.Model.Id == preference);
            return (fixedPath.Model, fixedPath.Provider, "Bewusst regelbasiert; kein Sprachmodell angefordert.");
        }
        if (preference is not null && !registry.Entries.Any(e => e.Model.Id == preference))
            throw new InvalidOperationException("Gewähltes Modell ist nicht freigegeben registriert.");
        var candidates = registry.Entries.Where(item => item.Model.Id != AetherModelRegistry.Fallback.Id &&
            (!automaticOnly || registry.IsAutomatic(item.Model.Id)) &&
            item.Provider.Info.Status == FabricStatus.Ready && item.Model.Languages.Contains(language) &&
            item.Model.StructuredOutput && item.Model.DeclaredContextTokens >= minimumContextTokens &&
            (preference is null || item.Model.Id == preference) &&
            (hardware is null || hardware.AvailableRamBytes is { } ram && item.Model.RequiredRamBytes <= ram - (8L << 30) &&
                (item.Model.RequiredVramBytes == 0 || hardware.AvailableVramBytes is { } vram && item.Model.RequiredVramBytes <= vram - (2L << 30))) &&
            (mode == FabricMode.ExternalAllowed || item.Model.Offline) &&
            (classification == DataClassification.Normal || item.Provider is CompatibleInferenceProvider { IsLoopback: true }) &&
            (mode != FabricMode.CpuOnly || item.Model.RequiredVramBytes == 0)).ToArray();
        var roleSamples = telemetry.RoleSnapshot.Where(metric => metric.Role == role)
            .GroupBy(metric => metric.Model, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var roleMeasuredForAll = candidates.Length > 0 && candidates.All(candidate =>
            roleSamples.TryGetValue(candidate.Model.Id, out var samples) &&
            samples.Length >= MinimumRoleObservationsPerCandidate);
        var orderedCandidates = candidates
            .OrderByDescending(item => item.Model.Id == preference)
            .ThenBy(item => roleMeasuredForAll && role == FabricModelRole.FastAssistant
                ? roleSamples[item.Model.Id].Where(metric => metric.Validated)
                    .Select(metric => metric.Milliseconds).DefaultIfEmpty(double.MaxValue).Average() : 0)
            .ThenByDescending(item => roleMeasuredForAll && role == FabricModelRole.DiagnosticReasoner
                ? roleSamples[item.Model.Id].Count(metric => metric.Validated) /
                  (double)roleSamples[item.Model.Id].Length : 0)
            .ThenBy(item => roleMeasuredForAll && role == FabricModelRole.DiagnosticReasoner
                ? roleSamples[item.Model.Id].Average(metric => metric.Milliseconds) : 0)
            .ThenBy(item => scores.Count(m => m.Model == item.Model.Id && m.Result != "Erfolgreich"))
            .ThenByDescending(item => item.Model.AutomaticSelectionPriority)
            .ThenBy(item => mode == FabricMode.Speed
                ? scores.Where(m => m.Model == item.Model.Id && m.Result == "Erfolgreich").Select(m => m.Milliseconds).DefaultIfEmpty(double.MaxValue).Average() : 0)
            .ThenBy(item => mode == FabricMode.Quality ? -item.Model.DeclaredContextTokens : item.Model.RequiredRamBytes).ToArray();
        var selected = orderedCandidates.FirstOrDefault();
        if (selected.Model is not null)
            return (selected.Model, selected.Provider, roleMeasuredForAll
                ? $"Rolle {role}: alle geeigneten Kandidaten besitzen mindestens eine Rollenmessung; gemessene Rollenleistung berücksichtigt."
                : $"Rolle {role}: noch keine ausreichenden Rollenmessungen für alle Kandidaten; bisherige freigegebene Priorität bleibt maßgeblich.");
        var fallback = registry.Entries.Single(e => e.Model.Id == AetherModelRegistry.Fallback.Id);
        return (fallback.Model, fallback.Provider, $"Kein freigegebenes geeignetes Sprachmodell für {role}; ausdrücklicher deterministischer Pfad.");
    }
}

public sealed class AetherCapabilityProfiler(AetherInferenceScheduler scheduler, AetherResourceGovernor governor)
{
    public async Task<ImmutableArray<FabricProfileStage>> MeasureAsync(FabricModel model, IAetherInferenceProvider provider,
        ImmutableArray<int> contexts, ImmutableArray<int> parallelism, bool confirmed, CancellationToken token)
    {
        if (!confirmed || contexts.IsDefaultOrEmpty || contexts.Length > 6 || contexts.Any(c => c is not (1024 or 4096 or 8192 or 16384 or 32768 or 65536)) ||
            parallelism.IsDefaultOrEmpty || parallelism.Any(c => c is not (1 or 2 or 4)) || parallelism.Length > 3)
            throw new ArgumentException("Explizite begrenzte Profilfreigabe erforderlich.");
        var results = ImmutableArray.CreateBuilder<FabricProfileStage>();
        foreach (var context in contexts.Distinct().Order())
        foreach (var concurrent in parallelism.Distinct().Order())
        {
            token.ThrowIfCancellationRequested();
            var watch = Stopwatch.StartNew(); var before = Environment.WorkingSet;
            var prompt = AetherContextManager.ProfilePrompt(Math.Min(context * 3, 240000));
            var request = new FabricRequest(1, Guid.NewGuid(), "inventory-review", "de", prompt, AetherPromptRegistry.Hash,
                model.Id, model.Id == AetherModelRegistry.Fallback.Id ? 0 : context, 512, 60, DataClassification.Normal);
            try
            {
                governor.Check(model, request, concurrent, FabricMode.LocalOnly);
                var responses = await Task.WhenAll(Enumerable.Range(0, concurrent).Select(_ => scheduler.RunAsync(model,
                    provider, request with { Id = Guid.NewGuid() }, FabricMode.LocalOnly, token))).ConfigureAwait(false);
                var first = responses[0];
                results.Add(new(model.Id, context, concurrent, first.InputTokens, watch.Elapsed.TotalMilliseconds,
                    first.GenerationSeconds is > 0 && first.OutputTokens is { } tokens ? tokens / first.GenerationSeconds : null,
                    Environment.WorkingSet - before,
                    model.Id == AetherModelRegistry.Fallback.Id ? "Modelllos; keine Token-/Modellkontextmessung" :
                        first.InputTokens is null ? "Tokenzahl nicht belegt; keine Kontextfreigabe" : "Gemessen; tatsächliche Eingabetoken beachten",
                    provider.Info.Kind == FabricProviderKind.Mock));
                if (model.Id == AetherModelRegistry.Fallback.Id || first.InputTokens is null) return results.ToImmutable();
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or InvalidDataException or OperationCanceledException && !token.IsCancellationRequested)
            {
                results.Add(new(model.Id, context, concurrent, null, watch.Elapsed.TotalMilliseconds, null,
                    Environment.WorkingSet - before, "Gestoppt: " + ex.GetType().Name + "; Entladen nicht als bestätigt behauptet", provider.Info.Kind == FabricProviderKind.Mock));
                return results.ToImmutable();
            }
        }
        return results.ToImmutable();
    }
}
