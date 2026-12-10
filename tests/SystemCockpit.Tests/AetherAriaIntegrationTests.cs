using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SystemCockpit.Services;

internal static class AetherAriaIntegrationTests
{
    internal static int Run(string? interopPath = null)
    {
        var assertions = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            assertions++;
        }
        void Reject(Action action, string message)
        {
            try { action(); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or
                CryptographicException or JsonException or FormatException or InvalidOperationException)
            { assertions++; return; }
            throw new InvalidOperationException(message);
        }
        var now = DateTimeOffset.UtcNow;
        var pairId = Guid.NewGuid();
        using var aether = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var aria = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] offer = Encoding.UTF8.GetBytes("""{"fixture":"offer"}""");
        byte[] proposal = Encoding.UTF8.GetBytes("""{"fixture":"proposal"}""");
        var key = AetherAriaProtocol.DeriveKey(aether, aria.ExportSubjectPublicKeyInfo(), offer, proposal);
        var peerKey = AetherAriaProtocol.DeriveKey(aria, aether.ExportSubjectPublicKeyInfo(), offer, proposal);
        Check(key.SequenceEqual(peerKey), "Both runtimes must derive the same pairing key.");
        var valid = AetherAriaProtocol.Create(pairId, "health.read", new { status = "verfuegbar" });
        var wire = AetherAriaProtocol.Seal(valid, key);
        var roundTrip = AetherAriaProtocol.Open(wire, peerKey, pairId, false, now);
        Check(roundTrip.RequestId == valid.RequestId && roundTrip.Nonce == valid.Nonce &&
            roundTrip.Data.GetProperty("status").GetString() == "verfuegbar",
            "Authenticated message must round trip without losing its payload.");
        Reject(() => AetherAriaProtocol.Open(wire, RandomNumberGenerator.GetBytes(32), pairId, false, now), "Foreign key.");
        Reject(() => AetherAriaProtocol.Open(wire, key, pairId, true, now), "Reflected direction.");
        Reject(() => AetherAriaProtocol.Open(wire, key, Guid.NewGuid(), false, now), "Foreign pair.");
        foreach (var invalid in new[]
        {
            valid with { ProductId = "foreign" }, valid with { ComponentId = "foreign" },
            valid with { PeerProductId = "foreign" }, valid with { PeerComponentId = "foreign" },
            valid with { ProtocolVersion = 2 }, valid with { SchemaVersion = 2 },
            valid with { RequestId = Guid.Empty }, valid with { CorrelationId = Guid.Empty },
            valid with { Nonce = Guid.Empty }, valid with { Action = "maintenance.stop" },
            valid with { IssuedAt = now.ToUnixTimeSeconds() - 121 },
            valid with { IssuedAt = now.ToUnixTimeSeconds() + 6 },
            valid with { Data = JsonSerializer.SerializeToElement(new[] { "not-an-object" }) }
        })
            Reject(() => AetherAriaProtocol.Open(AetherAriaProtocol.Seal(invalid, key), key, pairId, false, now),
                "Invalid identity, time, capability or shape accepted.");
        Reject(() => AetherAriaProtocol.Read<AetherAriaEnvelope>(
            Encoding.UTF8.GetBytes("""{"body":"a","body":"b","mac":"c"}""")), "Duplicate JSON field.");
        Reject(() => AetherAriaProtocol.Read<AetherAriaEnvelope>(
            Encoding.UTF8.GetBytes("""{"body":"a","Body":"b","mac":"c"}""")), "Case-aliased JSON field.");
        Reject(() => AetherAriaProtocol.Read<AetherAriaEnvelope>(new byte[32769]), "Oversized JSON.");
        var revoked = valid with { Action = "pair.revoke", IssuedAt = now.ToUnixTimeSeconds() - 10000 };
        Check(AetherAriaProtocol.Open(AetherAriaProtocol.Seal(revoked, key), key, pairId, false, now, true).Action ==
            "pair.revoke", "Revocation remains effective after an offline interval.");
        Reject(() => AetherAriaProtocol.Open(AetherAriaProtocol.Seal(valid with { IssuedAt = revoked.IssuedAt }, key),
            key, pairId, false, now, true), "Durable revocation must not relax ordinary message freshness.");
        if (interopPath is not null)
        {
            if (!Path.IsPathFullyQualified(interopPath) || File.Exists(interopPath))
                throw new ArgumentException("A new absolute cross-runtime fixture path is required.");
            File.WriteAllBytes(interopPath, JsonSerializer.SerializeToUtf8Bytes(new
            {
                privateKey = Convert.ToBase64String(aether.ExportPkcs8PrivateKey()),
                peerPublicKey = Convert.ToBase64String(aria.ExportSubjectPublicKeyInfo()),
                offer = Convert.ToBase64String(offer), proposal = Convert.ToBase64String(proposal),
                key = Convert.ToBase64String(key), consent = AetherAriaProtocol.ConsentCode(key, offer, proposal),
                message = Convert.ToBase64String(wire), pairId, now = now.ToUnixTimeSeconds()
            }, AetherAriaProtocol.JsonOptions));
        }

        var directory = Path.Combine(Path.GetTempPath(), "AetherAstTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var application = CreateApplication(directory);
            var mailbox = Path.Combine(directory, "mailbox");
            var events = new List<string>();
            var enabled = false;
            var discovered = 0;
            AetherAriaIntegration Controller() => new(mailbox, application,
                () => Path.Combine(application, "SystemCockpit.exe"), (action, _) => events.Add(action),
                () => enabled, _ => { discovered++; return true; });
            var controller = Controller();
            var reads = 0;
            object Snapshot(string action) { reads++; return new { status = "Beobachtet", capability = action }; }
            controller.Poll(Snapshot);
            Check(controller.Status == "Standalone" && !Directory.Exists(mailbox) && reads == 0 && discovered == 0,
                "Standalone must neither discover peers, create state nor read capabilities.");
            enabled = true;
            controller.Poll(Snapshot);
            Check(controller.Status == "AST-Modus aktiv, nicht gekoppelt" && !Directory.Exists(mailbox),
                "AST mode must not pair or create credentials automatically.");
            Reject(() => controller.BeginAsync(@"\\foreign\share\aria").GetAwaiter().GetResult(), "Remote share accepted.");
            Check(discovered == 0, "A foreign host must be rejected before discovery.");
            controller.Discover(@"\\wsl.localhost\Fixture\home\fixture\aria-lab");
            controller.Poll(Snapshot);
            Check(controller.Status.StartsWith("ARIA gefunden", StringComparison.Ordinal) &&
                !Directory.Exists(mailbox) && reads == 0, "Discovery must not create credentials or confer trust.");
            controller.BeginAsync(@"\\wsl.localhost\Fixture\home\fixture\aria-lab").GetAwaiter().GetResult();
            var rawOffer = File.ReadAllBytes(Path.Combine(mailbox, "offer.json"));
            var actualOffer = AetherAriaProtocol.Read<AetherAriaOffer>(rawOffer);
            Reject(controller.Confirm, "Windows consent before peer proposal.");
            var actualProposal = new AetherAriaProposal(1, 1, actualOffer.PairId,
                AetherAriaProtocol.AriaProduct, AetherAriaProtocol.AriaComponent, "fixture-admin", 1,
                Convert.ToBase64String(aria.ExportSubjectPublicKeyInfo()), Guid.NewGuid(), actualOffer.ExpiresAt);
            var rawProposal = JsonSerializer.SerializeToUtf8Bytes(actualProposal, AetherAriaProtocol.JsonOptions);
            var actualKey = AetherAriaProtocol.DeriveKey(aria, Convert.FromBase64String(actualOffer.PublicKey),
                rawOffer, rawProposal);
            File.WriteAllBytes(Path.Combine(mailbox, "proposal.json"), rawProposal);
            controller.Poll(Snapshot);
            Check(controller.CanConfirm && controller.Code == AetherAriaProtocol.ConsentCode(actualKey, rawOffer, rawProposal),
                "Both consent screens must display the same transcript-bound comparison code.");
            AetherAriaMessage AriaMessage(string action, object data) =>
                AetherAriaProtocol.Create(actualOffer.PairId, action, data) with
                {
                    ProductId = AetherAriaProtocol.AriaProduct, ComponentId = AetherAriaProtocol.AriaComponent,
                    PeerProductId = AetherAriaProtocol.AetherProduct, PeerComponentId = AetherAriaProtocol.AetherComponent
                };
            void Request(AetherAriaMessage value) => File.WriteAllBytes(Path.Combine(mailbox, "request.json"),
                AetherAriaProtocol.Seal(value, actualKey));
            Request(AriaMessage("health.read", new { }));
            controller.Poll(Snapshot);
            Check(reads == 0 && !File.Exists(Path.Combine(mailbox, "response.json")), "No reads before Windows consent.");
            controller.Confirm();
            controller.Poll(Snapshot);
            Check(reads == 0, "Windows consent alone must not grant capabilities.");
            var activation = AriaMessage("pair.active", new { capabilities = AetherAriaProtocol.Capabilities, administrator = "fixture-admin" });
            File.WriteAllBytes(Path.Combine(mailbox, "activation.json"), AetherAriaProtocol.Seal(activation, actualKey));
            controller.Poll(Snapshot);
            Check(reads == 1 && controller.Integrated, "Both consents must enable authenticated reads.");
            var prior = AriaMessage("system.read", new { });
            foreach (var capability in AetherAriaProtocol.Capabilities)
            {
                prior = AriaMessage(capability, new { });
                Request(prior);
                controller.Poll(Snapshot);
                var response = AetherAriaProtocol.Open(File.ReadAllBytes(Path.Combine(mailbox, "response.json")),
                    actualKey, actualOffer.PairId, false, DateTimeOffset.UtcNow);
                Check(response.RequestId == prior.RequestId && response.CorrelationId == prior.CorrelationId &&
                    response.Action == capability, "Response must bind the exact typed request and correlation.");
            }
            var before = reads;
            var foreignApplication = Path.Combine(directory, "foreign-application");
            var foreign = new AetherAriaIntegration(mailbox, foreignApplication,
                () => Path.Combine(foreignApplication, "SystemCockpit.exe"),
                (action, _) => events.Add(action), () => false);
            foreign.Poll(Snapshot);
            Check(!foreign.Integrated && !foreign.CanConfirm && !foreign.CanRevoke && reads == before &&
                !Directory.Exists(foreignApplication),
                "Portable/development roots must not inherit the installed product's saved pairing authority.");
            Request(AriaMessage("maintenance.stop", new { }));
            controller.Poll(Snapshot);
            Check(reads == before && controller.Status.StartsWith("Eingeschraenkt", StringComparison.Ordinal),
                "No privileged or generic action may reach the dispatcher.");
            Request(AriaMessage("health.read", new { command = "ignored-is-not-safe" }));
            controller.Poll(Snapshot);
            Check(reads == before, "Read capabilities must reject arbitrary parameters.");
            Request(AriaMessage("health.read", new { }) with { Nonce = prior.Nonce });
            var restarted = Controller();
            restarted.Poll(Snapshot);
            Check(reads == before && restarted.Status.Contains("Replay", StringComparison.Ordinal),
                "Nonce replay must remain rejected after reloading the DPAPI state.");
            File.WriteAllBytes(Path.Combine(mailbox, "revocation.json"), AetherAriaProtocol.Seal(
                AriaMessage("pair.revoke", new { }) with { IssuedAt = now.ToUnixTimeSeconds() - 10000 }, actualKey));
            restarted.Poll(Snapshot);
            Check(restarted.Status == "Widerrufen" && !restarted.CanRevoke, "ARIA revocation must durably remove trust.");
            Request(AriaMessage("health.read", new { }));
            Controller().Poll(Snapshot);
            Check(reads == before, "Revoked credentials must not become usable after restart.");
            restarted.BeginAsync(@"\\wsl.localhost\Fixture\home\fixture\aria-lab").GetAwaiter().GetResult();
            rawOffer = File.ReadAllBytes(Path.Combine(mailbox, "offer.json"));
            actualOffer = AetherAriaProtocol.Read<AetherAriaOffer>(rawOffer);
            actualProposal = actualProposal with
            {
                PairId = actualOffer.PairId, Nonce = Guid.NewGuid(), ExpiresAt = actualOffer.ExpiresAt
            };
            rawProposal = JsonSerializer.SerializeToUtf8Bytes(actualProposal, AetherAriaProtocol.JsonOptions);
            actualKey = AetherAriaProtocol.DeriveKey(aria, Convert.FromBase64String(actualOffer.PublicKey),
                rawOffer, rawProposal);
            File.WriteAllBytes(Path.Combine(mailbox, "proposal.json"), rawProposal);
            restarted.Poll(Snapshot);
            restarted.Confirm();
            restarted.Revoke();
            Check(AetherAriaProtocol.Open(File.ReadAllBytes(Path.Combine(mailbox, "revocation.json")),
                actualKey, actualOffer.PairId, false, DateTimeOffset.UtcNow).Action == "pair.revoke",
                "Windows revocation must notify the authenticated peer without retaining local authority.");
            Request(AriaMessage("health.read", new { }));
            Controller().Poll(Snapshot);
            Check(reads == before, "Windows-revoked credentials must remain unusable after restart.");
            restarted.BeginAsync(@"\\wsl.localhost\Fixture\home\fixture\aria-lab").GetAwaiter().GetResult();
            Check(restarted.CanRevoke, "New pending pairing is represented explicitly.");
            File.Delete(Path.Combine(mailbox, "state.bin"));
            restarted.Poll(Snapshot);
            Check(!restarted.CanRevoke && !restarted.Integrated && restarted.Code is null,
                "Removing stored authorization must also clear cached in-memory authority.");
            Check(events.Contains("AST.WindowsConsent") && events.Contains("AST.Authenticated") &&
                events.Contains("AST.Read") && events.Contains("AST.Revoked") && events.Contains("AST.Rejected"),
                "Existing action journal must receive consent, authentication, read, denial and revocation events.");
        }
        finally { Directory.Delete(directory, recursive: true); }
        return assertions;
    }

    private static string CreateApplication(string directory)
    {
        var application = Path.Combine(directory, "app");
        Directory.CreateDirectory(Path.Combine(application, "Aether"));
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "config", "aether-component-manifest.json")))
            root = root.Parent;
        if (root is null) throw new DirectoryNotFoundException("Repository fixture manifest not found.");
        File.Copy(Path.Combine(root.FullName, "config", "aether-component-manifest.json"),
            Path.Combine(application, "Aether", "component-manifest.json"));
        foreach (var name in new[] { "SystemCockpit.exe", "SystemCockpit.dll" })
            File.WriteAllText(Path.Combine(application, name), "isolated AST product fixture");
        var manifest = new AetherProgramFileManifest(1, AetherAriaProtocol.AetherProduct, "0.9.0-beta.1",
            "0.9.0.1", "win-x64", DateTimeOffset.UtcNow, AetherIntegrityVerifier.TrustedManifestSha256,
            new[] { "SystemCockpit.exe", "SystemCockpit.dll" }.Select(name => new AetherProgramManifestFile(
                name, new FileInfo(Path.Combine(application, name)).Length,
                Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(application, name)))), true)).ToArray());
        File.WriteAllBytes(Path.Combine(application, "Aether", "program-files-manifest.json"),
            JsonSerializer.SerializeToUtf8Bytes(manifest, AetherAriaProtocol.JsonOptions));
        return application;
    }

    private sealed record CrossRuntimeInput(string AriaRoot);

    internal static void CrossRuntimeHost(string rendezvous)
    {
        var input = AetherAriaProtocol.Read<CrossRuntimeInput>(File.ReadAllBytes(rendezvous));
        var directory = Path.Combine(Path.GetTempPath(), "AetherAstCrossRuntime-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var application = CreateApplication(directory);
            var mailbox = Path.Combine(directory, "mailbox");
            var events = new List<string>();
            var controller = new AetherAriaIntegration(mailbox, application,
                () => Path.Combine(application, "SystemCockpit.exe"), (action, _) => events.Add(action),
                () => false, _ => true);
            controller.BeginAsync(input.AriaRoot).GetAwaiter().GetResult();
            var ready = JsonSerializer.SerializeToUtf8Bytes(new { application, mailbox }, AetherAriaProtocol.JsonOptions);
            File.WriteAllBytes(rendezvous + ".tmp", ready);
            File.Move(rendezvous + ".tmp", rendezvous + ".ready");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(20))
            {
                controller.Poll(action => new { status = "Beobachtet", capability = action });
                if (controller.Code is not null && !File.Exists(rendezvous + ".code"))
                    File.WriteAllText(rendezvous + ".code", controller.Code);
                if (controller.CanConfirm && File.Exists(rendezvous + ".consent") &&
                    File.ReadAllText(rendezvous + ".consent") == controller.Code)
                    controller.Confirm();
                if (controller.Status == "Widerrufen")
                {
                    if (!events.Contains("AST.WindowsConsent") || !events.Contains("AST.Authenticated") ||
                        events.Count(e => e == "AST.Read") != AetherAriaProtocol.Capabilities.Length)
                        throw new InvalidOperationException("Cross-runtime consent/capability evidence incomplete.");
                    Console.WriteLine("PASS: real .NET/ARIA local protocol, dual-consent gates, five typed reads and revocation.");
                    return;
                }
                Thread.Sleep(20);
            }
            throw new InvalidOperationException("Cross-runtime fixture deadline: " + controller.Status);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
