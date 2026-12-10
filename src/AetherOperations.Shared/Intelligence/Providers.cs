using System.Collections.Immutable;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AetherOperations.Platform;

namespace AetherOperations.Intelligence;

public sealed class AetherModelRegistry
{
    public const int CurrentCatalogVersion = 1;
    public const int MaximumModels = 16;
    public Guid DiagnosticId { get; } = Guid.NewGuid();
    public static ImmutableArray<FabricModelCandidate> Candidates { get; } =
    [
        new("phi-4-mini", "Phi-4 Mini", "Phi", "Deutsch, Interaktion, Zusammenfassung, RAG",
            "Nicht installiert; konkrete Variante, Revision, Lizenz und Hash bewusst freigeben."),
        new("phi-4", "Phi-4", "Phi", "Lokale Analyse, Berichte, Planprüfung",
            "Nicht installiert; konkrete Variante, Revision, Lizenz und Hash bewusst freigeben."),
        new("nemotron-3-nano:4b", "Nemotron 3 Nano 4B", "Nemotron", "Für den aktuellen AETHER-Katalog nach wiederkehrenden deutschen Schreibfehlern und unklarer Rückwegformulierung abgelehnt.",
            "Ollama-Tag und Q4_K_M-Manifest geprüft; keine automatische Auswahl."),
        new("nemotron-3-nano-30b-a3b", "Nemotron 3 Nano 30B-A3B", "Nemotron", "Agentische Planung und Korrelation; Deutsch separat prüfen",
            "Nicht installiert; konkrete Variante, Revision, Lizenz und Hash bewusst freigeben.")
    ];
    public static FabricModel Fallback { get; } = new("aether.deterministic", "1", "Deterministic", "Nicht anwendbar",
        "AETHER-Projektlizenz", new("https://github.com/oa7779/AetherCockpit"), PlatformJson.TextHash("aether.deterministic/v1"),
        ["de", "en"], 0, 0, 0, FabricTrust.BuiltIn, true, true, true, "Deterministisch; kein Sprachmodell");
    private readonly Dictionary<string, (FabricModel Model, IAetherInferenceProvider Provider)> _models = [];
    private readonly HashSet<string> _automatic = new(StringComparer.Ordinal);
    public AetherModelRegistry() => _models.Add(Fallback.Id, (Fallback, new DeterministicInferenceProvider()));
    public ImmutableArray<(FabricModel Model, IAetherInferenceProvider Provider)> Entries
    { get { lock (_models) return _models.Values.ToImmutableArray(); } }
    public ImmutableArray<(FabricModel Model, IAetherInferenceProvider Provider)> AutomaticEntries
    {
        get { lock (_models) return _automatic.Select(id => _models[id]).ToImmutableArray(); }
    }
    public bool IsAutomatic(string id) { lock (_models) return _automatic.Contains(id); }
    public void ReplaceAutomaticProvider(string id, IAetherInferenceProvider expected, CompatibleInferenceProvider replacement)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(replacement);
        if (replacement.Info.Kind != FabricProviderKind.Ollama || !replacement.IsLoopback ||
            replacement.Info.Status != FabricStatus.Ready)
            throw new InvalidDataException("Der automatische Ersatzprovider muss ein betriebsbereiter lokaler Ollama-Provider sein.");
        lock (_models)
        {
            if (!_automatic.Contains(id) || !_models.TryGetValue(id, out var current) ||
                !ReferenceEquals(current.Provider, expected))
                throw new InvalidOperationException("Der automatische Modellprovider hat sich geändert oder ist nicht freigegeben.");
            if (current.Provider is not CompatibleInferenceProvider previous ||
                previous.Info.Id != replacement.Info.Id || previous.RuntimePolicy != replacement.RuntimePolicy)
                throw new InvalidDataException("Identität und Runtime-Richtlinie des automatischen Providers müssen unverändert bleiben.");
            _models[id] = (current.Model, replacement);
        }
    }
    public static void Validate(FabricModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (string.IsNullOrWhiteSpace(model.Id) || model.Id.Length > 256 || !model.Id.All(c => char.IsAsciiLetterOrDigit(c) || "._:/-".Contains(c)) ||
            string.IsNullOrWhiteSpace(model.Revision) ||
            model.Revision.Length > 160 || string.IsNullOrWhiteSpace(model.License) || model.License.Length > 512 ||
            model.Origin is null || model.Origin.Scheme != "https" || model.Origin.UserInfo.Length != 0 || model.Origin.Query.Length != 0 ||
            model.Digest is null || model.Digest.Length != 64 || !model.Digest.All(char.IsAsciiHexDigit) ||
            model.Languages.IsDefaultOrEmpty || model.Languages.Length > 32 || model.Languages.Any(l => l.Length is < 2 or > 12 || !l.All(c => char.IsAsciiLetter(c) || c == '-')) ||
            model.DeclaredContextTokens is < 0 or > 1048576 || model.RequiredRamBytes < 0 || model.RequiredVramBytes < 0 ||
            !Enum.IsDefined(model.Trust) || !model.LicenseAccepted ||
            model.Id != Fallback.Id && model.Trust != FabricTrust.OperatorApproved ||
            model.Trust is not (FabricTrust.BuiltIn or FabricTrust.OperatorApproved) ||
            model.AutomaticSelectionPriority is < 0 or > 1000 ||
            model.FallbackModelId is { } fallbackId &&
                (fallbackId == model.Id || fallbackId.Length > 256 ||
                 !fallbackId.All(c => char.IsAsciiLetterOrDigit(c) || "._:/-".Contains(c))) ||
            string.IsNullOrWhiteSpace(model.ExecutionProvider))
            throw new InvalidDataException("Modell benötigt belegte Identität, Digest, Sprachgrenzen und ausdrückliche Lizenz-/Vertrauensfreigabe.");
    }
    public void Register(FabricModel model, IAetherInferenceProvider provider)
    {
        Validate(model);
        if (model.Id == Fallback.Id || provider.Info.ApiVersion != 1 || provider.Info.Status != FabricStatus.Ready)
            throw new InvalidDataException("Provider nicht betriebsbereit oder reservierte Modellidentität.");
        if (model.LocalPath is { } path)
        {
            if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException("Absoluter Modellpfad erforderlich.");
            PlatformStore.CheckPath(path);
            using var stream = File.OpenRead(path);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
            if (!hash.Equals(model.Digest, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Modellhash stimmt nicht.");
        }
        lock (_models)
        {
            if (_models.Count >= MaximumModels || !_models.TryAdd(model.Id, (model, provider)))
                throw new InvalidOperationException("Modellregistry voll oder Identität bereits registriert.");
        }
    }
    public void RegisterFromCatalog(int catalogVersion, FabricModel model, IAetherInferenceProvider provider,
        bool hardwareQualified)
    {
        if (catalogVersion != CurrentCatalogVersion)
            throw new InvalidDataException("Modellkatalogversion wird von dieser AETHER-Version nicht unterstützt.");
        Validate(model);
        if (!hardwareQualified || !model.Offline || !model.StructuredOutput ||
            !model.Languages.Contains("de", StringComparer.Ordinal) || model.RequiredRamBytes <= 0 ||
            model.DeclaredContextTokens < 4096 || model.Trust != FabricTrust.OperatorApproved ||
            !model.LicenseAccepted || provider.Info.Kind != FabricProviderKind.Ollama ||
            provider.Info.Endpoint is not { } endpoint ||
            !System.Net.IPAddress.TryParse(endpoint.Host, out var address) || !System.Net.IPAddress.IsLoopback(address))
            throw new InvalidDataException("Modell erfüllt den AETHER-Katalogvertrag für lokale automatische Nutzung nicht.");
        Register(model, provider);
        lock (_models) _automatic.Add(model.Id);
    }
    public static ImmutableArray<FabricProviderInfo> Capabilities =>
        Enum.GetValues<FabricProviderKind>().Select(kind => new FabricProviderInfo(1, kind.ToString(), kind,
            kind == FabricProviderKind.Deterministic ? FabricStatus.Ready : FabricStatus.NotConfigured,
            kind == FabricProviderKind.Deterministic ? "Modellloser geprüfter Pfad" :
            kind is FabricProviderKind.Ollama or FabricProviderKind.OpenAiCompatible or FabricProviderKind.Nim
                ? "HTTP-Adapter vorhanden; Modell, Endpunkt und Vertrauen ausdrücklich konfigurieren"
                : "Vertragsgrenze; keine native Inferenz im erhöhten Cockpit geladen")).ToImmutableArray();
}

public sealed record AetherModelCatalogEntry(
    [property: JsonRequired] FabricModel Model,
    [property: JsonRequired] FabricProviderKind Provider,
    [property: JsonRequired] Uri Endpoint,
    [property: JsonRequired] string ModelStorePath,
    [property: JsonRequired] bool HardwareQualified);
public sealed record AetherModelCatalogDocument(
    [property: JsonRequired] int Schema,
    [property: JsonRequired] int CatalogVersion,
    [property: JsonRequired] ImmutableArray<AetherModelCatalogEntry> Models)
{
    public int KeepAliveSeconds { get; init; } = (int)AetherModelRuntimePolicy.Default.KeepAlive.TotalSeconds;
}

public static class AetherModelCatalog
{
    public const int SetupContractSchema = 1;
    public const int MaximumCatalogBytes = 65536;
    public const int MaximumModels = AetherModelRegistry.MaximumModels - 1;
    public const int MaximumKeepAliveSeconds = AetherModelRuntimePolicy.DefaultKeepAliveSeconds;
    public static string DefaultPath => AetherLocalAiStoreContract.CatalogPath;
    public static string ModelStorePath => AetherLocalAiStoreContract.ModelStorePath;

    public static AetherModelCatalogDocument Read(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new IOException("Der lokale AETHER-Modellkatalog darf nicht aus einem Netzwerkpfad geladen werden.");
        path = Path.GetFullPath(path);
        PlatformStore.CheckPath(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaximumCatalogBytes) throw new InvalidDataException("AETHER-Modellkatalog überschreitet das Größenlimit.");
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (buffer.Length + read > MaximumCatalogBytes)
                throw new InvalidDataException("AETHER-Modellkatalog überschreitet das Größenlimit.");
            buffer.Write(chunk, 0, read);
        }
        var json = new System.Text.UTF8Encoding(false, true).GetString(buffer.ToArray());
        var catalog = FabricJson.Parse<AetherModelCatalogDocument>(json);
        Validate(catalog);
        return catalog;
    }

    public static void Register(AetherModelCatalogDocument catalog, AetherModelRegistry registry,
        ICollection<CompatibleInferenceProvider> providers)
    {
        Validate(catalog);
        foreach (var entry in catalog.Models)
        {
            if (entry.Provider != FabricProviderKind.Ollama ||
                !string.Equals(Path.GetFullPath(entry.ModelStorePath), Path.GetFullPath(ModelStorePath),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidDataException("AETHER-Katalog verweist nicht auf den festgelegten lokalen Modellstore und Ollama-Provider.");
            var provider = new CompatibleInferenceProvider("aether.ollama.local", entry.Provider, entry.Endpoint,
                runtimePolicy: new(TimeSpan.FromSeconds(catalog.KeepAliveSeconds)));
            try
            {
                registry.RegisterFromCatalog(catalog.CatalogVersion, entry.Model, provider, entry.HardwareQualified);
                providers.Add(provider);
            }
            catch
            {
                provider.Dispose();
                throw;
            }
        }
    }

    public static void Validate(AetherModelCatalogDocument catalog)
    {
        if (catalog.Schema != SetupContractSchema || catalog.CatalogVersion != AetherModelRegistry.CurrentCatalogVersion ||
            catalog.KeepAliveSeconds is < 1 or > MaximumKeepAliveSeconds ||
            catalog.Models.IsDefault || catalog.Models.Length > MaximumModels ||
            catalog.Models.Any(entry => entry is null || entry.Model is null || entry.Endpoint is null ||
                string.IsNullOrWhiteSpace(entry.ModelStorePath)) ||
            catalog.Models.Select(entry => entry.Model.Id).Distinct(StringComparer.Ordinal).Count() != catalog.Models.Length)
            throw new InvalidDataException("AETHER-Modellkatalog oder Setup-Vertrag ist ungültig oder nicht kompatibel.");
        foreach (var entry in catalog.Models)
        {
            AetherModelRegistry.Validate(entry.Model);
            CompatibleInferenceProvider.ValidateEndpoint(entry.Endpoint, false);
            if (entry.Model.Id == AetherModelRegistry.Fallback.Id ||
                entry.Provider != FabricProviderKind.Ollama || !entry.HardwareQualified ||
                !string.Equals(Path.GetFullPath(entry.ModelStorePath), Path.GetFullPath(ModelStorePath),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
                !entry.Model.Offline || !entry.Model.StructuredOutput ||
                !entry.Model.Languages.Contains("de", StringComparer.Ordinal) || entry.Model.RequiredRamBytes <= 0 ||
                entry.Model.DeclaredContextTokens < 4096 || entry.Model.Trust != FabricTrust.OperatorApproved ||
                !entry.Model.LicenseAccepted || entry.Model.LocalPath is not null)
                throw new InvalidDataException("AETHER-Katalogeintrag ist nicht für den automatischen lokalen Betrieb qualifiziert.");
            PlatformStore.CheckPath(entry.ModelStorePath);
        }
    }
}

public sealed class DeterministicInferenceProvider : IAetherInferenceProvider
{
    public FabricProviderInfo Info { get; } = new(1, "aether.deterministic", FabricProviderKind.Deterministic,
        FabricStatus.Ready, "Kein Sprachmodell; feste lesende Aktionszuordnung");
    public Task<FabricResponse> InferAsync(FabricModel model, FabricRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var document = JsonDocument.Parse(request.Prompt);
        var targets = document.RootElement.GetProperty("targets").EnumerateArray().Select(e => e.GetGuid()).ToImmutableArray();
        var proposal = new FabricProposal(1, request.Task, AetherToolBroker.AllowedActionIds[0], targets,
            ImmutableDictionary<string, JsonElement>.Empty);
        return Task.FromResult(new FabricResponse(model.Id, JsonSerializer.Serialize(proposal, FabricJson.Options),
            null, null, null, null, null));
    }
}

public sealed record FabricModelInventory(bool Reachable, bool Found, string? ActualDigest, bool? Resident,
    long? ResidentModelBytes = null, long? ResidentModelVramBytes = null);

public enum OllamaStreamFailureKind
{
    ProviderServerError,
    MalformedStreamChunk,
    IncompleteStream,
    ModelIdentityMismatch,
    UnsupportedStreamChunk,
    ProviderParserFault
}

public enum OllamaProviderErrorKind
{
    UnknownProviderError,
    ModelUnavailable,
    ModelLoadFailed,
    ContextLimitExceeded,
    InvalidRequest,
    RuntimeResourceFailure,
    OllamaInternalServerError,
    ConnectionTerminated,
    RunnerConnectionRefused,
    RunnerConnectionReset,
    TokenizerTimeout,
    TokenizerProtocolError,
    OllamaRunnerClientFailure
}

public sealed record OllamaHttpResponseDiagnostic(
    string Method,
    string Path,
    int? StatusCode,
    string? ReasonPhrase,
    string? ContentType,
    long? ContentLength,
    bool BodyPresent,
    int CapturedBodyLength,
    bool BodyTruncated,
    string CapturedBodySha256,
    string[] PropertyNames,
    string? ErrorText,
    string? BodyReadFailure,
    OllamaProviderErrorKind FailureKind);

public sealed class OllamaHttpException : HttpRequestException
{
    public OllamaHttpResponseDiagnostic Diagnostic { get; }

    public OllamaHttpException(OllamaHttpResponseDiagnostic diagnostic, Exception? innerException = null)
        : base($"Ollama HTTP {(diagnostic.StatusCode?.ToString() ?? "transport")} " +
            $"({diagnostic.FailureKind}) at {diagnostic.Method} {diagnostic.Path}.",
            innerException, diagnostic.StatusCode is { } status ? (HttpStatusCode)status : null)
    {
        Diagnostic = diagnostic;
    }
}

public enum OllamaInventoryFailureKind
{
    UnexpectedInventoryContentType,
    UnexpectedInventoryHtmlResponse,
    UnsupportedInventoryContentType,
    UnsupportedInventoryContentEncoding,
    InventoryAccessDenied,
    InventoryEndpointNotFound,
    InventoryConflict,
    InventoryRateLimited,
    InventoryServerError,
    InventoryHttpError,
    InvalidInventoryResponse,
    InvalidInventoryContract,
    UnexpectedInventoryRedirect,
    MalformedInventoryResponse,
    InventoryResponseTooLarge,
    EmptyInventoryResponse,
    InventoryEndpointNotReady
}

public sealed record OllamaInventoryResponseDiagnostic(
    string Method,
    string RequestUri,
    int StatusCode,
    string? ReasonPhrase,
    string? ContentType,
    string[] ContentEncodings,
    string[] TransferEncodings,
    long? ContentLength,
    int BytesRead,
    int CharactersRead,
    string BodySha256,
    bool Utf8Valid,
    int? FirstNonWhitespaceCodePoint,
    bool JsonStartPlausible,
    bool BodyEmpty,
    bool BodyTruncated,
    bool JsonParseable,
    bool TopLevelObject,
    string[] PropertyNames,
    int RedirectCount,
    string? Location,
    string? ServerHeader);

public sealed class OllamaInventoryException : Exception
{
    public OllamaInventoryFailureKind FailureKind { get; }
    public OllamaInventoryResponseDiagnostic Diagnostic { get; }

    public OllamaInventoryException(OllamaInventoryFailureKind failureKind,
        OllamaInventoryResponseDiagnostic diagnostic, Exception? innerException = null)
        : base($"Ollama inventory response failed ({failureKind}) at " +
            $"{diagnostic.Method} {diagnostic.RequestUri}.", innerException)
    {
        FailureKind = failureKind;
        Diagnostic = diagnostic;
    }
}

internal sealed record OllamaInventoryBodyInspection(
    OllamaInventoryResponseDiagnostic Diagnostic,
    string Classification,
    int CharactersExamined);

internal enum OllamaDiagnosticFormatMode
{
    None,
    Json,
    AetherSchema
}

internal sealed record OllamaInferenceRequestDiagnostic(
    string Method,
    string Path,
    string ContentType,
    int BodyBytes,
    bool Streaming,
    string ModelId,
    string FormatMode,
    string? FormatSha256,
    int PromptCharacters,
    int PromptBytes,
    int SystemPromptCharacters,
    int ContextTokens,
    int MaximumOutputTokens,
    double Temperature,
    double? TopP,
    int? Seed,
    string KeepAlive,
    int? InputTokens)
{
    public bool? Think { get; init; }
}

public sealed record OllamaStreamChunkDiagnostic(
    int ChunkIndex,
    int ByteLength,
    int CharacterLength,
    string[] PropertyNames,
    bool PropertyNamesTruncated,
    string? DoneValue,
    bool ErrorPresent,
    int? ResponseLength,
    bool ModelPresent,
    bool JsonParseable,
    string Sha256);

public sealed class OllamaStreamException : Exception
{
    public OllamaStreamFailureKind FailureKind { get; }
    public OllamaProviderErrorKind? ProviderErrorKind { get; }
    public string? ProviderErrorMessage { get; }
    public OllamaStreamChunkDiagnostic? ChunkDiagnostic { get; }

    public OllamaStreamException(OllamaStreamFailureKind failureKind,
        OllamaStreamChunkDiagnostic? chunkDiagnostic, string? providerErrorMessage = null,
        OllamaProviderErrorKind? providerErrorKind = null, Exception? innerException = null)
        : base(CreateMessage(failureKind, providerErrorKind, providerErrorMessage), innerException)
    {
        FailureKind = failureKind;
        ProviderErrorKind = providerErrorKind;
        ProviderErrorMessage = providerErrorMessage;
        ChunkDiagnostic = chunkDiagnostic;
    }

    private static string CreateMessage(OllamaStreamFailureKind failureKind,
        OllamaProviderErrorKind? providerErrorKind, string? providerErrorMessage)
    {
        var message = failureKind.ToString();
        if (providerErrorKind is { } errorKind) message += $" ({errorKind})";
        return string.IsNullOrWhiteSpace(providerErrorMessage)
            ? message
            : $"{message}: {providerErrorMessage}";
    }
}

public sealed class CompatibleInferenceProvider : IAetherInferenceProvider, IDisposable
{
    private const int MaximumStreamBytes = 1024 * 1024;
    private const int MaximumOutputCharacters = 16384;
    private const int MaximumUnknownChunksWithoutProgress = 3;
    private const int MaximumDiagnosticProperties = 32;
    private const int MaximumProviderErrorCharacters = 512;
    private const int MaximumHttpErrorBodyBytes = 16 * 1024;
    private const int MaximumInventoryResponseBytes = 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly HashSet<string> OllamaChunkProperties = new(StringComparer.Ordinal)
    {
        "model", "created_at", "response", "thinking", "message", "done", "done_reason", "total_duration",
        "load_duration", "prompt_eval_count", "prompt_eval_duration", "eval_count",
        "eval_duration", "error"
    };
    private sealed record InventoryResponseCapture(
        OllamaInventoryResponseDiagnostic Diagnostic, byte[] Body, string Text, bool Utf8Valid);

    private readonly HttpClient _client;
    private readonly int? _samplingSeed;
    internal OllamaInferenceRequestDiagnostic? LastInferenceRequestDiagnostic { get; private set; }
    internal OllamaInventoryResponseDiagnostic? LastInventoryResponseDiagnostic { get; private set; }
    public FabricProviderInfo Info { get; }
    public AetherModelRuntimePolicy RuntimePolicy { get; }
    public int? SamplingSeed => _samplingSeed;
    public FabricModelInventory? LastInventory { get; private set; }
    public CompatibleInferenceProvider(string id, FabricProviderKind kind, Uri endpoint, bool explicitExternalConfiguration = false,
        AetherModelRuntimePolicy? runtimePolicy = null, int? samplingSeed = null)
    {
        ValidateEndpoint(endpoint, explicitExternalConfiguration);
        if (kind is not (FabricProviderKind.Ollama or FabricProviderKind.OpenAiCompatible or FabricProviderKind.Nim))
            throw new ArgumentException("Nicht unterstütztes HTTP-Inferenzprotokoll.");
        if (samplingSeed is < 0)
            throw new ArgumentOutOfRangeException(nameof(samplingSeed));
        _samplingSeed = samplingSeed;
        RuntimePolicy = runtimePolicy ?? AetherModelRuntimePolicy.Default;
        _client = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
        { Timeout = Timeout.InfiniteTimeSpan };
        Info = new(1, id, kind, FabricStatus.Ready, "Konfiguriert; Modellgesundheit erst nach expliziter Prüfung", endpoint);
    }
    public static void ValidateEndpoint(Uri endpoint, bool external)
    {
        if (!endpoint.IsAbsoluteUri || endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 ||
            endpoint.Fragment.Length != 0 || endpoint.AbsolutePath != "/" ||
            endpoint.Scheme is not ("http" or "https") ||
            (!IPAddress.TryParse(endpoint.Host, out var address) || !IPAddress.IsLoopback(address)) &&
                (!external || endpoint.Scheme != "https"))
            throw new ArgumentException("Explizite Loopback-IP oder ausdrücklich konfigurierter HTTPS-Endpunkt ohne Umleitung/Geheimnisse erforderlich.");
    }
    public bool IsLoopback => IPAddress.TryParse(Info.Endpoint!.Host, out var address) && IPAddress.IsLoopback(address);
    public async Task<string> ReadOllamaVersionAsync(CancellationToken token)
    {
        if (Info.Kind != FabricProviderKind.Ollama)
            throw new InvalidOperationException("Die Ollama-Versionsprüfung ist nur für Ollama verfügbar.");
        using var document = await SendInventoryJsonAsync(
            new(HttpMethod.Get, new Uri(Info.Endpoint!, "api/version")), token).ConfigureAwait(false);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("version", out var version) ||
            version.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(version.GetString()))
            throw CreateInventoryException(OllamaInventoryFailureKind.InvalidInventoryContract,
                LastInventoryResponseDiagnostic);
        return version.GetString()!;
    }
    private async Task<JsonDocument> SendAsync(HttpRequestMessage message, CancellationToken token)
    {
        using (message)
        using (var response = await SendHttpAsync(message, token).ConfigureAwait(false))
        {
            if (!response.IsSuccessStatusCode)
            {
                if (Info.Kind == FabricProviderKind.Ollama)
                    throw await CreateOllamaHttpExceptionAsync(message, response, token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
            }
            if (response.Content.Headers.ContentLength > 1024 * 1024) throw new InvalidDataException("Providerantwort zu groß.");
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var bytes = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(bytes, token).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > 1024 * 1024) throw new InvalidDataException("Providerantwort überschreitet das Budget.");
                buffer.Write(bytes, 0, read);
            }
            return JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 32 });
        }
    }

    private async Task<JsonDocument> SendInventoryJsonAsync(HttpRequestMessage message,
        CancellationToken token)
    {
        var capture = await CaptureInventoryResponseAsync(message, token,
            MaximumInventoryResponseBytes).ConfigureAwait(false);
        var diagnostic = capture.Diagnostic;
        LastInventoryResponseDiagnostic = diagnostic;

        var statusFailure = ClassifyInventoryStatus(diagnostic, capture.Text);
        if (statusFailure is { } statusKind)
        {
            if (GetMediaType(diagnostic.ContentType) == "application/json" &&
                capture.Utf8Valid && !diagnostic.BodyTruncated &&
                TryReadJsonPropertyNames(capture.Body, out var errorPropertyNames))
            {
                diagnostic = diagnostic with
                {
                    JsonParseable = true,
                    TopLevelObject = true,
                    PropertyNames = errorPropertyNames
                };
                LastInventoryResponseDiagnostic = diagnostic;
            }
            throw new OllamaInventoryException(statusKind, diagnostic);
        }
        if (diagnostic.BodyEmpty)
            throw new OllamaInventoryException(OllamaInventoryFailureKind.EmptyInventoryResponse, diagnostic);
        if (diagnostic.BodyTruncated || diagnostic.ContentLength > MaximumInventoryResponseBytes)
            throw new OllamaInventoryException(OllamaInventoryFailureKind.InventoryResponseTooLarge, diagnostic);
        if (diagnostic.ContentEncodings.Length > 0)
            throw new OllamaInventoryException(OllamaInventoryFailureKind.UnsupportedInventoryContentEncoding, diagnostic);
        if (!capture.Utf8Valid)
            throw new OllamaInventoryException(OllamaInventoryFailureKind.MalformedInventoryResponse, diagnostic);

        var mediaType = GetMediaType(diagnostic.ContentType);
        if (mediaType == "text/html")
            throw new OllamaInventoryException(OllamaInventoryFailureKind.UnexpectedInventoryHtmlResponse, diagnostic);
        if (mediaType == "text/plain")
            throw new OllamaInventoryException(OllamaInventoryFailureKind.UnexpectedInventoryContentType, diagnostic);
        if (mediaType is not null && mediaType != "application/json")
            throw new OllamaInventoryException(OllamaInventoryFailureKind.UnsupportedInventoryContentType, diagnostic);
        if (mediaType is null && !diagnostic.JsonStartPlausible)
            throw new OllamaInventoryException(OllamaInventoryFailureKind.InvalidInventoryResponse, diagnostic);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(capture.Body, new JsonDocumentOptions { MaxDepth = 32 });
        }
        catch (JsonException ex)
        {
            var failureKind = diagnostic.JsonStartPlausible
                ? OllamaInventoryFailureKind.MalformedInventoryResponse
                : OllamaInventoryFailureKind.InvalidInventoryResponse;
            LastInventoryResponseDiagnostic = diagnostic with { JsonParseable = false };
            throw new OllamaInventoryException(failureKind, LastInventoryResponseDiagnostic, ex);
        }

        var root = document.RootElement;
        var isObject = root.ValueKind == JsonValueKind.Object;
        var propertyNames = isObject
            ? root.EnumerateObject().Take(MaximumDiagnosticProperties)
                .Select(property => property.Name.Length <= 64
                    ? property.Name : property.Name[..64]).ToArray()
            : [];
        diagnostic = diagnostic with
        {
            JsonParseable = true,
            TopLevelObject = isObject,
            PropertyNames = propertyNames
        };
        LastInventoryResponseDiagnostic = diagnostic;
        if (!isObject)
        {
            document.Dispose();
            throw new OllamaInventoryException(OllamaInventoryFailureKind.InvalidInventoryContract, diagnostic);
        }
        return document;
    }

    internal async Task<OllamaInventoryBodyInspection> InspectTagsResponseOnceAsync(
        CancellationToken token)
    {
        if (Info.Kind != FabricProviderKind.Ollama)
            throw new InvalidOperationException("Die Tags-Diagnose ist nur für Ollama verfügbar.");
        var capture = await CaptureInventoryResponseAsync(
            new(HttpMethod.Get, new Uri(Info.Endpoint!, "api/tags")), token, 256,
            allowOverflowSentinel: false).ConfigureAwait(false);
        LastInventoryResponseDiagnostic = capture.Diagnostic;
        return new(capture.Diagnostic, ClassifyInventoryBodyPreview(capture),
            Math.Min(256, capture.Text.Length));
    }

    private async Task<InventoryResponseCapture> CaptureInventoryResponseAsync(
        HttpRequestMessage message, CancellationToken token, int maximumBytes,
        bool allowOverflowSentinel = true)
    {
        using (message)
        using (var response = await SendHttpAsync(message, token).ConfigureAwait(false))
        {
            using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var buffer = new MemoryStream(Math.Min(maximumBytes, 8192));
            var bytes = new byte[Math.Min(8192, maximumBytes)];
            var readLimit = maximumBytes + (allowOverflowSentinel ? 1 : 0);
            while (buffer.Length < readLimit)
            {
                var count = (int)Math.Min(bytes.Length, readLimit - buffer.Length);
                var read = await stream.ReadAsync(bytes.AsMemory(0, count), token).ConfigureAwait(false);
                if (read == 0) break;
                buffer.Write(bytes, 0, read);
            }

            var body = buffer.ToArray();
            var text = Encoding.UTF8.GetString(body);
            var utf8Valid = true;
            try { _ = StrictUtf8.GetString(body); }
            catch (DecoderFallbackException) { utf8Valid = false; }
            var firstCodePoint = FirstNonWhitespaceCodePoint(text);
            var truncated = body.Length > maximumBytes ||
                response.Content.Headers.ContentLength is { } contentLength && contentLength > body.Length ||
                !allowOverflowSentinel && body.Length == maximumBytes &&
                response.Content.Headers.ContentLength is null;

            var uri = response.RequestMessage?.RequestUri ?? message.RequestUri!;
            var diagnostic = new OllamaInventoryResponseDiagnostic(
                message.Method.Method,
                uri.GetLeftPart(UriPartial.Path),
                (int)response.StatusCode,
                response.ReasonPhrase is { } reason ? SanitizeProviderError(reason) : null,
                LimitHeaderValue(response.Content.Headers.ContentType?.ToString(), 128),
                response.Content.Headers.ContentEncoding.Take(8)
                    .Select(encoding => LimitHeaderValue(encoding, 64)!).ToArray(),
                response.Headers.TransferEncoding.Take(8)
                    .Select(encoding => LimitHeaderValue(encoding.ToString(), 64)!).ToArray(),
                response.Content.Headers.ContentLength,
                body.Length,
                text.Length,
                Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant(),
                utf8Valid,
                firstCodePoint,
                firstCodePoint is '{' or '[',
                body.Length == 0,
                truncated,
                false,
                false,
                [],
                (int)response.StatusCode is >= 300 and < 400 ? 1 : 0,
                SanitizeLocation(response.Headers.Location),
                LimitHeaderValue(response.Headers.Server?.ToString(), 128));
            return new(diagnostic, body, text, utf8Valid);
        }
    }

    private static OllamaInventoryFailureKind? ClassifyInventoryStatus(
        OllamaInventoryResponseDiagnostic diagnostic, string bodyText)
    {
        if (diagnostic.RedirectCount > 0)
            return OllamaInventoryFailureKind.UnexpectedInventoryRedirect;
        if (diagnostic.StatusCode is 401 or 403)
            return OllamaInventoryFailureKind.InventoryAccessDenied;
        if (diagnostic.StatusCode == 404)
            return OllamaInventoryFailureKind.InventoryEndpointNotFound;
        if (diagnostic.StatusCode == 409)
            return OllamaInventoryFailureKind.InventoryConflict;
        if (diagnostic.StatusCode == 429)
            return OllamaInventoryFailureKind.InventoryRateLimited;
        if (diagnostic.StatusCode == 503 &&
            Regex.IsMatch(bodyText[..Math.Min(bodyText.Length, 256)],
                "(?i)not ready|starting|initializ"))
            return OllamaInventoryFailureKind.InventoryEndpointNotReady;
        if (diagnostic.StatusCode >= 500)
            return OllamaInventoryFailureKind.InventoryServerError;
        if (diagnostic.StatusCode is < 200 or >= 300)
            return OllamaInventoryFailureKind.InventoryHttpError;
        return null;
    }

    private static string ClassifyInventoryBodyPreview(InventoryResponseCapture capture)
    {
        if (ClassifyInventoryStatus(capture.Diagnostic, capture.Text) is { } statusKind)
            return statusKind.ToString();
        if (capture.Diagnostic.BodyTruncated)
            return OllamaInventoryFailureKind.InventoryResponseTooLarge.ToString();
        if (capture.Diagnostic.BodyEmpty)
            return OllamaInventoryFailureKind.EmptyInventoryResponse.ToString();
        if (GetMediaType(capture.Diagnostic.ContentType) == "text/html")
            return OllamaInventoryFailureKind.UnexpectedInventoryHtmlResponse.ToString();
        if (GetMediaType(capture.Diagnostic.ContentType) == "text/plain")
            return OllamaInventoryFailureKind.UnexpectedInventoryContentType.ToString();
        if (GetMediaType(capture.Diagnostic.ContentType) is { } mediaType &&
            mediaType != "application/json")
            return OllamaInventoryFailureKind.UnsupportedInventoryContentType.ToString();
        if (!capture.Utf8Valid)
            return OllamaInventoryFailureKind.MalformedInventoryResponse.ToString();

        if (GetMediaType(capture.Diagnostic.ContentType) is "application/json" or null)
        {
            try
            {
                using var document = JsonDocument.Parse(capture.Body,
                    new JsonDocumentOptions { MaxDepth = 32 });
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("models", out var models) &&
                    models.ValueKind == JsonValueKind.Array)
                    return "ValidInventoryJsonOnSecondRead";
                return OllamaInventoryFailureKind.InvalidInventoryContract.ToString();
            }
            catch (JsonException)
            {
            }
        }

        var preview = capture.Text[..Math.Min(capture.Text.Length, 256)];
        if (Regex.IsMatch(preview, "(?i)<\\s*(html|!doctype)"))
            return "HtmlDocument";
        if (Regex.IsMatch(preview, "(?i)access denied|unauthorized|forbidden|permission denied"))
            return "AccessMessage";
        if (Regex.IsMatch(preview, "(?i)proxy|gateway|upstream|bad gateway"))
            return "ProxyOrGatewayMessage";
        if (Regex.IsMatch(preview, "(?i)^\\s*(error|failed)\\b"))
            return "OllamaErrorText";
        return "UnknownPlainText";
    }

    private static string? GetMediaType(string? contentType) =>
        contentType?.Split(';', 2)[0].Trim().ToLowerInvariant();

    private static string? LimitHeaderValue(string? value, int maximumLength) =>
        value is null || value.Length <= maximumLength ? value : value[..maximumLength];

    private static bool TryReadJsonPropertyNames(byte[] body, out string[] propertyNames)
    {
        propertyNames = [];
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 32 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            propertyNames = document.RootElement.EnumerateObject().Take(MaximumDiagnosticProperties)
                .Select(property => property.Name.Length <= 64
                    ? property.Name : property.Name[..64]).ToArray();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static int? FirstNonWhitespaceCodePoint(string text)
    {
        foreach (var rune in text.EnumerateRunes())
            if (!Rune.IsWhiteSpace(rune))
                return rune.Value;
        return null;
    }

    private static string? SanitizeLocation(Uri? location)
    {
        if (location is null) return null;
        if (!location.IsAbsoluteUri)
            return "<relative-location>";
        return $"{location.Scheme}://{location.Authority}" +
            (location.AbsolutePath == "/" ? "/" : "/<path>") +
            (location.Query.Length == 0 ? "" : "?<redacted>");
    }

    private static OllamaInventoryException CreateInventoryException(
        OllamaInventoryFailureKind failureKind, OllamaInventoryResponseDiagnostic? diagnostic) =>
        new(failureKind, diagnostic ??
            throw new InvalidOperationException("Inventoryfehler ohne HTTP-Diagnostik."));

    private async Task<HttpResponseMessage> SendHttpAsync(HttpRequestMessage message, CancellationToken token)
    {
        try
        {
            return await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (Info.Kind == FabricProviderKind.Ollama &&
            ex.StatusCode is null && IsConnectionTerminated(ex))
        {
            var uri = message.RequestUri!;
            var diagnostic = new OllamaHttpResponseDiagnostic(message.Method.Method,
                uri.AbsolutePath, null, null, null, null, false, 0, false,
                Convert.ToHexString(SHA256.HashData([])).ToLowerInvariant(), [],
                SanitizeProviderError(ex.Message), null, OllamaProviderErrorKind.ConnectionTerminated);
            throw new OllamaHttpException(diagnostic, ex);
        }
    }

    private static async Task<OllamaHttpException> CreateOllamaHttpExceptionAsync(
        HttpRequestMessage message, HttpResponseMessage response, CancellationToken token)
    {
        byte[] captured = [];
        var bodyTruncated = response.Content.Headers.ContentLength is > MaximumHttpErrorBodyBytes;
        string? bodyReadFailure = null;
        if (response.Content is not null)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token)
                    .ConfigureAwait(false);
                var buffer = new byte[MaximumHttpErrorBodyBytes + 1];
                var length = 0;
                while (length < buffer.Length)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(length, buffer.Length - length),
                        timeout.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    length += read;
                }
                bodyTruncated |= length > MaximumHttpErrorBodyBytes;
                captured = buffer.AsSpan(0, Math.Min(length, MaximumHttpErrorBodyBytes)).ToArray();
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                bodyReadFailure = "ReadTimeout";
                bodyTruncated = true;
            }
            catch (IOException ex)
            {
                bodyReadFailure = ex.GetType().Name;
                bodyTruncated = true;
            }
        }

        var propertyNames = Array.Empty<string>();
        string? errorText = null;
        if (captured.Length > 0 && !bodyTruncated)
        {
            try
            {
                using var document = JsonDocument.Parse(captured, new JsonDocumentOptions { MaxDepth = 8 });
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    propertyNames = document.RootElement.EnumerateObject().Take(16)
                        .Select(property => property.Name.Length <= 64
                            ? property.Name : property.Name[..64]).ToArray();
                    if (document.RootElement.TryGetProperty("error", out var error) &&
                        error.ValueKind == JsonValueKind.String)
                        errorText = SanitizeProviderError(error.GetString());
                }
            }
            catch (JsonException)
            {
            }
        }

        var requestUri = message.RequestUri!;
        var contentHeaders = response.Content?.Headers;
        var failureKind = ClassifyHttpError((int)response.StatusCode, errorText);
        var diagnostic = new OllamaHttpResponseDiagnostic(message.Method.Method,
            requestUri.AbsolutePath, (int)response.StatusCode,
            response.ReasonPhrase is { } reason ? SanitizeProviderError(reason) : null,
            contentHeaders?.ContentType?.ToString(),
            contentHeaders?.ContentLength, captured.Length > 0, captured.Length,
            bodyTruncated,
            Convert.ToHexString(SHA256.HashData(captured)).ToLowerInvariant(),
            propertyNames, errorText, bodyReadFailure, failureKind);
        return new OllamaHttpException(diagnostic);
    }

    private static OllamaProviderErrorKind ClassifyHttpError(int statusCode, string? errorText)
    {
        var classified = ClassifyProviderError(errorText);
        if (classified != OllamaProviderErrorKind.UnknownProviderError)
            return classified;
        if (statusCode is 400 or 422)
            return OllamaProviderErrorKind.InvalidRequest;
        if (statusCode >= 500)
            return OllamaProviderErrorKind.OllamaInternalServerError;
        return OllamaProviderErrorKind.UnknownProviderError;
    }

    private static OllamaProviderErrorKind ClassifyProviderError(string? errorText)
    {
        var error = errorText?.ToLowerInvariant() ?? "";
        if ((error.Contains("model", StringComparison.Ordinal) &&
                error.Contains("not found", StringComparison.Ordinal)) ||
            error.Contains("model does not exist", StringComparison.Ordinal) ||
            error.Contains("pull model", StringComparison.Ordinal))
            return OllamaProviderErrorKind.ModelUnavailable;
        if (ContainsAny(error, "context length", "context window", "too many tokens",
                "num_ctx", "exceeds the context"))
            return OllamaProviderErrorKind.ContextLimitExceeded;
        if (ContainsAny(error, "out of memory", "not enough memory", "insufficient memory",
                "system memory", "failed to allocate", "cuda", "vram", "runner process"))
            return OllamaProviderErrorKind.RuntimeResourceFailure;
        if (ContainsAny(error, "failed to load model", "error loading model", "model load failed",
                "loading model"))
            return OllamaProviderErrorKind.ModelLoadFailed;
        if (ContainsAny(error, "invalid request", "invalid format", "cannot unmarshal",
                "json: cannot", "schema"))
            return OllamaProviderErrorKind.InvalidRequest;
        var tokenizerError = error.Contains("/tokenize", StringComparison.Ordinal);
        if (tokenizerError && ContainsAny(error, "connection refused", "actively refused",
                "error 10061"))
            return OllamaProviderErrorKind.RunnerConnectionRefused;
        if (tokenizerError && ContainsAny(error, "connection reset", "connection aborted",
                "error 10054"))
            return OllamaProviderErrorKind.RunnerConnectionReset;
        if (tokenizerError && ContainsAny(error, "timeout", "timed out", "deadline exceeded"))
            return OllamaProviderErrorKind.TokenizerTimeout;
        if (tokenizerError && ContainsAny(error, "protocol", "unexpected response",
                "invalid response"))
            return OllamaProviderErrorKind.TokenizerProtocolError;
        if (tokenizerError && ContainsAny(error, "dial tcp", "connectex", "connection"))
            return OllamaProviderErrorKind.OllamaRunnerClientFailure;
        if (ContainsAny(error, "dial tcp", "connectex", "connection refused",
                "connection reset", "connection aborted"))
            return OllamaProviderErrorKind.ConnectionTerminated;
        return OllamaProviderErrorKind.UnknownProviderError;
    }

    private static bool ContainsAny(string text, params string[] fragments) =>
        fragments.Any(text.Contains);

    private static bool IsConnectionTerminated(HttpRequestException exception)
    {
        for (var current = exception.InnerException; current is not null; current = current.InnerException)
        {
            if (current is System.Net.Sockets.SocketException socket &&
                socket.SocketErrorCode is System.Net.Sockets.SocketError.ConnectionAborted or
                    System.Net.Sockets.SocketError.ConnectionReset or
                    System.Net.Sockets.SocketError.NetworkReset or
                    System.Net.Sockets.SocketError.Shutdown)
                return true;
            if (current is IOException) return true;
        }
        return false;
    }

    private static string? SanitizeProviderError(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var sanitized = Regex.Replace(value, @"(?i)\b[A-Z]:\\(?:[^\s\\]+\\)*[^\s\\]*", "<path>");
        sanitized = string.Concat(sanitized.Select(character =>
            char.IsControl(character) ? ' ' : character));
        return sanitized.Length <= MaximumProviderErrorCharacters
            ? sanitized : sanitized[..MaximumProviderErrorCharacters];
    }
    public async Task CheckModelAsync(FabricModel model, CancellationToken token)
    {
        try { await CheckModelCoreAsync(model, token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException or OverflowException or IndexOutOfRangeException)
        { throw new InvalidDataException("Providerinventar verletzt den erwarteten Metadatenvertrag.", ex); }
    }
    private async Task CheckModelCoreAsync(FabricModel model, CancellationToken token)
    {
        AetherModelRegistry.Validate(model);
        LastInventory = null;
        if (Info.Kind == FabricProviderKind.Ollama)
        {
            using var response = await SendInventoryJsonAsync(
                new(HttpMethod.Get, new Uri(Info.Endpoint!, "api/tags")), token).ConfigureAwait(false);
            if (!response.RootElement.TryGetProperty("models", out var models) ||
                models.ValueKind != JsonValueKind.Array)
                throw CreateInventoryException(OllamaInventoryFailureKind.InvalidInventoryContract,
                    LastInventoryResponseDiagnostic);

            var matches = new List<string>();
            foreach (var item in models.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    throw CreateInventoryException(OllamaInventoryFailureKind.InvalidInventoryContract,
                        LastInventoryResponseDiagnostic);
                var name = ReadInventoryString(item, "name") ?? ReadInventoryString(item, "model");
                var digest = ReadInventoryString(item, "digest");
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(digest))
                    throw CreateInventoryException(OllamaInventoryFailureKind.InvalidInventoryContract,
                        LastInventoryResponseDiagnostic);
                if (item.TryGetProperty("size", out var size) &&
                    size.ValueKind is not (JsonValueKind.Null or JsonValueKind.Number))
                    throw CreateInventoryException(OllamaInventoryFailureKind.InvalidInventoryContract,
                        LastInventoryResponseDiagnostic);
                if (item.TryGetProperty("details", out var details) &&
                    details.ValueKind is not (JsonValueKind.Null or JsonValueKind.Object))
                    throw CreateInventoryException(OllamaInventoryFailureKind.InvalidInventoryContract,
                        LastInventoryResponseDiagnostic);
                if (name == model.Id)
                    matches.Add(digest.Replace("sha256:", "", StringComparison.Ordinal));
            }

            var actualDigest = matches.Count == 1 ? matches[0] : null;
            LastInventory = new(true, matches.Count > 0, actualDigest, null);
            if (matches.Count == 0)
                throw new InvalidDataException("Modell auf diesem Ollama-Server nicht sichtbar; Modellstore und Serverkonfiguration prüfen.");
            if (matches.Count != 1 || !string.Equals(
                actualDigest, model.Digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Ollama-Modelldigest widerspricht dem freigegebenen Manifest; Integrität nicht bestätigt.");
        }
        else
        {
            using var response = await SendAsync(
                new(HttpMethod.Get, new Uri(Info.Endpoint!, "v1/models")), token).ConfigureAwait(false);
            if (!response.RootElement.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Array ||
                !data.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.Object &&
                    item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String &&
                    id.GetString() == model.Id))
                throw new InvalidDataException("Freigegebene Modell-ID wird vom Endpunkt nicht angeboten; kein Modellwechsel.");
        }
    }

    private static string? ReadInventoryString(JsonElement item, string propertyName) =>
        item.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    public async Task<FabricResponse> InferAsync(FabricModel model, FabricRequest request, CancellationToken token)
    {
        try { return await InferCoreAsync(model, request, token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException or OverflowException or IndexOutOfRangeException)
        { throw new InvalidDataException("Providerantwort verletzt den erwarteten Inferenzvertrag.", ex); }
    }

    internal async Task<FabricResponse> InferDiagnosticAsync(FabricModel model, FabricRequest request,
        string systemInstruction, OllamaDiagnosticFormatMode formatMode, CancellationToken token,
        bool inventoryAlreadyVerified = false, TimeSpan? coldLoadTimeout = null,
        Func<CancellationToken, Task<DateTimeOffset>>? waitForModelReady = null,
        TimeSpan? firstTokenTimeoutForTesting = null)
    {
        LastInferenceRequestDiagnostic = null;
        if (Info.Kind != FabricProviderKind.Ollama)
            throw new InvalidOperationException("Der diagnostische Inferenzpfad ist nur für Ollama freigegeben.");
        if (request.ModelId != model.Id)
            throw new InvalidDataException("Diagnoseanforderung und freigegebenes Modell stimmen nicht überein.");
        if (coldLoadTimeout is { } coldTimeout && coldTimeout <= TimeSpan.Zero ||
            (coldLoadTimeout is null) != (waitForModelReady is null))
            throw new ArgumentOutOfRangeException(nameof(coldLoadTimeout),
                "Ein Cold-Load-Budget benötigt einen Bereitschaftsbeobachter und muss positiv sein.");
        if (firstTokenTimeoutForTesting is { } testTimeout && testTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(firstTokenTimeoutForTesting));
        AetherSafetyClassifier.RequireNoSecrets(request.Prompt);
        AetherSafetyClassifier.RequireNoSecrets(systemInstruction);
        if (inventoryAlreadyVerified)
        {
            if (LastInventory is not { Reachable: true, Found: true } inventory ||
                !string.Equals(inventory.ActualDigest, model.Digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Der übersprungene Inventarschritt wurde für dieses Modell nicht bestätigt.");
        }
        else
        {
            await CheckModelAsync(model, token).ConfigureAwait(false);
        }
        return await InferOllamaStreamingAsync(model, request, token, systemInstruction, formatMode,
            coldLoadTimeout, waitForModelReady, firstTokenTimeoutForTesting)
            .ConfigureAwait(false);
    }

    private async Task<FabricResponse> InferCoreAsync(FabricModel model, FabricRequest request, CancellationToken token)
    {
        if (!IsLoopback && (!request.ExternalConsent || request.Classification != DataClassification.Normal || model.Offline))
            throw new UnauthorizedAccessException("Externe Übertragung nicht erlaubt; sensible Daten bleiben lokal.");
        AetherSafetyClassifier.RequireNoSecrets(request.Prompt);
        await CheckModelAsync(model, token).ConfigureAwait(false);
        if (Info.Kind == FabricProviderKind.Ollama)
            return await InferOllamaStreamingAsync(model, request, token).ConfigureAwait(false);
        object body = new
        {
            model = model.Id,
            stream = false,
            max_tokens = request.MaximumOutputTokens,
            messages = new[] { new { role = "system", content = AetherPromptRegistry.InstructionFor(request.Task, request.Prompt) },
                new { role = "user", content = request.Prompt } },
            response_format = new { type = "json_object" }
        };
        request.ObserveInferenceMilestone?.Invoke(FabricInferenceMilestone.RequestSent, DateTimeOffset.UtcNow);
        using var document = await SendAsync(new(HttpMethod.Post, new Uri(Info.Endpoint!,
            "v1/chat/completions"))
        { Content = JsonContent.Create(body) }, token).ConfigureAwait(false);
        var root = document.RootElement;
        if (Info.Kind == FabricProviderKind.Ollama)
        {
            if (root.GetProperty("model").GetString() != model.Id || !root.GetProperty("done").GetBoolean())
                throw new InvalidDataException("Provider meldet ein anderes Modell oder unvollständiges Ergebnis.");
            int? Count(string key) => root.TryGetProperty(key, out var value) ? value.GetInt32() : null;
            double? Seconds(string key) => root.TryGetProperty(key, out var value) ? value.GetDouble() / 1e9 : null;
            return new(model.Id, root.GetProperty("response").GetString() ?? throw new InvalidDataException("Modellantwort fehlt."),
                Count("prompt_eval_count"), Count("eval_count"), Seconds("eval_duration"), Seconds("load_duration"), null)
            {
                DoneReason = root.TryGetProperty("done_reason", out var reason) && reason.ValueKind != JsonValueKind.Null
                    ? reason.GetString() : null
            };
        }
        var usage = root.TryGetProperty("usage", out var u) ? u : default;
        if (root.GetProperty("model").GetString() != model.Id) throw new InvalidDataException("Provider hat die Modell-ID gewechselt.");
        var choices = root.GetProperty("choices");
        if (choices.GetArrayLength() != 1 || choices[0].GetProperty("finish_reason").GetString() != "stop")
            throw new InvalidDataException("Provider meldet keine einzelne vollständig abgeschlossene Antwort.");
        var result = new FabricResponse(model.Id, choices[0].GetProperty("message").GetProperty("content").GetString()
            ?? throw new InvalidDataException("Strukturierte Modellantwort fehlt."),
            usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty("prompt_tokens", out var input) ? input.GetInt32() : null,
            usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty("completion_tokens", out var output) ? output.GetInt32() : null,
            null, null, null);
        request.ObserveInferenceMilestone?.Invoke(FabricInferenceMilestone.Completed, DateTimeOffset.UtcNow);
        return result;
    }

    private async Task<FabricResponse> InferOllamaStreamingAsync(FabricModel model, FabricRequest request,
        CancellationToken token, string? systemInstructionOverride = null,
        OllamaDiagnosticFormatMode? diagnosticFormatMode = null, TimeSpan? coldLoadTimeout = null,
        Func<CancellationToken, Task<DateTimeOffset>>? waitForModelReady = null,
        TimeSpan? firstTokenTimeoutForTesting = null)
    {
        var options = new Dictionary<string, object>
        {
            ["num_ctx"] = request.ContextTokens,
            ["num_predict"] = request.MaximumOutputTokens,
            ["temperature"] = 0
        };
        if (_samplingSeed is { } seed)
            options["seed"] = seed;
        var format = diagnosticFormatMode switch
        {
            OllamaDiagnosticFormatMode.None => null,
            OllamaDiagnosticFormatMode.Json => "json",
            OllamaDiagnosticFormatMode.AetherSchema =>
                AetherPromptRegistry.OllamaFormatFor(request.Task, request.Prompt),
            null => AetherPromptRegistry.OllamaFormatFor(request.Task, request.Prompt),
            _ => throw new ArgumentOutOfRangeException(nameof(diagnosticFormatMode))
        };
        var systemInstruction = systemInstructionOverride ??
            AetherPromptRegistry.InstructionFor(request.Task, request.Prompt);
        var endpointPath = request.OllamaEndpoint switch
        {
            FabricOllamaEndpoint.Generate => "api/generate",
            FabricOllamaEndpoint.Chat => "api/chat",
            _ => throw new ArgumentOutOfRangeException(nameof(request.OllamaEndpoint))
        };
        var body = new Dictionary<string, object>
        {
            ["model"] = model.Id,
            ["stream"] = true
        };
        if (format is not null) body["format"] = format;
        if (request.OllamaEndpoint == FabricOllamaEndpoint.Generate)
        {
            body["prompt"] = request.Prompt;
            body["system"] = systemInstruction;
        }
        else
        {
            body["messages"] = new[]
            {
                new { role = "system", content = systemInstruction },
                new { role = "user", content = request.Prompt }
            };
        }
        if (request.Think is { } think)
            body["think"] = think;
        body["options"] = options;
        body["keep_alive"] = RuntimePolicy.OllamaKeepAliveValue;
        var webJsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var requestBytes = JsonSerializer.SerializeToUtf8Bytes(body, webJsonOptions);
        var formatBytes = format is null ? null : JsonSerializer.SerializeToUtf8Bytes(format, webJsonOptions);
        LastInferenceRequestDiagnostic = new("POST", "/" + endpointPath, "application/json; charset=utf-8",
            requestBytes.Length, true, model.Id, diagnosticFormatMode?.ToString() ?? "AetherSchema",
            formatBytes is null ? null : Convert.ToHexString(SHA256.HashData(formatBytes)).ToLowerInvariant(),
            request.Prompt.Length, Encoding.UTF8.GetByteCount(request.Prompt), systemInstruction.Length,
            request.ContextTokens, request.MaximumOutputTokens, 0, null, _samplingSeed,
            RuntimePolicy.OllamaKeepAliveValue, null)
        {
            Think = request.Think
        };
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(Info.Endpoint!, endpointPath))
        { Content = new ByteArrayContent(requestBytes) };
        message.Content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
        var requestSentAt = DateTimeOffset.UtcNow;
        var requestWatch = Stopwatch.StartNew();
        using var firstTokenTimeout = new CancellationTokenSource();
        var deadlineGate = new object();
        FabricDeadlineObservation? activeDeadline = null;
        var firstTokenDeadlineActive = true;
        long modelReadyUtcTicks = 0;
        CancellationTokenSource? generationTimeoutForObservation = null;
        void SetFirstTokenDeadline(string phase, TimeSpan budget, DateTimeOffset? readyAt = null)
        {
            lock (deadlineGate)
            {
                if (!firstTokenDeadlineActive || firstTokenTimeout.IsCancellationRequested)
                    return;
                var at = DateTimeOffset.UtcNow;
                activeDeadline = new("Provider", phase, budget.TotalMilliseconds, at,
                    at + budget, null, null, null);
                firstTokenTimeout.CancelAfter(budget);
                request.ObserveDeadline?.Invoke(activeDeadline);
                if (readyAt is { } ready)
                    Interlocked.Exchange(ref modelReadyUtcTicks, ready.UtcTicks);
            }
        }
        using var firstTokenLinked = CancellationTokenSource.CreateLinkedTokenSource(token, firstTokenTimeout.Token);
        using var firstTokenRegistration = firstTokenTimeout.Token.Register(() =>
        {
            lock (deadlineGate)
                if (firstTokenDeadlineActive && activeDeadline is not null)
                    request.ObserveDeadline?.Invoke(activeDeadline with
                    {
                        CancelledAt = DateTimeOffset.UtcNow,
                        OuterCancellationRequested = token.IsCancellationRequested,
                        ProviderCancellationRequested = true
                    });
        });
        using var outerRegistration = token.Register(() =>
            request.ObserveDeadline?.Invoke(new("Outer", "Cancellation", null, null, null,
                DateTimeOffset.UtcNow, true, firstTokenTimeout.IsCancellationRequested ||
                    generationTimeoutForObservation?.IsCancellationRequested == true)));
        var firstTokenBudget = firstTokenTimeoutForTesting ?? FabricRuntimeTimeouts.FirstToken;
        SetFirstTokenDeadline(coldLoadTimeout is null ? "FirstToken" : "ColdLoad",
            coldLoadTimeout ?? firstTokenBudget);
        Exception? modelReadyFailure = null;
        Task? modelReadyObserver = null;
        async Task ObserveModelReadyAsync()
        {
            try
            {
                var readyAt = await waitForModelReady!(firstTokenLinked.Token).ConfigureAwait(false);
                SetFirstTokenDeadline("FirstTokenAfterReady", firstTokenBudget, readyAt);
                request.ObserveInferenceMilestone?.Invoke(FabricInferenceMilestone.ModelReady, readyAt);
            }
            catch (OperationCanceledException) when (firstTokenLinked.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Volatile.Write(ref modelReadyFailure, ex);
            }
        }
        async Task<HttpResponseMessage> SendForFirstTokenAsync()
        {
            try
            {
                return await SendHttpAsync(message, firstTokenLinked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (firstTokenTimeout.IsCancellationRequested &&
                !token.IsCancellationRequested)
            {
                throw new FabricRuntimeTimeoutException(Interlocked.Read(ref modelReadyUtcTicks) == 0
                    ? "ColdLoad" : "FirstTokenAfterReady");
            }
        }
        try
        {
            request.ObserveInferenceMilestone?.Invoke(FabricInferenceMilestone.RequestSent, requestSentAt);
            if (waitForModelReady is not null)
                modelReadyObserver = ObserveModelReadyAsync();
            using var response = await SendForFirstTokenAsync().ConfigureAwait(false);
            request.ObserveProviderResponse?.Invoke(new((int)response.StatusCode,
                DateTimeOffset.UtcNow));
            if (!response.IsSuccessStatusCode)
                throw await CreateOllamaHttpExceptionAsync(message, response, token).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength > MaximumStreamBytes)
                throw new InvalidDataException("Providerantwort zu groß.");
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            request.ObserveInferenceMilestone?.Invoke(FabricInferenceMilestone.ResponseBodyOpened,
                DateTimeOffset.UtcNow);
            using var reader = new StreamReader(stream, StrictUtf8, true, 4096, leaveOpen: true);
            var output = new StringBuilder();
            var thinking = new StringBuilder();
            var responseFieldObserved = false;
            var thinkingFieldObserved = false;
            var responseChunkCount = 0;
            var thinkingChunkCount = 0;
            var responseBytes = 0;
            var thinkingBytes = 0;
            DateTimeOffset? firstResponseAt = null;
            DateTimeOffset? firstThinkingAt = null;
            DateTimeOffset? firstTokenAt = null;
            DateTimeOffset? lastTokenAt = null;
            double? firstTokenSeconds = null;
            JsonElement completed = default;
            var isComplete = false;
            long totalBytes = 0;
            var chunkIndex = 0;
            var consecutiveUnknownChunks = 0;
            OllamaStreamChunkDiagnostic? lastDiagnostic = null;
            using var generationTimeout = new CancellationTokenSource();
            generationTimeoutForObservation = generationTimeout;
            using var generationLinked = CancellationTokenSource.CreateLinkedTokenSource(token, generationTimeout.Token);
            FabricDeadlineObservation? generationDeadline = null;
            using var generationRegistration = generationTimeout.Token.Register(() =>
            {
                lock (deadlineGate)
                    if (generationDeadline is not null)
                        request.ObserveDeadline?.Invoke(generationDeadline with
                        {
                            CancelledAt = DateTimeOffset.UtcNow,
                            OuterCancellationRequested = token.IsCancellationRequested,
                            ProviderCancellationRequested = true
                        });
            });
            try
            {
                while (await reader.ReadLineAsync(firstTokenAt is null
                           ? firstTokenLinked.Token : generationLinked.Token).ConfigureAwait(false) is { } rawLine)
                {
                    totalBytes += StrictUtf8.GetByteCount(rawLine) + 2L;
                    if (totalBytes > MaximumStreamBytes)
                        throw new InvalidDataException("Providerantwort überschreitet das Größenlimit.");
                    if (string.IsNullOrWhiteSpace(rawLine)) continue;
                    chunkIndex++;
                    var line = rawLine.Length > 0 && rawLine[0] == '\uFEFF' ? rawLine[1..] : rawLine;
                    JsonDocument chunk;
                    try { chunk = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 32 }); }
                    catch (JsonException ex)
                    {
                        var malformed = CreateChunkDiagnostic(chunkIndex, rawLine, null, false,
                            request.OllamaEndpoint);
                        throw new OllamaStreamException(OllamaStreamFailureKind.MalformedStreamChunk,
                            malformed, innerException: ex);
                    }
                    using (chunk)
                    {
                        var root = chunk.RootElement;
                        if (root.ValueKind != JsonValueKind.Object)
                        {
                            lastDiagnostic = CreateChunkDiagnostic(chunkIndex, rawLine, root, true,
                                request.OllamaEndpoint);
                            throw new OllamaStreamException(OllamaStreamFailureKind.UnsupportedStreamChunk,
                                lastDiagnostic);
                        }

                        lastDiagnostic = CreateChunkDiagnostic(chunkIndex, rawLine, root, true,
                            request.OllamaEndpoint);
                        if (root.TryGetProperty("error", out var error))
                        {
                            if (error.ValueKind != JsonValueKind.String)
                                throw new OllamaStreamException(OllamaStreamFailureKind.MalformedStreamChunk,
                                    lastDiagnostic);
                            var errorText = error.GetString();
                            if (!string.IsNullOrWhiteSpace(errorText))
                                throw new OllamaStreamException(OllamaStreamFailureKind.ProviderServerError,
                                    lastDiagnostic, SanitizeProviderError(errorText),
                                    ClassifyProviderError(errorText));
                        }

                        string? chunkModelId = null;
                        if (root.TryGetProperty("model", out var modelProperty))
                        {
                            if (modelProperty.ValueKind != JsonValueKind.String)
                                throw new OllamaStreamException(OllamaStreamFailureKind.MalformedStreamChunk,
                                    lastDiagnostic);
                            chunkModelId = modelProperty.GetString();
                            if (!string.Equals(chunkModelId, model.Id, StringComparison.Ordinal))
                                throw new OllamaStreamException(OllamaStreamFailureKind.ModelIdentityMismatch,
                                    lastDiagnostic);
                        }
                        if (root.TryGetProperty("created_at", out var createdAt) &&
                            createdAt.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                            throw new OllamaStreamException(OllamaStreamFailureKind.MalformedStreamChunk,
                                lastDiagnostic);

                        string? content = null;
                        string? thinkingContent = null;
                        var responseObserved = false;
                        var thinkingObserved = false;
                        JsonElement contentContainer = root;
                        if (request.OllamaEndpoint == FabricOllamaEndpoint.Chat &&
                            root.TryGetProperty("message", out var chatMessage))
                        {
                            if (chatMessage.ValueKind == JsonValueKind.Object)
                                contentContainer = chatMessage;
                            else if (chatMessage.ValueKind != JsonValueKind.Null)
                                throw new OllamaStreamException(OllamaStreamFailureKind.MalformedStreamChunk,
                                    lastDiagnostic);
                        }

                        if (contentContainer.ValueKind == JsonValueKind.Object &&
                            contentContainer.TryGetProperty(
                                request.OllamaEndpoint == FabricOllamaEndpoint.Chat ? "content" : "response",
                                out var text))
                        {
                            responseObserved = true;
                            if (text.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                                throw new OllamaStreamException(OllamaStreamFailureKind.MalformedStreamChunk,
                                    lastDiagnostic);
                            content = text.ValueKind == JsonValueKind.String ? text.GetString() : null;
                        }
                        if (contentContainer.ValueKind == JsonValueKind.Object &&
                            contentContainer.TryGetProperty("thinking", out var thinkingText))
                        {
                            thinkingObserved = true;
                            if (thinkingText.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                                throw new OllamaStreamException(OllamaStreamFailureKind.MalformedStreamChunk,
                                    lastDiagnostic);
                            thinkingContent = thinkingText.ValueKind == JsonValueKind.String
                                ? thinkingText.GetString() : null;
                        }

                        var doneFieldObserved = root.TryGetProperty("done", out var done);
                        var doneValue = false;
                        if (doneFieldObserved)
                        {
                            if (done.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                                throw new OllamaStreamException(OllamaStreamFailureKind.MalformedStreamChunk,
                                    lastDiagnostic);
                            doneValue = done.GetBoolean();
                        }
                        if (root.TryGetProperty("done_reason", out var doneReason) &&
                            doneReason.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                            throw new OllamaStreamException(OllamaStreamFailureKind.MalformedStreamChunk,
                                lastDiagnostic);

                        var doneReasonValue = root.TryGetProperty("done_reason", out var reasonProperty) &&
                            reasonProperty.ValueKind == JsonValueKind.String
                                ? reasonProperty.GetString() : null;
                        request.ObserveStreamChunk?.Invoke(new(chunkIndex, chunkModelId,
                            content?.Length ?? 0, doneFieldObserved,
                            doneFieldObserved ? doneValue : null, doneReasonValue,
                            responseObserved, content is null ? 0 : StrictUtf8.GetByteCount(content),
                            thinkingObserved, thinkingContent?.Length ?? 0,
                            thinkingContent is null ? 0 : StrictUtf8.GetByteCount(thinkingContent)));

                        var hasKnownProperty = root.EnumerateObject()
                            .Any(property => property.Name != "model" &&
                                OllamaChunkProperties.Contains(property.Name));
                        if (!hasKnownProperty)
                        {
                            consecutiveUnknownChunks++;
                            if (consecutiveUnknownChunks >= MaximumUnknownChunksWithoutProgress)
                                throw new OllamaStreamException(OllamaStreamFailureKind.UnsupportedStreamChunk,
                                    lastDiagnostic);
                            continue;
                        }
                        consecutiveUnknownChunks = 0;

                        if (thinkingObserved)
                            thinkingFieldObserved = true;
                        if (thinkingContent is { Length: > 0 })
                        {
                            if (thinkingContent.Length > MaximumOutputCharacters - thinking.Length)
                                throw new InvalidDataException("Thinking-Metadaten überschreiten das Ausgabebudget.");
                            thinking.Append(thinkingContent);
                            thinkingBytes += StrictUtf8.GetByteCount(thinkingContent);
                            thinkingChunkCount++;
                            firstThinkingAt ??= DateTimeOffset.UtcNow;
                        }
                        if (responseObserved)
                            responseFieldObserved = true;
                        if (content is { Length: > 0 })
                        {
                            if (content.Length > MaximumOutputCharacters - output.Length)
                                throw new InvalidDataException("Providerantwort überschreitet das Ausgabebudget.");
                            var now = DateTimeOffset.UtcNow;
                            responseChunkCount++;
                            responseBytes += StrictUtf8.GetByteCount(content);
                            firstResponseAt ??= now;
                            firstTokenAt ??= now;
                            lastTokenAt = now;
                            if (firstTokenSeconds is null)
                            {
                                firstTokenSeconds = requestWatch.Elapsed.TotalSeconds;
                                lock (deadlineGate) firstTokenDeadlineActive = false;
                                lock (deadlineGate)
                                {
                                    var at = DateTimeOffset.UtcNow;
                                    generationDeadline = new("Provider", "Generation",
                                        FabricRuntimeTimeouts.Generation.TotalMilliseconds, at,
                                        at + FabricRuntimeTimeouts.Generation, null, null, null);
                                    generationTimeout.CancelAfter(FabricRuntimeTimeouts.Generation);
                                    request.ObserveDeadline?.Invoke(generationDeadline);
                                }
                                request.ObserveInferenceMilestone?.Invoke(
                                    FabricInferenceMilestone.FirstTokenReceived, now);
                            }
                            output.Append(content);
                        }
                        if (doneValue)
                        {
                            completed = root.Clone();
                            isComplete = true;
                        }
                    }
                    if (isComplete) break;
                }
            }
            catch (OperationCanceledException) when (generationTimeout.IsCancellationRequested && !token.IsCancellationRequested)
            { throw new FabricRuntimeTimeoutException("Generation"); }
            catch (OperationCanceledException) when (firstTokenTimeout.IsCancellationRequested && !token.IsCancellationRequested)
            {
                if (Volatile.Read(ref modelReadyFailure) is { } observerFailure)
                    throw new InvalidOperationException("Die Modellbereitschaft konnte nicht beobachtet werden.",
                        observerFailure);
                throw new FabricRuntimeTimeoutException(Interlocked.Read(ref modelReadyUtcTicks) == 0
                    ? "ColdLoad" : "FirstTokenAfterReady");
            }
            catch (DecoderFallbackException ex)
            {
                throw new OllamaStreamException(OllamaStreamFailureKind.MalformedStreamChunk,
                    lastDiagnostic, innerException: ex);
            }
            catch (OllamaStreamException)
            {
                throw;
            }
            catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or
                FormatException or OverflowException or IndexOutOfRangeException or JsonException)
            {
                throw new OllamaStreamException(OllamaStreamFailureKind.ProviderParserFault,
                    lastDiagnostic, innerException: ex);
            }
            if (!isComplete)
                throw new OllamaStreamException(OllamaStreamFailureKind.IncompleteStream, lastDiagnostic);
            if (modelReadyObserver is not null)
            {
                lock (deadlineGate) firstTokenDeadlineActive = false;
                firstTokenTimeout.Cancel();
                await modelReadyObserver.ConfigureAwait(false);
            }

            try
            {
                if (completed.TryGetProperty("model", out var finalModel) &&
                    (finalModel.ValueKind != JsonValueKind.String ||
                     !string.Equals(finalModel.GetString(), model.Id, StringComparison.Ordinal)))
                    throw new OllamaStreamException(OllamaStreamFailureKind.ModelIdentityMismatch,
                        lastDiagnostic);

                int? Count(string key) => TryReadOptionalCount(completed, key, lastDiagnostic);
                double? Seconds(string key) => TryReadOptionalSeconds(completed, key, lastDiagnostic);
                var inputTokens = Count("prompt_eval_count");
                var outputTokens = Count("eval_count");
                var generationSeconds = Seconds("eval_duration");
                var loadSeconds = Seconds("load_duration");
                var totalDuration = Seconds("total_duration");
                var promptEvaluationSeconds = Seconds("prompt_eval_duration");
                var doneReason = completed.TryGetProperty("done_reason", out var reason) &&
                    reason.ValueKind == JsonValueKind.String ? reason.GetString() : null;
                var responseText = output.ToString();
                var thinkingText = thinking.ToString();
                var streamMetadata = new FabricInferenceStreamMetadata(
                    responseFieldObserved,
                    responseChunkCount,
                    responseText.Length,
                    responseBytes,
                    responseText.Length == 0 ? null : Convert.ToHexString(
                        SHA256.HashData(StrictUtf8.GetBytes(responseText))).ToLowerInvariant(),
                    firstResponseAt,
                    thinkingFieldObserved,
                    thinkingChunkCount,
                    thinkingText.Length,
                    thinkingBytes,
                    thinkingText.Length == 0 ? null : Convert.ToHexString(
                        SHA256.HashData(StrictUtf8.GetBytes(thinkingText))).ToLowerInvariant(),
                    firstThinkingAt);

                if (lastTokenAt is { } lastToken)
                    request.ObserveInferenceMilestone?.Invoke(FabricInferenceMilestone.LastTokenReceived, lastToken);
                request.ObserveInferenceMilestone?.Invoke(FabricInferenceMilestone.Completed, DateTimeOffset.UtcNow);
                if (LastInferenceRequestDiagnostic is { } requestDiagnostic)
                    LastInferenceRequestDiagnostic = requestDiagnostic with { InputTokens = inputTokens };
                return new(model.Id, responseText, inputTokens, outputTokens,
                    generationSeconds, loadSeconds, firstTokenSeconds)
                {
                    DoneReason = doneReason,
                    PromptEvaluationSeconds = promptEvaluationSeconds,
                    TotalDurationSeconds = totalDuration,
                    StreamMetadata = streamMetadata,
                    ModelReadinessObservationFailureType = modelReadyFailure?.GetType().FullName
                };
            }
            catch (OllamaStreamException)
            {
                throw;
            }
            catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or
                FormatException or OverflowException or IndexOutOfRangeException or JsonException)
            {
                throw new OllamaStreamException(OllamaStreamFailureKind.ProviderParserFault,
                    lastDiagnostic, innerException: ex);
            }
        }
        finally
        {
            if (modelReadyObserver is not null)
            {
                if (!modelReadyObserver.IsCompleted)
                {
                    lock (deadlineGate) firstTokenDeadlineActive = false;
                    firstTokenTimeout.Cancel();
                }
                await modelReadyObserver.ConfigureAwait(false);
            }
        }
    }

    private static OllamaStreamChunkDiagnostic CreateChunkDiagnostic(int chunkIndex, string rawLine,
        JsonElement? root, bool jsonParseable, FabricOllamaEndpoint endpoint)
    {
        var bytes = StrictUtf8.GetBytes(rawLine);
        var properties = root is { ValueKind: JsonValueKind.Object } objectRoot
            ? objectRoot.EnumerateObject().Select(property => property.Name)
                .Order(StringComparer.Ordinal).ToArray()
            : [];
        var boundedProperties = properties.Take(MaximumDiagnosticProperties).ToArray();
        var doneValue = root is { ValueKind: JsonValueKind.Object } jsonRoot &&
            jsonRoot.TryGetProperty("done", out var done)
                ? done.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? done.GetBoolean().ToString()
                    : done.ValueKind.ToString()
                : null;
        var errorPresent = root is { ValueKind: JsonValueKind.Object } errorRoot &&
            errorRoot.TryGetProperty("error", out _);
        var responseContainer = root is { ValueKind: JsonValueKind.Object } responseRoot &&
            endpoint == FabricOllamaEndpoint.Chat &&
            responseRoot.TryGetProperty("message", out var chatMessage) &&
            chatMessage.ValueKind == JsonValueKind.Object
                ? chatMessage
                : root.GetValueOrDefault();
        var responseProperty = endpoint == FabricOllamaEndpoint.Chat ? "content" : "response";
        var responseLength = responseContainer.ValueKind == JsonValueKind.Object &&
            responseContainer.TryGetProperty(responseProperty, out var response) &&
            response.ValueKind == JsonValueKind.String
                ? response.GetString()?.Length
                : null;
        var modelPresent = root is { ValueKind: JsonValueKind.Object } modelRoot &&
            modelRoot.TryGetProperty("model", out _);
        return new(chunkIndex, bytes.Length, rawLine.Length, boundedProperties,
            properties.Length > boundedProperties.Length, doneValue, errorPresent,
            responseLength, modelPresent, jsonParseable,
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    private static int? TryReadOptionalCount(JsonElement element, string property,
        OllamaStreamChunkDiagnostic? diagnostic)
    {
        if (!element.TryGetProperty(property, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var count) || count < 0)
            throw new OllamaStreamException(OllamaStreamFailureKind.MalformedStreamChunk, diagnostic);
        return count;
    }

    private static double? TryReadOptionalSeconds(JsonElement element, string property,
        OllamaStreamChunkDiagnostic? diagnostic)
    {
        if (!element.TryGetProperty(property, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var nanoseconds) ||
            !double.IsFinite(nanoseconds) || nanoseconds < 0)
            throw new OllamaStreamException(OllamaStreamFailureKind.MalformedStreamChunk, diagnostic);
        return nanoseconds / 1e9;
    }

    public async Task UnloadAsync(FabricModel model, CancellationToken token)
    {
        try { await UnloadCoreAsync(model, token).ConfigureAwait(false); }
        catch (Exception ex) when (IsContractError(ex))
        { throw new InvalidDataException("Provider verletzt den Entladevertrag.", ex); }
    }
    private async Task UnloadCoreAsync(FabricModel model, CancellationToken token)
    {
        if (Info.Kind != FabricProviderKind.Ollama) throw new NotSupportedException("Dieser Endpunkt besitzt keinen qualifizierten Entladevertrag.");
        await CheckModelAsync(model, token).ConfigureAwait(false);
        using var document = await SendAsync(new(HttpMethod.Post, new Uri(Info.Endpoint!, "api/generate"))
        { Content = JsonContent.Create(new { model = model.Id, keep_alive = 0, stream = false }) }, token).ConfigureAwait(false);
        if (!document.RootElement.GetProperty("done").GetBoolean() ||
            document.RootElement.GetProperty("model").GetString() != model.Id)
            throw new InvalidDataException("Entladen nicht bestätigt.");
        if (await IsLoadedAsync(model, token).ConfigureAwait(false))
            throw new InvalidDataException("Modell laut Server weiterhin geladen; gemeinsam genutzten Zustand beachten.");
    }
    public async Task LoadAsync(FabricModel model, CancellationToken token,
        FabricRunDiagnostics? diagnostics = null)
    {
        using var phaseTimeout = new CancellationTokenSource(FabricRuntimeTimeouts.ModelLoad);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, phaseTimeout.Token);
        try { await LoadCoreAsync(model, linked.Token, diagnostics).ConfigureAwait(false); }
        catch (OperationCanceledException) when (phaseTimeout.IsCancellationRequested && !token.IsCancellationRequested)
        { throw new FabricRuntimeTimeoutException("ModelLoad"); }
        catch (Exception ex) when (IsContractError(ex))
        { throw new InvalidDataException("Provider verletzt den Ladevertrag.", ex); }
    }
    private async Task LoadCoreAsync(FabricModel model, CancellationToken token,
        FabricRunDiagnostics? diagnostics)
    {
        if (Info.Kind != FabricProviderKind.Ollama)
            throw new NotSupportedException("Dieser Endpunkt verwaltet das Laden selbst; kein separater qualifizierter Ladevertrag.");
        await CheckModelAsync(model, token).ConfigureAwait(false);
        var loadStartedAt = DateTimeOffset.UtcNow;
        var loadWatch = Stopwatch.StartNew();
        diagnostics?.Update(d =>
        {
            d.ModelLoadRequested = FabricPhaseTiming.At(loadStartedAt, "Sent");
            d.ModelResident = FabricPhaseTiming.At(loadStartedAt, "Checking");
        });
        try
        {
            using var document = await SendAsync(new(HttpMethod.Post, new Uri(Info.Endpoint!, "api/generate"))
            { Content = JsonContent.Create(new { model = model.Id, keep_alive = RuntimePolicy.OllamaKeepAliveValue, stream = false }) },
                token).ConfigureAwait(false);
            if (!document.RootElement.GetProperty("done").GetBoolean() ||
                document.RootElement.GetProperty("model").GetString() != model.Id)
                throw new InvalidDataException("Server bestätigt kein geladenes freigegebenes Modell.");
            var residentStartedAt = DateTimeOffset.UtcNow;
            var residentWatch = Stopwatch.StartNew();
            var resident = await IsLoadedAsync(model, token).ConfigureAwait(false);
            residentWatch.Stop();
            var residentCompletedAt = DateTimeOffset.UtcNow;
            diagnostics?.Update(d =>
            {
                d.ModelResident = FabricPhaseTiming.From(residentStartedAt, residentCompletedAt,
                    residentWatch.Elapsed.TotalMilliseconds, resident ? "Resident" : "NotResident");
            });
            if (!resident) throw new InvalidDataException("Server bestätigt kein geladenes freigegebenes Modell.");
            loadWatch.Stop();
            diagnostics?.Update(d => d.ModelLoadRequested = FabricPhaseTiming.From(loadStartedAt,
                DateTimeOffset.UtcNow, loadWatch.Elapsed.TotalMilliseconds, "Completed"));
        }
        catch (Exception ex)
        {
            loadWatch.Stop();
            var result = ex is OperationCanceledException ? "TimedOutOrCancelled" : "Failed";
            var endedAt = DateTimeOffset.UtcNow;
            diagnostics?.Update(d =>
            {
                d.ModelLoadRequested = FabricPhaseTiming.From(loadStartedAt, endedAt,
                    loadWatch.Elapsed.TotalMilliseconds, result);
                if (d.ModelResident.Result == "Checking")
                    d.ModelResident = FabricPhaseTiming.From(loadStartedAt, endedAt,
                        loadWatch.Elapsed.TotalMilliseconds, result);
            });
            throw;
        }
    }

    public async Task<bool> IsLoadedAsync(FabricModel model, CancellationToken token)
    {
        try { return await IsLoadedCoreAsync(model, token).ConfigureAwait(false); }
        catch (Exception ex) when (IsContractError(ex))
        { throw new InvalidDataException("Provider verletzt den Modellstatusvertrag.", ex); }
    }
    private async Task<bool> IsLoadedCoreAsync(FabricModel model, CancellationToken token)
    {
        if (Info.Kind != FabricProviderKind.Ollama)
            throw new NotSupportedException("Für diesen Endpunkt ist kein qualifizierter Resident-Modellstatus verfügbar.");
        using var document = await SendAsync(new(HttpMethod.Get, new Uri(Info.Endpoint!, "api/ps")), token).ConfigureAwait(false);
        var matches = document.RootElement.GetProperty("models").EnumerateArray().Where(item =>
            item.GetProperty("name").GetString() == model.Id &&
            item.GetProperty("digest").GetString()?.Replace("sha256:", "", StringComparison.Ordinal)
                .Equals(model.Digest, StringComparison.OrdinalIgnoreCase) == true).ToArray();
        if (matches.Length > 1)
            throw new InvalidDataException("Ollama meldet dieselbe Modelldigest mehrfach als resident.");
        long? ReadBytes(string name)
        {
            if (!matches.Any() || !matches[0].TryGetProperty(name, out var value)) return null;
            if (value.ValueKind == JsonValueKind.Null) return null;
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var bytes) || bytes < 0)
                throw new InvalidDataException($"Ollama-Residentmetadaten {name} sind ungültig.");
            return bytes;
        }
        var resident = matches.Length == 1;
        if (LastInventory is { } inventory)
            LastInventory = inventory with
            {
                Resident = resident,
                ResidentModelBytes = ReadBytes("size"),
                ResidentModelVramBytes = ReadBytes("size_vram")
            };
        return resident;
    }
    private static bool IsContractError(Exception ex) =>
        ex is KeyNotFoundException or InvalidOperationException or FormatException or OverflowException or IndexOutOfRangeException;
    public void Dispose() => _client.Dispose();
}

public sealed record AetherModelRuntimePolicy(TimeSpan KeepAlive)
{
    public const int DefaultKeepAliveSeconds = 5 * 60;
    public static AetherModelRuntimePolicy Default { get; } = new(TimeSpan.FromSeconds(DefaultKeepAliveSeconds));

    public string OllamaKeepAliveValue
    {
        get
        {
            if (KeepAlive < TimeSpan.Zero) throw new InvalidOperationException("Keep-Alive darf nicht negativ sein.");
            if (KeepAlive == TimeSpan.Zero) return "0";
            if (KeepAlive.TotalHours >= 1 && KeepAlive.TotalMinutes % 60 == 0)
                return $"{(long)KeepAlive.TotalHours}h";
            if (KeepAlive.TotalMinutes >= 1 && KeepAlive.TotalSeconds % 60 == 0)
                return $"{(long)KeepAlive.TotalMinutes}m";
            return $"{(long)KeepAlive.TotalSeconds}s";
        }
    }
}
