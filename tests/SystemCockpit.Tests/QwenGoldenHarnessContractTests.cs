using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AetherOperations;
using AetherOperations.Intelligence;
using SystemCockpit.Services;

internal static partial class PhiModelDecisionBenchmark
{
    private sealed class QwenGoldenFixture
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private Task? _server;
        private FabricModel? _model;
        private GoldenCase? _currentCase;
        private string? _root;
        private Exception? _serverFailure;
        private readonly object _gate = new();
        private readonly List<(string CaseId, string Body)> _requests = [];

        internal QwenGoldenFixture(string localAppData, string profilePath)
        {
            LocalAppData = localAppData;
            ProfilePath = profilePath;
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Endpoint = new Uri($"http://127.0.0.1:{port}/");
            _listener = new TcpListener(IPAddress.Loopback, port);
        }

        internal string LocalAppData { get; }
        internal string ProfilePath { get; }
        internal Uri Endpoint { get; }
        internal bool ForeignProcess { get; init; }
        internal bool PortOccupied { get; init; }
        internal bool RepairFirst { get; init; }
        internal bool ThinkingFirst { get; init; }
        internal int? FailAtRequest { get; init; }
        internal bool FailAfterVisibleChunk { get; init; }
        internal string Version { get; init; } = Qwen35OllamaVersion;
        internal TimeSpan FirstRequestDelay { get; init; }
        internal TimeSpan? SchedulerDeadline { get; init; }
        internal TimeSpan? ColdLoadBudget { get; init; }
        internal bool FailTimeoutSnapshot { get; init; }
        internal int TimeoutSnapshotCalls { get; private set; }
        internal DateTimeOffset? TimeoutSnapshotCompletedAt { get; private set; }
        internal Task<RuntimeSnapshotCapture> CaptureTimeoutSnapshotAsync()
        {
            TimeoutSnapshotCalls++;
            TimeoutSnapshotCompletedAt = DateTimeOffset.UtcNow;
            return Task.FromResult(new RuntimeSnapshotCapture(null,
                FailTimeoutSnapshot ? "SyntheticSnapshotFailure" : "SyntheticSnapshotUnavailable"));
        }
        internal FabricHardware Hardware => new(DateTimeOffset.UtcNow, 64L << 30,
            48L << 30, "Synthetic", 8, "Synthetic", 16L << 30, 12L << 30,
            null, null, null, 0, "", "", "", "", "", DateTimeOffset.UtcNow);
        internal bool Started { get; private set; }
        internal bool Stopped { get; private set; }
        internal (string CaseId, string Body)[] Requests
        {
            get { lock (_gate) return _requests.ToArray(); }
        }

        internal void CheckPreflight()
        {
            if (ForeignProcess) throw new InvalidOperationException("Synthetic foreign SystemCockpit process.");
            if (PortOccupied) throw new InvalidOperationException("Synthetic occupied port.");
            EnsureEndpointPortFree(Endpoint);
        }

        internal Uri Start(string root, FabricModel model, ImmutableArray<GoldenCase> cases)
        {
            if (cases.Length != 18) throw new InvalidDataException("Synthetic runtime expected 18 cases.");
            _root = root;
            _model = model;
            _listener.Start();
            File.WriteAllText(Path.Combine(root, AetherLocalAiStoreContract.RuntimeLeaseFileName),
                "synthetic-owned-runtime");
            Started = true;
            _server = ServeAsync(_stop.Token);
            return Endpoint;
        }

        internal void SetCurrentCase(GoldenCase goldenCase) => _currentCase = goldenCase;

        private async Task ServeAsync(CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    using var client = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                    await HandleAsync(client, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
            catch (SocketException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { _serverFailure = ex; _listener.Stop(); }
        }

        private async Task HandleAsync(TcpClient client, CancellationToken token)
        {
            await using var stream = client.GetStream();
            using var headers = new MemoryStream();
            var end = new byte[4];
            var one = new byte[1];
            while (!end.AsSpan().SequenceEqual("\r\n\r\n"u8))
            {
                if (headers.Length > 65536 || await stream.ReadAsync(one, token).ConfigureAwait(false) != 1)
                    throw new IOException("Synthetic HTTP headers are incomplete.");
                headers.WriteByte(one[0]);
                end[0] = end[1]; end[1] = end[2]; end[2] = end[3]; end[3] = one[0];
            }
            var lines = Encoding.ASCII.GetString(headers.ToArray()).Split("\r\n");
            var path = lines[0].Split(' ')[1];
            var contentLength = lines.Where(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                .Select(line => int.Parse(line["Content-Length:".Length..].Trim(), CultureInfo.InvariantCulture))
                .SingleOrDefault();
            var data = new byte[contentLength];
            await stream.ReadExactlyAsync(data, token).ConfigureAwait(false);
            var model = _model ?? throw new InvalidOperationException("Synthetic runtime has no model.");
            string response;
            var status = 200;
            if (path == "/api/version")
                response = JsonSerializer.Serialize(new { version = Version });
            else if (path == "/api/tags")
                response = JsonSerializer.Serialize(new { models = new[] { new { name = model.Id, digest = "sha256:" + model.Digest } } });
            else if (path == "/api/ps")
                response = """{"models":[]}""";
            else if (path == "/api/generate")
            {
                var goldenCase = _currentCase ?? throw new InvalidOperationException("Generate preceded case 1.");
                var body = Encoding.UTF8.GetString(data);
                int requestNumber;
                lock (_gate)
                {
                    _requests.Add((goldenCase.Id, body));
                    requestNumber = _requests.Count;
                }
                if (requestNumber == 1 && FirstRequestDelay > TimeSpan.Zero)
                    await Task.Delay(FirstRequestDelay, token).ConfigureAwait(false);
                if (requestNumber == FailAtRequest)
                {
                    var error = JsonSerializer.Serialize(new
                    {
                        error = "Post \"http://127.0.0.1:32100/tokenize\": dial tcp 127.0.0.1:32100: connectex: synthetic runner connection failed"
                    });
                    if (FailAfterVisibleChunk)
                        response = JsonSerializer.Serialize(new { model = model.Id, response = "partial", done = false }) +
                            "\n" + error + "\n";
                    else
                        response = error + "\n";
                }
                else
                {
                    var answer = CreateSyntheticGoldenAnswer(goldenCase);
                    if (ThinkingFirst && requestNumber == 1)
                        answer = answer with { Summary = "<think>synthetic-private-thinking</think>" };
                    response = JsonSerializer.Serialize(new
                    {
                        model = model.Id,
                        response = JsonSerializer.Serialize(answer, FabricJson.Options),
                        done = true,
                        done_reason = RepairFirst && requestNumber == 1 ? "length" : "stop",
                        prompt_eval_count = 100,
                        eval_count = 20,
                        eval_duration = 1000000000L
                    });
                }
            }
            else throw new InvalidDataException("Unexpected synthetic endpoint: " + path);
            var payload = Encoding.UTF8.GetBytes(response);
            var contentType = path == "/api/generate" && status == 200
                ? "application/x-ndjson" : "application/json";
            var header = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {(status == 200 ? "OK" : "Error")}\r\n" +
                $"Content-Type: {contentType}\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
            try
            {
                await stream.WriteAsync(header, token).ConfigureAwait(false);
                await stream.WriteAsync(payload, token).ConfigureAwait(false);
            }
            catch (IOException) when (ColdLoadBudget is not null && requestNumberIsTimedOut()) { }
            catch (IOException ex) when (path == "/api/ps" && Requests.Length > 0 &&
                ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionAborted or SocketError.ConnectionReset }) { }

            bool requestNumberIsTimedOut() => path == "/api/generate" && FirstRequestDelay > ColdLoadBudget;
        }

        internal async Task<bool> StopAsync(string root)
        {
            _stop.Cancel();
            _listener.Stop();
            if (_server is not null) await _server.ConfigureAwait(false);
            var lease = Path.Combine(root, AetherLocalAiStoreContract.RuntimeLeaseFileName);
            if (Started && File.Exists(lease)) File.Delete(lease);
            Stopped = true;
            _stop.Dispose();
            if (_serverFailure is not null)
                throw new InvalidOperationException("Synthetic runtime failed.", _serverFailure);
            return _root == root && !File.Exists(lease) &&
                !IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                    .Any(listener => listener.Port == Endpoint.Port);
        }
    }

    private static FabricFastAssistantAnswer CreateSyntheticGoldenAnswer(GoldenCase goldenCase)
    {
        var source = AetherContextManager.VisibleEvidence([goldenCase.Evidence[0].TargetId], goldenCase.Evidence);
        source = AetherContextManager.WithCanonicalWindowsIdentity(source);
        source = AetherContextManager.WithCanonicalStorageSummaries(source);
        var visible = AetherContextManager.FocusFastAssistantScope(goldenCase.Question,
            AetherContextManager.FastAssistantEvidenceScope(source), source);
        var allowed = AetherAnswerValidator.AllowedEvidenceIds(visible, DateTimeOffset.UtcNow).ToHashSet();
        var facts = AetherContextManager.BuildQualifiedFacts(goldenCase.Question, visible, DateTimeOffset.UtcNow)
            .Where(item => item.Relevance == "Mandatory" && item.Category != "Windows").ToArray();
        var needed = new List<Guid>();
        foreach (var fact in facts)
        {
            var id = fact.EvidenceIds.FirstOrDefault(allowed.Contains);
            if (id != Guid.Empty && !needed.Contains(id)) needed.Add(id);
        }
        var eventEvidence = visible.FirstOrDefault(item =>
            item.Field == "windowsEventObservation" && item.Value is not null && allowed.Contains(item.Id));
        if (eventEvidence is not null && !needed.Contains(eventEvidence.Id)) needed.Insert(0, eventEvidence.Id);
        var measurement = goldenCase.Intent == AetherAgentRegistry.UserQuestionKind.Performance
            ? visible.FirstOrDefault(item => allowed.Contains(item.Id) &&
                item.Field is "cpuPercent" or "memoryAvailableBytes" or "memoryTotalBytes")
            : null;
        if (measurement is not null && !needed.Contains(measurement.Id)) needed.Add(measurement.Id);
        if (needed.Count == 0 && allowed.Count > 0) needed.Add(allowed.First());
        var findings = ImmutableArray.CreateBuilder<FabricFastFinding>();
        foreach (var group in needed.Chunk(3))
        {
            var claims = group.Select(id =>
            {
                var evidence = visible.Single(item => item.Id == id);
                if (measurement?.Id == id)
                {
                    var value = AetherAnswerValidator.EvidenceClaimValue(evidence, out var unit, out var type)
                        ?? throw new InvalidDataException("Synthetic measurement has no value.");
                    return new FabricFastAssistantClaim(type, evidence.Field, "value", "Equals", value, unit, [id]);
                }
                return new FabricFastAssistantClaim("Status", "evidence", "availability", "Equals",
                    evidence.Metadata.Availability.ToString(), "", [id]);
            }).ToImmutableArray();
            var text = "SIMULIERT: ";
            if (eventEvidence is not null && group.Contains(eventEvidence.Id))
            {
                var observation = AetherToolBroker.ValidateWindowsEventObservation(eventEvidence.Value!);
                text += observation.QueryStatus == "unavailable" ? "Ereignisse nicht verfügbar. " :
                    observation.MatchingEventCountLowerBound == 0 ? "Keine Ereignisse. " : "Ereignisse beobachten. ";
            }
            var categories = facts.Where(fact => fact.EvidenceIds.Any(group.Contains))
                .Select(fact => fact.Category).Distinct(StringComparer.Ordinal).ToArray();
            if (categories.Length > 0) text += string.Join(", ", categories) + " belegt. ";
            if (measurement is not null && group.Contains(measurement.Id))
            {
                var limitations = AetherContextManager.FastAssistantLimitations(goldenCase.Question, visible);
                text += "CPU-Momentaufnahme. Prozess und I/O nicht verfügbar. ";
                if (limitations.Any(item => item.Contains("CPU-Auslastung", StringComparison.OrdinalIgnoreCase)))
                    text += "CPU nicht verfügbar. ";
                if (limitations.Any(item => item.Contains("RAM-", StringComparison.OrdinalIgnoreCase)))
                    text += "RAM nicht verfügbar. ";
                if (limitations.Any(item => item.Contains("Systemvolume", StringComparison.OrdinalIgnoreCase)))
                    text += "Systemvolume nicht verfügbar. ";
            }
            findings.Add(new FabricFastFinding(text.Trim(), group.ToImmutableArray(), claims));
        }
        return new FabricFastAssistantAnswer(goldenCase.Intent == AetherAgentRegistry.UserQuestionKind.Anomalies
                ? "Ein auffälliger Punkt wird geprüft." : "Der aktuelle Systemstatus ist zusammengefasst.",
            findings.ToImmutable(), []);
    }

    public static async Task<int> RunQwenGoldenHarnessEndToEndAsync(bool runnerFailureOnly = false)
    {
        var assertions = 0;
        void Check(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new InvalidOperationException(message);
        }

        var temporaryRoot = Path.Combine(Path.GetTempPath(), "AetherQwenGoldenE2E-" +
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporaryRoot);
        try
        {
            var scenarioNumber = 0;
            async Task<(int Exit, QwenGoldenFixture Fixture, string Root, string Report)> RunScenario(
                string scenario, bool repair = false, int? failAt = null,
                bool foreign = false, bool occupied = false, bool timeout = false)
            {
                var testRoot = Path.Combine(temporaryRoot, (++scenarioNumber).ToString(CultureInfo.InvariantCulture));
                var local = Path.Combine(testRoot, "local");
                var acceptanceRoot = Path.Combine(local, "AETHER", "LocalAI.Acceptance");
                var storeRoot = Path.Combine(acceptanceRoot, "qualified-store");
                var store = Path.Combine(storeRoot, "models");
                var runId = "qwen-golden-test-" + scenarioNumber.ToString(CultureInfo.InvariantCulture);
                var root = Path.Combine(acceptanceRoot, runId);
                var profilePath = Path.Combine(testRoot, "profile.json");
                var baseline = Path.Combine(testRoot, "baseline.json");
                Directory.CreateDirectory(store);
                File.WriteAllText(Path.Combine(store, "fixture-blob"), "synthetic read-only data");
                var model = Qwen35SmallModel();
                var owner = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    schema = 1, modelStorePath = store,
                    models = new[] { new { modelId = model.Id, digest = model.Digest } }
                });
                File.WriteAllBytes(Path.Combine(storeRoot, AetherLocalAiStoreContract.OwnershipFileName), owner);
                var profile = new
                {
                    schema = 2, runId, runRoot = root, modelStorePath = store,
                    modelStoreAccess = "ReadOnly",
                    expectedStoreIdentity = "sha256:" + HashBytes(owner),
                    expectedStoreType = "AetherAcceptance",
                    expectedStoreCreatedAtUtc = new DateTimeOffset(Directory.GetCreationTimeUtc(storeRoot), TimeSpan.Zero),
                    expectedModelId = model.Id, expectedModelDigest = model.Digest,
                    expectedPackageBytes = Qwen35SmallPackageBytes,
                    expectedLayerDigests = Qwen35SmallLayers.Select(layer => layer.Digest)
                        .Append(Qwen35SmallConfigDigest).ToArray(),
                    storeVerificationStatus = "Verified", lastVerifiedAtUtc = DateTimeOffset.UtcNow,
                    ollamaHost = "127.0.0.1:11435"
                };
                object profileData = scenario switch
                {
                    "schema1" => new { schema = 1, storeRoot = root, ollamaHost = "127.0.0.1:11435" },
                    "wrong-store" => profile with { expectedStoreIdentity = "sha256:" + new string('0', 64) },
                    _ => profile
                };
                File.WriteAllBytes(profilePath, JsonSerializer.SerializeToUtf8Bytes(profileData));
                File.WriteAllBytes(baseline, JsonSerializer.SerializeToUtf8Bytes(new
                {
                    modelId = "phi4-mini:3.8b",
                    variants = new[] { new { id = "D", caseCount = 18, promptStrategy = "Reduced",
                        directModelPasses = 0, repairPasses = 0, fallbacks = 17 } }
                }));
                var fixture = new QwenGoldenFixture(local, profilePath)
                {
                    Version = _qwenCandidate == Qwen4B ? "0.40.16" : Qwen35OllamaVersion,
                    RepairFirst = repair, FailAtRequest = failAt, ForeignProcess = foreign,
                    PortOccupied = occupied,
                    FailAfterVisibleChunk = scenario == "failure",
                    ThinkingFirst = scenario == "thinking",
                    FirstRequestDelay = scenario == "happy" ? TimeSpan.FromMilliseconds(1300) :
                        timeout ? TimeSpan.FromSeconds(1) : TimeSpan.Zero,
                    SchedulerDeadline = scenario == "happy" ? TimeSpan.FromSeconds(1) : null,
                    ColdLoadBudget = timeout ? TimeSpan.FromMilliseconds(150) : TimeSpan.FromSeconds(5),
                    FailTimeoutSnapshot = timeout
                };
                var report = Path.Combine(root, "report.json");
                var isolatedRuntime = _qwenCandidate == Qwen4B
                    ? Path.Combine(testRoot, "isolated-runtime", "ollama.exe") : null;
                var exit = await RunQwen35SmallTierBenchmarkAsync(report, baseline, fixture,
                    isolatedRuntime, fixture.Version).ConfigureAwait(false);
                return (exit, fixture, root, report);
            }

            void CheckRequests(QwenGoldenFixture fixture, int expected)
            {
                var requests = fixture.Requests;
                Check(requests.Length == expected, $"Expected {expected} generate requests; got {requests.Length}.");
                foreach (var request in requests)
                {
                    using var document = JsonDocument.Parse(request.Body);
                    var root = document.RootElement;
                    Check(root.EnumerateObject().Count(property => property.NameEquals("think")) == 1 &&
                        root.GetProperty("think").ValueKind == JsonValueKind.False &&
                        !root.GetProperty("options").TryGetProperty("think", out _),
                        $"Request for {request.CaseId} did not explicitly send top-level think=false.");
                }
            }

            if (!runnerFailureOnly)
            {
                var happy = await RunScenario("happy").ConfigureAwait(false);
                using (var report = JsonDocument.Parse(File.ReadAllBytes(happy.Report)))
                {
                    var data = report.RootElement;
                    var cases = data.GetProperty("cases").EnumerateArray().ToArray();
                    Check(happy.Exit == 0 && happy.Fixture.Started && happy.Fixture.Stopped &&
                        data.GetProperty("status").GetString() == "Completed" &&
                        data.GetProperty("runtimeCleanupVerified").GetBoolean() &&
                        data.GetProperty("storeUnchanged").GetBoolean() && cases.Length == 18,
                        "The actual benchmark entry did not complete and clean up the synthetic 18-case run: " +
                        data.GetRawText());
                    if (_qwenCandidate == Qwen4B)
                        Check(data.GetProperty("ollamaVersion").GetString() == "0.40.16" &&
                            data.GetProperty("expectedOllamaVersion").GetString() == "0.40.16" &&
                            data.GetProperty("selectedRuntimeExecutablePath").GetString() is { } selected &&
                            selected.Contains("isolated-runtime", StringComparison.Ordinal),
                            "The isolated 0.40.16 selection and reported version did not match.");
                    Check(cases.Select(item => item.GetProperty("caseId").GetString()).Distinct().Count() == 18 &&
                        cases.All(item => item.GetProperty("result").GetProperty("initialValidation").GetString() == "Accepted"),
                        "A synthetic case was duplicated or did not reach and pass the real validator.");
                    Check(cases[0].GetProperty("result").GetProperty("firstTokenSeconds").GetDouble() > 1 &&
                        !cases[0].GetProperty("result").GetProperty("modelResidentAfter").GetBoolean(),
                        "The first case did not cross the short scheduler deadline with negative /api/ps.");
                    var ids = cases.Select(item => item.GetProperty("caseId").GetString()).ToArray();
                    Check(happy.Fixture.Requests.Select(item => item.CaseId).SequenceEqual(ids),
                        "Generate requests do not start at case 1 or do not follow the case order.");
                    var sent = data.GetProperty("generateSendAttempts").EnumerateArray().ToArray();
                    Check(sent.Length == 18 && sent.All(item =>
                        item.GetProperty("stage").GetString() == "Initial" &&
                        !item.GetProperty("think").GetBoolean()),
                        "The report did not preserve the 18 non-thinking initial send attempts.");
                    Check(cases.All(item => item.GetProperty("caseStartedAt").ValueKind == JsonValueKind.String) &&
                        sent.All(item =>
                            item.GetProperty("responseHeadersAt").ValueKind == JsonValueKind.String &&
                            item.GetProperty("responseBodyOpenedAt").ValueKind == JsonValueKind.String &&
                            item.GetProperty("firstStreamChunkAt").ValueKind == JsonValueKind.String &&
                            item.GetProperty("firstVisibleResponseAt").ValueKind == JsonValueKind.String &&
                            item.GetProperty("finalChunkAt").ValueKind == JsonValueKind.String &&
                            item.GetProperty("streamCompletedAt").ValueKind == JsonValueKind.String &&
                            item.GetProperty("firstThinkingAt").ValueKind == JsonValueKind.Null) &&
                        data.GetProperty("inventoryVerifiedAt").ValueKind == JsonValueKind.String &&
                        data.GetProperty("cleanupStartedAt").ValueKind == JsonValueKind.String &&
                        data.GetProperty("cleanupCompletedAt").ValueKind == JsonValueKind.String,
                        "The benchmark did not persist observed timing milestones.");
                    Check(File.Exists(Path.Combine(happy.Root, Qwen35BenchmarkAttemptFileName)) &&
                        !File.Exists(Path.Combine(happy.Root, AetherLocalAiStoreContract.RuntimeLeaseFileName)),
                        "The marker or synthetic runtime lease did not obey RunRoot cleanup.");
                }
                CheckRequests(happy.Fixture, 18);

                var repaired = await RunScenario("repair", repair: true).ConfigureAwait(false);
                using (var report = JsonDocument.Parse(File.ReadAllBytes(repaired.Report)))
                {
                    var cases = report.RootElement.GetProperty("cases").EnumerateArray().ToArray();
                    Check(repaired.Exit == 0 && cases.Length == 18 &&
                        cases.Count(item => item.GetProperty("result").GetProperty("repairRequired").GetBoolean()) == 1 &&
                        cases[0].GetProperty("result").GetProperty("repairResult").GetString() == "Accepted",
                        "The synthetic repair did not complete exactly once through the real validator.");
                    var sent = report.RootElement.GetProperty("generateSendAttempts").EnumerateArray().ToArray();
                    Check(sent.Length == 19 && sent.Count(item =>
                        item.GetProperty("stage").GetString() == "Repair") == 1,
                        "The report did not preserve the single additional repair request.");
                    var requests = repaired.Fixture.Requests;
                    Check(requests[0].CaseId == requests[1].CaseId &&
                        requests.Skip(1).Select(item => item.CaseId).Distinct().Count() == 18,
                        "The repair was not the sole additional request for case 1.");
                }
                CheckRequests(repaired.Fixture, 19);

                foreach (var scenario in new[] { "schema1", "wrong-store", "foreign", "occupied" })
                {
                    var blocked = await RunScenario(scenario, foreign: scenario == "foreign",
                        occupied: scenario == "occupied").ConfigureAwait(false);
                    Check(blocked.Exit == 1 && !blocked.Fixture.Started &&
                        blocked.Fixture.Requests.Length == 0 && !Directory.Exists(blocked.Root),
                        $"Preflight scenario {scenario} started a runtime or created RunRoot.");
                }

                var timeoutResult = await RunScenario("timeout", timeout: true).ConfigureAwait(false);
                using (var report = JsonDocument.Parse(File.ReadAllBytes(timeoutResult.Report)))
                {
                    Check(timeoutResult.Exit == 1 &&
                        report.RootElement.GetProperty("status").GetString() == "BenchmarkTechnicallyBlocked" &&
                        report.RootElement.GetProperty("cases").GetArrayLength() == 0 &&
                        timeoutResult.Fixture.Stopped,
                        "Synthetic ColdLoad timeout was not reported and cleaned up.");
                    var sent = report.RootElement.GetProperty("generateSendAttempts")[0];
                    var deadlines = sent.GetProperty("providerDeadlines").EnumerateArray().ToArray();
                    Check(deadlines.Length == 2 &&
                        deadlines[0].GetProperty("phase").GetString() == "ColdLoad" &&
                        deadlines[0].GetProperty("cancelledAt").ValueKind == JsonValueKind.Null &&
                        deadlines[1].GetProperty("cancelledAt").ValueKind == JsonValueKind.String &&
                        deadlines[1].GetProperty("providerCancellationRequested").GetBoolean() &&
                        !deadlines[1].GetProperty("outerCancellationRequested").GetBoolean() &&
                        sent.GetProperty("responseHeadersAt").ValueKind == JsonValueKind.Null &&
                        sent.GetProperty("firstStreamChunkAt").ValueKind == JsonValueKind.Null,
                        "The report did not preserve the observed cold-load cancellation and absent response.");
                    var timeout = report.RootElement.GetProperty("timeout");
                    Check(timeout.GetProperty("timeoutPhase").GetString() == "ColdLoad" &&
                        timeout.GetProperty("cancellationSource").GetString() == "Provider" &&
                        timeout.GetProperty("timeoutBudgetMilliseconds").GetDouble() == 150 &&
                        timeout.GetProperty("timeoutAt").ValueKind == JsonValueKind.String &&
                        timeout.GetProperty("schedulerDeadlineAt").ValueKind == JsonValueKind.Null &&
                        timeout.GetProperty("httpClientDeadlineAt").ValueKind == JsonValueKind.Null &&
                        timeout.GetProperty("httpClientTimeout").GetString() == "Infinite" &&
                        !timeout.GetProperty("outerCancellationRequested").GetBoolean() &&
                        timeout.GetProperty("providerCancellationRequested").GetBoolean(),
                        "The report did not distinguish the provider timeout from disabled or infinite deadlines.");
                    Check(timeoutResult.Fixture.TimeoutSnapshotCalls == 1 &&
                        timeoutResult.Fixture.Requests.Length == 1 &&
                        report.RootElement.GetProperty("failureClass").GetString() == nameof(FabricRuntimeTimeoutException) &&
                        report.RootElement.GetProperty("snapshotFailure").GetString() == "SyntheticSnapshotFailure" &&
                        report.RootElement.GetProperty("runnerComparison").GetProperty("runnerState").GetString() ==
                            "RunnerStateInsufficientlyObserved" &&
                        report.RootElement.GetProperty("cleanupStartedAt").GetDateTimeOffset() >=
                            timeoutResult.Fixture.TimeoutSnapshotCompletedAt,
                        "A failed timeout snapshot concealed the timeout, retried the request, or occurred after cleanup.");
                }
            }

            var failed = await RunScenario("failure", failAt: 4).ConfigureAwait(false);
            using (var report = JsonDocument.Parse(File.ReadAllBytes(failed.Report)))
            {
                Check(failed.Exit == 1 &&
                    report.RootElement.GetProperty("status").GetString() == "FailedAfterCases" &&
                    report.RootElement.GetProperty("cases").GetArrayLength() == 3 &&
                    failed.Fixture.Stopped,
                    "Technical failure did not preserve the three completed cases.");
                var sendAttempts = report.RootElement.GetProperty("generateSendAttempts").EnumerateArray().ToArray();
                Check(sendAttempts.Length == 4 && sendAttempts[3].GetProperty("visibleCharacters").GetInt32() > 0 &&
                    sendAttempts[3].GetProperty("visibleResponseChunks").GetInt32() == 1 &&
                    sendAttempts[3].GetProperty("httpStatus").GetInt32() == 200 &&
                    report.RootElement.GetProperty("failureStage").GetString() == "Initial" &&
                    report.RootElement.GetProperty("failureObservedAt").ValueKind == JsonValueKind.String &&
                    !sendAttempts[3].GetProperty("completionObserved").GetBoolean() &&
                    report.RootElement.GetProperty("failureClass").GetString() == "ProviderServerError",
                    "A runner error after a visible chunk was retried or lost its stream diagnostics.");
            }
            CheckRequests(failed.Fixture, 4);

            var tokenizer = await RunScenario("tokenizer", failAt: 1).ConfigureAwait(false);
            using (var report = JsonDocument.Parse(File.ReadAllBytes(tokenizer.Report)))
            {
                var data = report.RootElement;
                var attempts = data.GetProperty("generateSendAttempts").EnumerateArray().ToArray();
                Check(tokenizer.Exit == 1 && data.GetProperty("status").GetString() == "BenchmarkTechnicallyBlocked" &&
                    data.GetProperty("failureClass").GetString() == "ProviderServerError" &&
                    data.GetProperty("failure").GetString()!.Contains("OllamaRunnerClientFailure", StringComparison.Ordinal) &&
                    attempts.Length == 1 && attempts[0].GetProperty("visibleCharacters").GetInt32() == 0 &&
                    attempts[0].GetProperty("visibleResponseChunks").GetInt32() == 0,
                    "Tokenizer connection failure was not classified without a retry.");
            }
            CheckRequests(tokenizer.Fixture, 1);

            if (!runnerFailureOnly)
            {
                var thinking = await RunScenario("thinking").ConfigureAwait(false);
                var thinkingReport = File.ReadAllText(thinking.Report);
                using (var report = JsonDocument.Parse(thinkingReport))
                    Check(thinking.Exit == 1 &&
                        report.RootElement.GetProperty("status").GetString() == "BenchmarkTechnicallyBlocked" &&
                        !thinkingReport.Contains("synthetic-private-thinking", StringComparison.Ordinal),
                        "Thinking content was accepted or persisted in the benchmark report.");
            }
        }
        finally
        {
            if (Directory.Exists(temporaryRoot)) Directory.Delete(temporaryRoot, recursive: true);
        }
        return assertions;
    }
}
