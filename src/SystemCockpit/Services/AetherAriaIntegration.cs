using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace SystemCockpit.Services;

internal sealed record AetherAriaOffer(
    int SchemaVersion, int ProtocolVersion, Guid PairId, string ProductId, string ComponentId,
    string WindowsUserSid, string MailboxWindowsPath, string AriaRoot, string InstallRoot,
    string ProgramManifestSha256, string ComponentManifestSha256, string PublicKey, long ExpiresAt, Guid Nonce);

internal sealed record AetherAriaProposal(
    int SchemaVersion, int ProtocolVersion, Guid PairId, string ProductId, string ComponentId,
    string Administrator, int CredentialRevision, string PublicKey, Guid Nonce, long ExpiresAt);

internal sealed record AetherAriaReceipt(Guid RequestId, Guid Nonce, long IssuedAt);
internal sealed record AetherAriaLocalState(
    string Phase, AetherAriaOffer Offer, string OfferBytes, string PrivateKey,
    string? ProposalBytes, string? Key, AetherAriaReceipt[] Receipts);

internal sealed class AetherAriaIntegration
{
    internal static AetherAriaIntegration Current { get; } = new();
    internal static string MailboxPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AetherCockpit", "AstIntegration", Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(AppContext.BaseDirectory)).ToUpperInvariant())))[..32]);
    private static readonly byte[] Entropy = Encoding.ASCII.GetBytes("AETHER-ARIA/local/v1");
    private readonly string _directoryPath;
    private readonly string _applicationRoot;
    private readonly Func<string?> _processPath;
    private readonly Action<string, object> _audit;
    private readonly Func<bool> _setupEnabled;
    private readonly Func<string, bool> _ariaExists;
    private AetherAriaLocalState? _state;
    private string? _lastError;
    private string? _lastRequestDigest;
    private DateTimeOffset? _lastExchangeAt;
    internal string Status { get; private set; } = "Standalone";
    internal string? Code { get; private set; }
    internal Guid? PairId => _state?.Offer.PairId;
    internal bool CanConfirm => _state?.Phase == "pending" && Code is not null;
    internal bool CanRevoke => _state?.Phase is "pending" or "confirmed" or "active";
    internal bool Integrated => _state?.Phase == "active" && _lastError is null &&
        _lastExchangeAt >= DateTimeOffset.UtcNow - TimeSpan.FromSeconds(AetherAriaProtocol.LifetimeSeconds);
    internal string? LastExchange { get; private set; }
    internal string? DiscoveredRoot { get; private set; }
    private string StatePath => Path.Combine(_directoryPath, "state.bin");

    private AetherAriaIntegration() : this(MailboxPath, AppContext.BaseDirectory,
        () => Environment.ProcessPath, ActionJournal.Append, SetupEnabled) { }

    internal AetherAriaIntegration(string directoryPath, string applicationRoot,
        Func<string?> processPath, Action<string, object> audit, Func<bool> setupEnabled,
        Func<string, bool>? ariaExists = null)
    {
        _directoryPath = Path.GetFullPath(directoryPath);
        _applicationRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(applicationRoot));
        _processPath = processPath;
        _audit = audit;
        _setupEnabled = setupEnabled;
        _ariaExists = ariaExists ?? (root => File.Exists(Path.Combine(root, "apps", "aria_enterprise", "app.py")));
    }

    internal AetherBusinessConnection Connection => new("aria",
        _lastError is not null ? AetherConnectorState.Error :
        _state?.Phase == "active" ? Integrated ? AetherConnectorState.Connected : AetherConnectorState.Connecting :
        _state?.Phase is "pending" or "confirmed" ? AetherConnectorState.AuthenticationRequired :
        AetherConnectorState.NotConfigured, Status, DateTimeOffset.UtcNow);

    internal static bool SetupEnabled()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "ast-mode.json");
        return File.Exists(path) && AetherAriaProtocol.Read<Mode>(ReadFile(path)).Enabled;
    }

    private sealed record Mode(bool Enabled);

    internal void Discover(string ariaRoot)
    {
        ariaRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ariaRoot));
        if (!ariaRoot.StartsWith(@"\\wsl.localhost\", StringComparison.OrdinalIgnoreCase) ||
            ariaRoot.Split('\\', StringSplitOptions.RemoveEmptyEntries).Length < 5 ||
            !_ariaExists(ariaRoot))
            throw new InvalidDataException("Die lokale ARIA-WSL-Installation auswaehlen, keine Netzwerkfreigabe.");
        DiscoveredRoot = ariaRoot;
        Status = "ARIA gefunden – noch nicht gekoppelt oder authentifiziert";
    }

    internal async Task BeginAsync(string ariaRoot)
    {
        if (CanRevoke) throw new InvalidOperationException("Bestehendes Pairing zuerst widerrufen.");
        Discover(ariaRoot);
        ariaRoot = DiscoveredRoot!;
        var root = _applicationRoot;
        if (!string.Equals(_processPath(), Path.Combine(root, "SystemCockpit.exe"),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Pairing nur aus dem qualifizierten AETHER-Produkt.");
        var componentPath = Path.Combine(root, "Aether", "component-manifest.json");
        var componentHash = Convert.ToHexStringLower(SHA256.HashData(ReadFile(componentPath, 262144)));
        if (componentHash != AetherIntegrityVerifier.TrustedManifestSha256)
            throw new InvalidDataException("AETHER-Komponentenmanifest ist nicht vertrauenswuerdig.");
        var manifestBytes = ReadFile(Path.Combine(root, "Aether", "program-files-manifest.json"), 8 * 1024 * 1024);
        var manifest = JsonSerializer.Deserialize<AetherProgramFileManifest>(
            AetherProgramStartupHealthProbe.NormalizeUtf8JsonBytes(manifestBytes), AetherAriaProtocol.JsonOptions)
            ?? throw new InvalidDataException("AETHER-Programmmanifest fehlt.");
        if (manifest.SchemaVersion != 1 || manifest.ProductId != AetherAriaProtocol.AetherProduct ||
            manifest.ComponentManifestSha256 != componentHash || manifest.Files is null)
            throw new InvalidDataException("AETHER-Programmmanifestbindung ist ungueltig.");
        foreach (var name in new[] { "SystemCockpit.exe", "SystemCockpit.dll" })
        {
            var entries = manifest.Files.Where(f => f.Path == name && f.Required).ToArray();
            await using var stream = File.OpenRead(Path.Combine(root, name));
            if (entries.Length != 1 || entries[0].Length != stream.Length ||
                !Convert.ToHexString(await SHA256.HashDataAsync(stream)).Equals(
                    entries[0].Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("AETHER-Programmdatei stimmt nicht mit dem Manifest ueberein.");
        }
        var sid = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("Windows-Benutzeridentitaet fehlt.");
        var security = new DirectorySecurity();
        security.SetOwner(sid);
        security.SetAccessRuleProtection(true, false);
        foreach (var principal in new[] { sid, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            security.AddAccessRule(new FileSystemAccessRule(principal, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
        RejectRedirect(_directoryPath, allowMissing: true);
        Directory.CreateDirectory(_directoryPath);
        RejectRedirect(_directoryPath);
        new DirectoryInfo(_directoryPath).SetAccessControl(security);
        using var guard = Lock();
        if (File.Exists(StatePath)) Load();
        if (CanRevoke) throw new InvalidOperationException("Bestehendes Pairing zuerst widerrufen.");
        using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var offer = new AetherAriaOffer(1, 1, Guid.NewGuid(), AetherAriaProtocol.AetherProduct,
            AetherAriaProtocol.AetherComponent, sid.Value, _directoryPath, ariaRoot, root,
            Convert.ToHexStringLower(SHA256.HashData(manifestBytes)), componentHash,
            Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()),
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 180, Guid.NewGuid());
        var bytes = JsonSerializer.SerializeToUtf8Bytes(offer, AetherAriaProtocol.JsonOptions);
        var state = new AetherAriaLocalState("pending", offer, Convert.ToBase64String(bytes),
            Convert.ToBase64String(key.ExportPkcs8PrivateKey()), null, null, []);
        _audit("AST.PairingRequested", new { offer.PairId, offer.Nonce });
        foreach (var name in new[] { "proposal.json", "confirmation.json", "activation.json",
                     "revocation.json", "request.json", "response.json" })
        {
            var path = Path.Combine(_directoryPath, name);
            if (File.Exists(path)) { RejectRedirect(path); File.Delete(path); }
        }
        Save(state);
        WriteFile(Path.Combine(_directoryPath, "offer.json"), bytes);
        Code = null;
        LastExchange = null;
        _lastExchangeAt = null;
        _lastRequestDigest = null;
        Status = "Pairing ausstehend";
    }

    internal void Confirm()
    {
        using var guard = Lock();
        Load();
        if (_state is not { Phase: "pending", Key: not null } state || Code is null ||
            state.Offer.ExpiresAt < DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new InvalidOperationException("Kein gueltiges Pairing zur Bestaetigung.");
        _audit("AST.WindowsConsent", new { state.Offer.PairId });
        Save(state with { Phase = "confirmed", PrivateKey = "" });
        WriteFile(Path.Combine(_directoryPath, "confirmation.json"), AetherAriaProtocol.Seal(
            AetherAriaProtocol.Create(state.Offer.PairId, "pair.confirm", new { code = Code }),
            Convert.FromBase64String(state.Key)));
        Status = "Windows bestaetigt; ARIA-Administrator muss bestaetigen";
    }

    internal void Revoke()
    {
        using var guard = Lock();
        Load();
        if (_state is null) throw new InvalidOperationException("Kein Pairing vorhanden.");
        var state = _state;
        Save(state with { Phase = "revoked", PrivateKey = "", Key = null, Receipts = [] });
        Status = "Widerrufen";
        Code = null;
        _audit("AST.Revoked", new { state.Offer.PairId, source = "Windows" });
        if (state.Key is not null)
            WriteFile(Path.Combine(_directoryPath, "revocation.json"), AetherAriaProtocol.Seal(
                AetherAriaProtocol.Create(state.Offer.PairId, "pair.revoke", new { }),
                Convert.FromBase64String(state.Key)));
    }

    internal void Poll(Func<string, object> snapshot)
    {
        try
        {
            if (!File.Exists(StatePath))
            {
                var previousPair = _state?.Offer.PairId;
                _state = null;
                Code = null;
                LastExchange = null;
                _lastExchangeAt = null;
                _lastRequestDigest = null;
                if (previousPair is not null)
                    _audit("AST.StateRemoved", new { pairId = previousPair });
                _lastError = null;
                Status = DiscoveredRoot is not null ? "ARIA gefunden – noch nicht gekoppelt oder authentifiziert" :
                    _setupEnabled() ? "AST-Modus aktiv, nicht gekoppelt" : "Standalone";
                return;
            }
            using var guard = Lock();
            Load();
            PollCore(snapshot);
            _lastError = null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            CryptographicException or JsonException or ArgumentException or FormatException or InvalidOperationException)
        {
            Status = "Eingeschraenkt / gestoert: " + ex.Message;
            if (_lastError != ex.Message)
            {
                Trace.TraceError("AETHER AST: {0}", ex);
                try { _audit("AST.Rejected", new { pairId = _state?.Offer.PairId, error = ex.GetType().Name }); }
                catch (Exception auditError) when (auditError is IOException or UnauthorizedAccessException)
                { Trace.TraceError("AETHER AST-Audit nicht verfuegbar: {0}", auditError); }
            }
            _lastError = ex.Message;
        }
    }

    private void PollCore(Func<string, object> snapshot)
    {
        var state = _state ?? throw new InvalidDataException("AST-Zustand fehlt.");
        if (state.Phase == "revoked") { Status = "Widerrufen"; return; }
        if (state.Phase is "pending" or "confirmed" &&
            state.Offer.ExpiresAt < DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new InvalidDataException("Pairing abgelaufen. Widerrufen und erneut ausdruecklich beginnen.");
        if (state.Phase == "pending" && state.Key is null)
        {
            var path = Path.Combine(_directoryPath, "proposal.json");
            if (!File.Exists(path)) { Status = "Pairing ausstehend; ARIA-Administrator anmelden"; return; }
            var proposalBytes = ReadFile(path);
            var proposal = AetherAriaProtocol.Read<AetherAriaProposal>(proposalBytes);
            if (proposal.SchemaVersion != 1 || proposal.ProtocolVersion != 1 ||
                proposal.PairId != state.Offer.PairId || proposal.ProductId != AetherAriaProtocol.AriaProduct ||
                proposal.ComponentId != AetherAriaProtocol.AriaComponent || proposal.Nonce == Guid.Empty ||
                proposal.ExpiresAt != state.Offer.ExpiresAt || proposal.CredentialRevision < 1 ||
                string.IsNullOrWhiteSpace(proposal.Administrator) || proposal.Administrator.Length > 128)
                throw new InvalidDataException("ARIA-Pairingvorschlag verletzt den Vertrag.");
            using var local = ECDiffieHellman.Create();
            local.ImportPkcs8PrivateKey(Convert.FromBase64String(state.PrivateKey), out _);
            var offerBytes = Convert.FromBase64String(state.OfferBytes);
            var key = AetherAriaProtocol.DeriveKey(local, Convert.FromBase64String(proposal.PublicKey),
                offerBytes, proposalBytes);
            Code = AetherAriaProtocol.ConsentCode(key, offerBytes, proposalBytes);
            state = state with { Key = Convert.ToBase64String(key), ProposalBytes = Convert.ToBase64String(proposalBytes) };
            Save(state);
        }
        if (state.Key is null) return;
        var shared = Convert.FromBase64String(state.Key);
        var revokePath = Path.Combine(_directoryPath, "revocation.json");
        if (File.Exists(revokePath))
        {
            var revocation = AetherAriaProtocol.Open(ReadFile(revokePath), shared, state.Offer.PairId, true,
                DateTimeOffset.UtcNow, durableRevocation: true);
            if (revocation.Action != "pair.revoke") throw new InvalidDataException("Ungueltiger Widerruf.");
            _audit("AST.Revoked", new { state.Offer.PairId, source = "ARIA" });
            Save(state with { Phase = "revoked", Key = null, PrivateKey = "", Receipts = [] });
            Status = "Widerrufen";
            Code = null;
            return;
        }
        if (state.Phase == "confirmed")
        {
            var activationPath = Path.Combine(_directoryPath, "activation.json");
            if (!File.Exists(activationPath)) return;
            var activation = AetherAriaProtocol.Open(ReadFile(activationPath), shared, state.Offer.PairId, true,
                DateTimeOffset.UtcNow);
            var data = activation.Data;
            var proposal = AetherAriaProtocol.Read<AetherAriaProposal>(
                Convert.FromBase64String(state.ProposalBytes ?? throw new InvalidDataException("Pairingtranskript fehlt.")));
            if (activation.Action != "pair.active" ||
                data.EnumerateObject().Count() != 2 ||
                !data.TryGetProperty("administrator", out var administrator) ||
                administrator.GetString() != proposal.Administrator ||
                !data.TryGetProperty("capabilities", out var capabilities) ||
                !capabilities.EnumerateArray().Select(c => c.GetString()).SequenceEqual(AetherAriaProtocol.Capabilities))
                throw new InvalidDataException("ARIA-Aktivierung verletzt die reine Lesegrenze.");
            _audit("AST.Authenticated", new { state.Offer.PairId });
            state = state with { Phase = "active" };
            Save(state);
        }
        Status = state.Phase == "active" ? Integrated ? "Integriert" : "Gekoppelt / authentifiziert" :
            state.Phase == "confirmed" ? "Windows bestaetigt; ARIA-Bestaetigung ausstehend" : "Pairing ausstehend";
        if (state.Phase != "active") return;
        var requestPath = Path.Combine(_directoryPath, "request.json");
        if (!File.Exists(requestPath)) return;
        var requestBytes = ReadFile(requestPath);
        var requestDigest = Convert.ToHexString(SHA256.HashData(requestBytes));
        if (requestDigest == _lastRequestDigest) return;
        var request = AetherAriaProtocol.Open(requestBytes, shared, state.Offer.PairId, true,
            DateTimeOffset.UtcNow);
        if (state.Receipts.Any(r => r.RequestId == request.RequestId || r.Nonce == request.Nonce))
            throw new InvalidDataException("AST-Replay abgelehnt.");
        if (!AetherAriaProtocol.Capabilities.Contains(request.Action, StringComparer.Ordinal) ||
            request.Data.EnumerateObject().Any())
            throw new InvalidDataException("Nur parameterlose typisierte Leseanfragen sind freigegeben.");
        if (Convert.ToHexStringLower(SHA256.HashData(ReadFile(
                Path.Combine(_applicationRoot, "Aether", "program-files-manifest.json"), 8 * 1024 * 1024))) !=
            state.Offer.ProgramManifestSha256 ||
            state.Offer.ComponentManifestSha256 != AetherIntegrityVerifier.TrustedManifestSha256)
            throw new InvalidDataException("Produktbindung geaendert. Neue ausdrueckliche Koppelung erforderlich.");
        var receipts = state.Receipts.Where(r => r.IssuedAt >= DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 125).ToList();
        if (receipts.Count >= 256) throw new InvalidDataException("AST-Replay-Speicher belegt.");
        receipts.Add(new(request.RequestId, request.Nonce, request.IssuedAt));
        Save(state with { Receipts = receipts.ToArray() });
        _audit("AST.Read", new { state.Offer.PairId, request.RequestId, request.CorrelationId, request.Action });
        var response = AetherAriaProtocol.Create(state.Offer.PairId, request.Action, snapshot(request.Action),
            request.RequestId, request.CorrelationId);
        WriteFile(Path.Combine(_directoryPath, "response.json"), AetherAriaProtocol.Seal(response, shared));
        _lastRequestDigest = requestDigest;
        Status = "Integriert";
        _lastExchangeAt = DateTimeOffset.UtcNow;
        LastExchange = DateTimeOffset.Now.ToString("g");
    }

    private FileStream Lock()
    {
        RejectRedirect(_directoryPath);
        var path = Path.Combine(_directoryPath, "state.lock");
        if (File.Exists(path)) RejectRedirect(path);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private void Load()
    {
        _state = null;
        Code = null;
        var clear = ProtectedData.Unprotect(ReadFile(StatePath, 131072), Entropy, DataProtectionScope.CurrentUser);
        try
        {
            var state = JsonSerializer.Deserialize<AetherAriaLocalState>(clear, AetherAriaProtocol.JsonOptions)
                ?? throw new InvalidDataException("Leerer AST-Zustand.");
            if (state.Phase is not ("pending" or "confirmed" or "active" or "revoked") ||
                state.Offer is null || state.Offer.PairId == Guid.Empty ||
                state.Offer.SchemaVersion != 1 || state.Offer.ProtocolVersion != 1 ||
                state.Offer.ProductId != AetherAriaProtocol.AetherProduct ||
                state.Offer.ComponentId != AetherAriaProtocol.AetherComponent ||
                state.Receipts is null || state.Receipts.Length > 256 ||
                !string.Equals(state.Offer.InstallRoot, _applicationRoot, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(state.Offer.MailboxWindowsPath, _directoryPath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(_processPath(), Path.Combine(_applicationRoot, "SystemCockpit.exe"), StringComparison.OrdinalIgnoreCase) ||
                state.Offer.WindowsUserSid != WindowsIdentity.GetCurrent().User?.Value ||
                state.Phase != "revoked" && (state.Key is null) != (state.ProposalBytes is null) ||
                state.Phase is "confirmed" or "active" && (state.Key is null || state.ProposalBytes is null) ||
                state.Phase == "revoked" && (state.Key is not null || state.PrivateKey != "") ||
                state.Phase == "pending" && string.IsNullOrEmpty(state.PrivateKey))
                throw new InvalidDataException("Ungueltiger AST-Zustand.");
            if (AetherAriaProtocol.Read<AetherAriaOffer>(Convert.FromBase64String(state.OfferBytes)) != state.Offer ||
                state.Key is not null && Convert.FromBase64String(state.Key).Length != 32 ||
                state.Receipts.Any(r => r is null || r.RequestId == Guid.Empty || r.Nonce == Guid.Empty))
                throw new InvalidDataException("AST-Identitaets- oder Replay-Zustand ist ungueltig.");
            if (state.Key is not null && state.ProposalBytes is not null)
                Code = AetherAriaProtocol.ConsentCode(Convert.FromBase64String(state.Key),
                    Convert.FromBase64String(state.OfferBytes), Convert.FromBase64String(state.ProposalBytes));
            _state = state;
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    private void Save(AetherAriaLocalState state)
    {
        var clear = JsonSerializer.SerializeToUtf8Bytes(state, AetherAriaProtocol.JsonOptions);
        try
        {
            WriteFile(StatePath, ProtectedData.Protect(clear, Entropy, DataProtectionScope.CurrentUser), 131072);
            _state = state;
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    private static void RejectRedirect(string path, bool allowMissing = false)
    {
        var chain = new Stack<string>();
        for (var item = new DirectoryInfo(path); item is not null; item = item.Parent)
            chain.Push(item.FullName);
        foreach (var component in chain)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(component); }
            catch (Exception ex) when (allowMissing && ex is FileNotFoundException or DirectoryNotFoundException)
            { break; }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Umgeleiteter AST-Pfad abgelehnt.");
        }
    }

    private static byte[] ReadFile(string path, int maximum = AetherAriaProtocol.MaximumBytes)
    {
        RejectRedirect(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length is <= 0 || stream.Length > maximum)
            throw new InvalidDataException("AST-Datei fehlt oder ist zu gross.");
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static void WriteFile(string path, byte[] bytes, int maximum = AetherAriaProtocol.MaximumBytes)
    {
        if (bytes.Length > maximum) throw new InvalidDataException("AST-Datei ist zu gross.");
        RejectRedirect(Path.GetDirectoryName(path)!);
        if (File.Exists(path)) RejectRedirect(path);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { stream.Write(bytes); stream.Flush(true); }
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
