using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SystemCockpit.Services;

internal sealed record AetherAriaEnvelope(string Body, string Mac);

internal sealed record AetherAriaMessage(
    int SchemaVersion, int ProtocolVersion, string ProductId, string ComponentId,
    string PeerProductId, string PeerComponentId, Guid PairId, Guid RequestId,
    Guid CorrelationId, Guid Nonce, long IssuedAt, string Action, JsonElement Data);

internal static class AetherAriaProtocol
{
    internal const string AetherProduct = "7B0C30A1-7DB4-45B7-A872-F94664465F40";
    internal const string AetherComponent = "aether-desktop";
    internal const string AriaProduct = "ARIA Vision A4";
    internal const string AriaComponent = "aria-enterprise";
    internal const int MaximumBytes = 32768;
    internal const int LifetimeSeconds = 120;
    internal static readonly string[] Capabilities =
        ["health.read", "system.read", "guardian.read", "intelligence.read", "capabilities.read"];
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false,
        MaxDepth = 12
    };

    internal static T Read<T>(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is 0 or > MaximumBytes)
            throw new InvalidDataException("AST-Nachricht fehlt oder ist zu gross.");
        using var document = JsonDocument.Parse(bytes.ToArray(), new() { MaxDepth = 12 });
        RejectDuplicates(document.RootElement);
        return JsonSerializer.Deserialize<T>(bytes, JsonOptions)
            ?? throw new InvalidDataException("Leere AST-Nachricht.");
    }

    private static void RejectDuplicates(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new InvalidDataException("Doppeltes AST-Vertragsfeld.");
                RejectDuplicates(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) RejectDuplicates(item);
    }

    internal static byte[] DeriveKey(ECDiffieHellman local, byte[] peerPublicKey,
        byte[] offer, byte[] proposal)
    {
        using var peer = ECDiffieHellman.Create();
        peer.ImportSubjectPublicKeyInfo(peerPublicKey, out var consumed);
        if (consumed != peerPublicKey.Length ||
            peer.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
            throw new InvalidDataException("AST-Peer-Schluessel verletzt den P-256-Vertrag.");
        var secret = local.DeriveRawSecretAgreement(peer.PublicKey);
        try
        {
            return HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32,
                TranscriptHash(offer, proposal), Encoding.ASCII.GetBytes("AETHER-ARIA/local/v1"));
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    internal static byte[] TranscriptHash(byte[] offer, byte[] proposal)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(offer);
        hash.AppendData(proposal);
        return hash.GetHashAndReset();
    }

    internal static string ConsentCode(byte[] key, byte[] offer, byte[] proposal) =>
        Convert.ToHexString(HMACSHA256.HashData(key.AsSpan(),
            [.. Encoding.ASCII.GetBytes("AETHER-ARIA/consent/v1\0"), .. TranscriptHash(offer, proposal)]))[..12];

    internal static byte[] Seal(AetherAriaMessage message, byte[] key)
    {
        if (key.Length != 32) throw new InvalidDataException("Ungueltiger AST-Pairing-Schluessel.");
        var body = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
        var mac = HMACSHA256.HashData(key.AsSpan(), [.. Encoding.ASCII.GetBytes("AETHER-ARIA/message/v1\0"), .. body]);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            new AetherAriaEnvelope(Convert.ToBase64String(body), Convert.ToBase64String(mac)), JsonOptions);
        if (bytes.Length > MaximumBytes) throw new InvalidDataException("AST-Antwort ist zu gross.");
        return bytes;
    }

    internal static AetherAriaMessage Open(byte[] bytes, byte[] key, Guid pairId, bool fromAria,
        DateTimeOffset now, bool durableRevocation = false)
    {
        if (key.Length != 32) throw new InvalidDataException("Ungueltiger AST-Pairing-Schluessel.");
        var envelope = Read<AetherAriaEnvelope>(bytes);
        var body = Convert.FromBase64String(envelope.Body);
        var supplied = Convert.FromBase64String(envelope.Mac);
        var expected = HMACSHA256.HashData(key.AsSpan(),
            [.. Encoding.ASCII.GetBytes("AETHER-ARIA/message/v1\0"), .. body]);
        if (!CryptographicOperations.FixedTimeEquals(supplied, expected))
            throw new InvalidDataException("AST-Peer-Authentifizierung fehlgeschlagen.");
        var message = Read<AetherAriaMessage>(body);
        var age = now.ToUnixTimeSeconds() - message.IssuedAt;
        if (message.SchemaVersion != 1 || message.ProtocolVersion != 1 ||
            pairId == Guid.Empty || message.PairId != pairId ||
            message.RequestId == Guid.Empty || message.CorrelationId == Guid.Empty || message.Nonce == Guid.Empty ||
            message.ProductId != (fromAria ? AriaProduct : AetherProduct) ||
            message.ComponentId != (fromAria ? AriaComponent : AetherComponent) ||
            message.PeerProductId != (fromAria ? AetherProduct : AriaProduct) ||
            message.PeerComponentId != (fromAria ? AetherComponent : AriaComponent) ||
            age < -5 || age > LifetimeSeconds && !(durableRevocation && message.Action == "pair.revoke") ||
            message.Data.ValueKind != JsonValueKind.Object ||
            !Capabilities.Contains(message.Action, StringComparer.Ordinal) &&
            message.Action is not ("pair.confirm" or "pair.active" or "pair.revoke"))
            throw new InvalidDataException("AST-Nachricht verletzt Identitaet, Zeit- oder Capability-Vertrag.");
        return message;
    }

    internal static AetherAriaMessage Create(Guid pairId, string action, object data,
        Guid? requestId = null, Guid? correlationId = null) =>
        new(1, 1, AetherProduct, AetherComponent, AriaProduct, AriaComponent, pairId,
            requestId ?? Guid.NewGuid(), correlationId ?? Guid.NewGuid(), Guid.NewGuid(),
            DateTimeOffset.UtcNow.ToUnixTimeSeconds(), action, JsonSerializer.SerializeToElement(data, JsonOptions));
}
