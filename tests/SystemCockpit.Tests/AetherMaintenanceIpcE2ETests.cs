using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AetherMaintenanceService.Core;
using AetherOperations.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32.SafeHandles;
using SystemCockpit.Services;
using ServiceIdentity = AetherMaintenanceService.Core.AetherMaintenanceServiceIdentity;
using ServiceDiagnostic = AetherMaintenanceService.Core.AetherMaintenanceIpcDiagnostic;

internal static class AetherMaintenanceIpcE2ETests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly AetherMaintenancePolicyContext HealthPolicy =
        new("aether.maintenance.health.read.v1", "Allow", "SystemCockpit", false, true);
    private static int _checks;

    private static void Check(bool condition, string message)
    {
        _checks++;
        if (!condition) throw new InvalidOperationException("Maintenance IPC E2E: " + message);
    }

    internal static async Task<int> RunAsync()
    {
        var source = AppContext.BaseDirectory;
        var repository = Path.GetFullPath(Path.Combine(source, "..", "..", "..", "..", ".."));
        var serviceSource = Path.Combine(repository, "src", "AetherMaintenanceService", "bin",
            "Release", "net10.0-windows", "win-x64");
        var root = Path.Combine(Path.GetTempPath(), "AetherMaintenanceIpcE2E-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            CopyTree(source, root);
            File.Copy(Path.Combine(source, "SystemCockpit.Tests.exe"),
                Path.Combine(root, "SystemCockpit.exe"), overwrite: true);
            var serviceDirectory = Path.Combine(root, "AetherMaintenanceService");
            CopyTree(serviceSource, serviceDirectory);
            var manifestDirectory = Path.Combine(root, "Aether");
            Directory.CreateDirectory(manifestDirectory);
            File.Copy(Path.Combine(repository, "config", "aether-component-manifest.json"),
                Path.Combine(manifestDirectory, "component-manifest.json"), overwrite: true);
            var component = JsonSerializer.Deserialize<AetherMaintenanceComponentManifest>(
                await File.ReadAllBytesAsync(Path.Combine(manifestDirectory, "component-manifest.json")),
                JsonOptions) ?? throw new InvalidDataException("Fixture component manifest is empty.");
            var fixtureVersion = FileVersionInfo.GetVersionInfo(Path.Combine(root, "SystemCockpit.exe"))
                .ProductVersion?.Split('+')[0];
            if (fixtureVersion != component.ProductVersion)
                throw new InvalidDataException("Build the fixture with the beta publish profile version.");
            var paths = Directory.EnumerateFiles(serviceDirectory, "*", SearchOption.AllDirectories)
                .Concat([Path.Combine(root, "SystemCockpit.exe"), Path.Combine(root, "SystemCockpit.dll")]);
            var files = paths.Select(path =>
            {
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                return new AetherMaintenanceProgramFile(relative, new FileInfo(path).Length,
                    Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant(),
                    true, relative.StartsWith("AetherMaintenanceService/", StringComparison.Ordinal)
                        ? "aether-maintenance-service" : null);
            }).ToArray();
            var manifest = new AetherMaintenanceProgramManifest(1,
                "7B0C30A1-7DB4-45B7-A872-F94664465F40", component.ProductVersion,
                FileVersionInfo.GetVersionInfo(Path.Combine(root, "SystemCockpit.exe")).FileVersion!,
                "win-x64", ServiceIdentity.TrustedManifestSha256, files, DateTimeOffset.UtcNow);
            await File.WriteAllBytesAsync(Path.Combine(manifestDirectory, "program-files-manifest.json"),
                JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions));

            var start = new ProcessStartInfo(Path.Combine(root, "SystemCockpit.exe"), "--maintenance-ipc-e2e-child")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                CreateNoWindow = true, WorkingDirectory = root
            };
            using var child = Process.Start(start)
                ?? throw new InvalidOperationException("IPC fixture process did not start.");
            var output = child.StandardOutput.ReadToEndAsync();
            var errors = child.StandardError.ReadToEndAsync();
            try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(3)); }
            catch (TimeoutException)
            {
                if (!child.HasExited) child.Kill(entireProcessTree: false);
                await child.WaitForExitAsync();
                throw;
            }
            Console.Write(await output);
            Console.Error.Write(await errors);
            if (child.ExitCode != 0) throw new InvalidOperationException($"IPC fixture exited {child.ExitCode}.");
            return 0;
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    internal static async Task<int> RunChildAsync()
    {
        _checks = 0;
        var root = Path.Combine(AppContext.BaseDirectory, "fixture-data");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "maintenance-ipc-diagnostics.json"),
            "[{\"timestampUtc\":\"2026-01-01T00:00:00Z\",\"phase\":\"Completed\"," +
            "\"requestId\":null,\"correlationId\":null,\"actionId\":null,\"expectedBytes\":null," +
            "\"processedBytes\":null,\"exceptionType\":null,\"errorCode\":null}]");
        var ledger = new AetherMaintenanceServiceLedger(Path.Combine(root, "maintenance-ledger.json"), false);
        using var identity = WindowsIdentity.GetCurrent();
        await using var runtime = new AetherMaintenanceRuntimeSupervisor(
            Path.Combine(AppContext.BaseDirectory, "SystemCockpit.exe"),
            identity.User ?? throw new InvalidOperationException("Fixture SID unavailable."),
            static (_, _) => Task.CompletedTask);
        await runtime.StartAsync(CancellationToken.None);
        var correlation = Guid.NewGuid();
        var positive = await ExchangeAsync(ledger, runtime, correlation: correlation);
        if (positive.Result.Status != AetherMaintenanceServiceStatus.Healthy)
        {
            foreach (var diagnostic in await ReadDiagnosticsAsync(root))
                Console.Error.WriteLine($"{diagnostic.Phase}: {diagnostic.ErrorCode} {diagnostic.ExceptionType}");
            var fixtureManifest = JsonSerializer.Deserialize<AetherMaintenanceComponentManifest>(
                await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Aether", "component-manifest.json")),
                JsonOptions)!;
            Console.Error.WriteLine($"Fixture: version={fixtureManifest.ProductVersion}, generated={fixtureManifest.GeneratedAt:o}, " +
                $"components={fixtureManifest.Components.Length}, executable={FileVersionInfo.GetVersionInfo(
                    Path.Combine(AppContext.BaseDirectory, "SystemCockpit.exe")).ProductVersion}");
        }
        Check(positive.Result.Status == AetherMaintenanceServiceStatus.Healthy,
            $"valid health request failed: {positive.Result.ErrorCode}");
        Check(positive.Result.Response is { Result: AetherMaintenanceServiceResult.Completed } response &&
            response.RequestId == positive.Result.Diagnostic?.RequestId &&
            response.CorrelationId == correlation && response.CorrelationId == positive.Result.Diagnostic?.CorrelationId,
            "response identity matches the real client's request and correlation");
        Check(positive.Result.Diagnostic is { Phase: "Completed", RequestFullySent: true },
            "client read the entire response frame");
        var diagnostics = await ReadDiagnosticsAsync(root);
        Check(diagnostics.Any(d => d.TimestampUtc.Year == 2026 && d.TimestampUtc.Month == 1 &&
            d.CallerOperation is null && d.NativeErrorCode is null),
            "diagnostic records from before the optional Win32 fields remain readable");
        foreach (var phase in new[] { "ConnectionAccepted", "RequestHeaderRead", "RequestPayloadRead",
                     "RequestDeserialized", "ProtocolVerified", "SchemaVerified", "RequestValidated",
                     "CallerVerified", "ManifestVerified",
                     "ReplayVerified", "DispatchStarted", "ResponseCreated", "ResponseHeaderWritten",
                     "ResponsePayloadWritten", "Completed" })
            Check(diagnostics.Any(d => d.Phase == phase && d.RequestId == positive.Result.Diagnostic?.RequestId)
                || phase is "ConnectionAccepted" or "RequestHeaderRead" or "RequestPayloadRead" &&
                diagnostics.Any(d => d.Phase == phase), "missing server phase " + phase);
        var state = await ledger.ReadForTestAsync(CancellationToken.None);
        Check(state.AuditEntries.Any(entry => entry.RequestId == positive.Result.Diagnostic?.RequestId &&
            entry.State == AetherMaintenanceWorkflowState.Completed),
            "health request has a completed audit chain");
        Check((await runtime.ReadHealthAsync(CancellationToken.None)).Available,
            "worker remains healthy after dispatch");

        foreach (var count in Enumerable.Range(0, 4))
        {
            var outcome = await MalformedResponseAsync(new byte[count]);
            Check(outcome.ErrorCode == "MAINTENANCE_RESPONSE_HEADER_EOF" &&
                outcome.Diagnostic is { Phase: "ResponseHeaderReading", ExpectedBytes: 4 } &&
                outcome.Diagnostic.ProcessedBytes == count, "header EOF byte count " + count);
        }
        var partialPayload = await MalformedResponseAsync([8, 0, 0, 0, 1, 2, 3]);
        Check(partialPayload.ErrorCode == "MAINTENANCE_RESPONSE_PAYLOAD_EOF" &&
            partialPayload.Diagnostic is { Phase: "ResponsePayloadReading", ExpectedBytes: 8, ProcessedBytes: 3 },
            "payload EOF reports exact bytes");
        var invalidLength = await MalformedResponseAsync([0, 0, 0, 0]);
        Check(invalidLength.ErrorCode == "MAINTENANCE_RESPONSE_SIZE_INVALID" &&
            invalidLength.Diagnostic?.Phase == "ResponseHeaderRead", "invalid response length");
        var invalidJson = await MalformedResponseAsync([1, 0, 0, 0, (byte)'{']);
        Check(invalidJson.ErrorCode == "MAINTENANCE_RESPONSE_JSON_INVALID" &&
            invalidJson.Diagnostic?.Phase == "ResponsePayloadRead", "invalid response JSON");
        var invalidProtocol = await MalformedResponseAsync([2, 0, 0, 0, (byte)'{', (byte)'}']);
        Check(invalidProtocol.ErrorCode == "MAINTENANCE_RESPONSE_PROTOCOL_INVALID" &&
            invalidProtocol.Diagnostic?.Phase == "ResponseDeserialized", "invalid response protocol");

        var protocol = await ExchangeAsync(ledger, runtime, mutate: r => r with { ProtocolVersion = 2 });
        Check(protocol.Result.ErrorCode == "MAINTENANCE_PROTOCOL_VERSION_REJECTED" &&
            protocol.Result.Status == AetherMaintenanceServiceStatus.ProtocolMismatch, "protocol reject is typed");
        Check((await ReadDiagnosticsAsync(root)).Any(d => d.RequestId == protocol.Result.Diagnostic?.RequestId &&
            d.Phase == "RequestDeserialized" && d.ErrorCode == "MAINTENANCE_PROTOCOL_VERSION_REJECTED"),
            "protocol rejection records its precise server phase");
        var schema = await ExchangeAsync(ledger, runtime, mutate: r => r with { ActionVersion = 2 });
        Check(schema.Result.ErrorCode == "MAINTENANCE_SCHEMA_VERSION_REJECTED" &&
            schema.Result.Status == AetherMaintenanceServiceStatus.ProtocolMismatch, "schema reject is typed");
        Check((await ReadDiagnosticsAsync(root)).Any(d => d.RequestId == schema.Result.Diagnostic?.RequestId &&
            d.Phase == "ProtocolVerified" && d.ErrorCode == "MAINTENANCE_SCHEMA_VERSION_REJECTED"),
            "schema rejection records its precise server phase");
        var action = await ExchangeAsync(ledger, runtime, mutate: r => r with { ActionId = "unknown.action" });
        Check(action.Result.ErrorCode == "MAINTENANCE_ACTION_REJECTED" &&
            action.Result.Status == AetherMaintenanceServiceStatus.ActionUnavailable, "unknown action reject is typed");
        var caller = await ExchangeAsync(ledger, runtime,
            mutate: r => r with { CallerProcessId = r.CallerProcessId + 1 });
        Check(caller.Result.ErrorCode == "MAINTENANCE_CALLER_REJECTED" &&
            caller.Result.Status == AetherMaintenanceServiceStatus.CallerRejected, "caller reject is typed");
        var nonexistentPid = await ExchangeAsync(ledger, runtime,
            mutate: r => r with { CallerProcessId = int.MaxValue });
        Check(nonexistentPid.Result.ErrorCode == "MAINTENANCE_CALLER_REJECTED" &&
            nonexistentPid.Result.Status == AetherMaintenanceServiceStatus.CallerRejected,
            "caller cannot substitute a nonexistent PID for the pipe PID");
        var wrongUser = await ExchangeAsync(ledger, runtime,
            mutate: r => r with { CallerUserSid = "S-1-5-18" });
        Check(wrongUser.Result.ErrorCode == "MAINTENANCE_CALLER_REJECTED" &&
            wrongUser.Result.Status == AetherMaintenanceServiceStatus.CallerRejected,
            "caller with a mismatched user identity is rejected");
        await CheckSeparateCallerAsync(ledger, runtime, root, "wrong-path");
        await CheckSeparateCallerAsync(ledger, runtime, root, "exited");
        await CheckSeparateCallerAsync(ledger, runtime, root, "race");
        await CheckSeparateCallerAsync(ledger, runtime, root, "access-denied");
        await CheckSeparateCallerAsync(ledger, runtime, root, "impersonation");
        var anonymous = await ExchangeAsync(ledger, runtime,
            impersonation: TokenImpersonationLevel.Anonymous);
        var anonymousDiagnostics = (await ReadDiagnosticsAsync(root)).Where(d =>
            d.RequestId == anonymous.Result.Diagnostic?.RequestId && d.ErrorCode is not null).ToArray();
        Check(anonymous.Result.ErrorCode == "MAINTENANCE_INTERNAL_ERROR" &&
            anonymousDiagnostics.Any(d => d.Phase == "RequestValidated" &&
                d.CallerOperation == "PipeClientWindowsIdentityGetCurrent" &&
                d.ExceptionType == "SecurityException"),
            "real anonymous pipe caller fails closed during impersonation");
        var nativeFailure = await ExchangeAsync(ledger, runtime, phase: phase =>
        {
            if (phase == "CallerOperation.ProcessHandle") throw new Win32Exception(5);
        });
        var nativeDiagnostic = (await ReadDiagnosticsAsync(root)).SingleOrDefault(d =>
            d.RequestId == nativeFailure.Result.Diagnostic?.RequestId &&
            d.ExceptionType == "Win32Exception");
        Check(nativeFailure.Result.ErrorCode == "MAINTENANCE_INTERNAL_ERROR" &&
            nativeDiagnostic is { Phase: "RequestValidated", CallerOperation: "ProcessHandle", NativeErrorCode: 5 } &&
            nativeFailure.Result.Diagnostic?.Phase == "Completed",
            "injected Win32 failure records its operation and native code only on the server");
        foreach (var operation in new[] { "ProcessRefresh", "ProcessHasExited" })
        {
            var failure = await ExchangeAsync(ledger, runtime, phase: phase =>
            {
                if (phase == "CallerOperation." + operation) throw new Win32Exception(5);
            });
            Check(failure.Result.ErrorCode == "MAINTENANCE_INTERNAL_ERROR" &&
                (await ReadDiagnosticsAsync(root)).Any(d =>
                    d.RequestId == failure.Result.Diagnostic?.RequestId &&
                    d.CallerOperation == operation && d.NativeErrorCode == 5 &&
                    d.PipeClientProcessId == Environment.ProcessId && d.CallerProcessResolved == true),
                operation + " denial records the actual pipe PID and successful process resolution");
        }
        var unresolved = await ExchangeAsync(ledger, runtime, phase: phase =>
        {
            if (phase == "CallerOperation.ProcessGetById") throw new Win32Exception(5);
        });
        Check(unresolved.Result.ErrorCode == "MAINTENANCE_INTERNAL_ERROR" &&
            (await ReadDiagnosticsAsync(root)).Any(d =>
                d.RequestId == unresolved.Result.Diagnostic?.RequestId &&
                d.PipeClientProcessId == Environment.ProcessId && d.CallerProcessResolved == false),
            "process resolution failure retains pipe PID and unresolved state");
        var tokenFailure = await ExchangeAsync(ledger, runtime, phase: phase =>
        {
            if (phase == "CallerOperation.OpenProcessToken")
                throw new UnauthorizedAccessException("MAINTENANCE_CALLER_TOKEN_UNAVAILABLE",
                    new Win32Exception(5));
        });
        Check(tokenFailure.Result.ErrorCode == "MAINTENANCE_CALLER_REJECTED" &&
            (await ReadDiagnosticsAsync(root)).Any(d =>
                d.RequestId == tokenFailure.Result.Diagnostic?.RequestId &&
                d.CallerOperation == "OpenProcessToken" && d.NativeErrorCode == 5 &&
                d.ErrorCode == "MAINTENANCE_CALLER_TOKEN_UNAVAILABLE"),
            "native P/Invoke failure retains its Windows error and typed caller rejection");
        var manifest = await ExchangeAsync(ledger, runtime,
            mutate: r => r with { ExpectedManifestSha256 = new string('0', 64) });
        Check(manifest.Result.ErrorCode == "MAINTENANCE_MANIFEST_REJECTED" &&
            manifest.Result.Status == AetherMaintenanceServiceStatus.ManifestMismatch, "manifest reject is typed");
        Check((await ReadDiagnosticsAsync(root)).Any(d => d.RequestId == manifest.Result.Diagnostic?.RequestId &&
            d.Phase == "CallerVerified" && d.ErrorCode == "MAINTENANCE_COMPONENT_MANIFEST_PIN_MISMATCH"),
            "manifest rejection records the exact failed check");
        var programPath = Path.Combine(AppContext.BaseDirectory, "Aether", "program-files-manifest.json");
        var originalProgram = await File.ReadAllBytesAsync(programPath);
        try
        {
            var program = JsonSerializer.Deserialize<AetherMaintenanceProgramManifest>(originalProgram, JsonOptions)
                ?? throw new InvalidDataException("Fixture program manifest is empty.");
            var alteredFiles = program.Files.Select(f => f.Path == "SystemCockpit.dll"
                ? f with { Sha256 = new string('0', 64) } : f).ToArray();
            await File.WriteAllBytesAsync(programPath,
                JsonSerializer.SerializeToUtf8Bytes(program with { Files = alteredFiles }, JsonOptions));
            var wrongFile = await ExchangeAsync(ledger, runtime);
            Check(wrongFile.Result.ErrorCode == "MAINTENANCE_MANIFEST_REJECTED" &&
                (await ReadDiagnosticsAsync(root)).Any(d =>
                    d.RequestId == wrongFile.Result.Diagnostic?.RequestId &&
                    d.ErrorCode == "MAINTENANCE_CALLER_FILE_HASH_MISMATCH"),
                "caller with mismatched pinned file hash is rejected");
        }
        finally { await File.WriteAllBytesAsync(programPath, originalProgram); }
        AetherMaintenanceServiceRequest? first = null;
        var original = await ExchangeAsync(ledger, runtime, mutate: r => { first = r; return r; });
        var replay = await ExchangeAsync(ledger, runtime, mutate: r => r with
        {
            RequestId = first!.RequestId, Nonce = first.Nonce
        });
        Check(original.Result.Status == AetherMaintenanceServiceStatus.Healthy &&
            replay.Result.ErrorCode == "REQUEST_REPLAYED", "replay reject is typed");
        var diagnosticText = await File.ReadAllTextAsync(Path.Combine(root, "maintenance-ipc-diagnostics.json"));
        Check(!diagnosticText.Contains(first!.Nonce.ToString(), StringComparison.OrdinalIgnoreCase) &&
            !diagnosticText.Contains(first.CallerUserSid, StringComparison.Ordinal),
            "diagnostics contain neither nonce nor caller SID");

        var internalError = await ExchangeAsync(ledger, runtime, verifier: (_, _, _, phase, _) =>
        {
            phase("CallerVerified");
            throw new NullReferenceException("fixture private detail");
        });
        Check(internalError.Result.ErrorCode == "MAINTENANCE_INTERNAL_ERROR",
            "unexpected server exception receives generic response");
        Check((await ReadDiagnosticsAsync(root)).Any(d => d.ExceptionType == "NullReferenceException" &&
            d.ErrorCode == "MAINTENANCE_INTERNAL_ERROR"), "server preserves original exception type");
        var unexpectedData = await ExchangeAsync(ledger, runtime, verifier: (_, _, _, phase, _) =>
        {
            phase("CallerVerified");
            throw new InvalidDataException("unexpected fixture data failure");
        });
        Check(unexpectedData.Result.ErrorCode == "MAINTENANCE_INTERNAL_ERROR" &&
            (await ReadDiagnosticsAsync(root)).Any(d => d.ExceptionType == "InvalidDataException" &&
                d.ErrorCode == "MAINTENANCE_INTERNAL_ERROR"),
            "unexpected InvalidDataException is not treated as an expected contract rejection");
        var duringResponse = await ExchangeAsync(ledger, runtime, phase: phase =>
        {
            if (phase == "ResponseHeaderWritten") throw new IOException("fixture write failure");
        });
        Check(duringResponse.Result.ErrorCode == "MAINTENANCE_RESPONSE_PAYLOAD_EOF",
            "response interruption reports payload EOF");
        Check((await ReadDiagnosticsAsync(root)).Any(d => d.Phase == "ResponseHeaderWritten" &&
            d.ExceptionType == "IOException"), "response interruption is recorded server-side");

        var disposedRuntime = new AetherMaintenanceRuntimeSupervisor(
            Path.Combine(AppContext.BaseDirectory, "SystemCockpit.exe"),
            identity.User, static (_, _) => Task.CompletedTask);
        await disposedRuntime.DisposeAsync();
        var loggingFailure = await ExchangeAsync(ledger, disposedRuntime,
            logger: new UnavailableLogger());
        Check(loggingFailure.Result.ErrorCode == "MAINTENANCE_ACTION_FAILED" &&
            loggingFailure.Handler.LastDiagnosticFailureForTest?.Contains("ObjectDisposedException",
                StringComparison.Ordinal) == true &&
            (await ReadDiagnosticsAsync(root)).Any(d => d.ErrorCode == "MAINTENANCE_ACTION_FAILED" &&
                d.ExceptionType == "ObjectDisposedException"),
            "unavailable logging preserves the original service exception");

        var badParent = Path.Combine(AppContext.BaseDirectory, "diagnostic-parent-file");
        await File.WriteAllTextAsync(badParent, "fixture");
        var badLedger = new AetherMaintenanceServiceLedger(Path.Combine(badParent, "ledger.json"), false);
        var unavailable = await ExchangeAsync(badLedger, runtime);
        Check(unavailable.Result.ErrorCode?.StartsWith("MAINTENANCE_DIAGNOSTIC_UNAVAILABLE_",
            StringComparison.Ordinal) == true && unavailable.Handler.LastDiagnosticFailureForTest is not null,
            "unwritable diagnostics fail closed and retain the exception type");

        var corruptRoot = Path.Combine(AppContext.BaseDirectory, "corrupt-diagnostics");
        Directory.CreateDirectory(corruptRoot);
        await File.WriteAllTextAsync(Path.Combine(corruptRoot, "maintenance-ipc-diagnostics.json"), "{");
        var corruptLedger = new AetherMaintenanceServiceLedger(Path.Combine(corruptRoot, "ledger.json"), false);
        var corrupt = await ExchangeAsync(corruptLedger, runtime);
        Check(corrupt.Result.ErrorCode == "MAINTENANCE_DIAGNOSTIC_UNAVAILABLE_IOEXCEPTION" &&
            corrupt.Handler.LastDiagnosticFailureForTest?.Contains("JSONEXCEPTION_IOEXCEPTION",
                StringComparison.Ordinal) == true && !File.Exists(Path.Combine(corruptRoot, "ledger.json")),
            "diagnostic failure and original fail-closed exception remain distinguishable");
        for (var i = 0; i < 70; i++)
        {
            if (!ledger.TryWriteDiagnostic(new ServiceDiagnostic(DateTimeOffset.UtcNow, "Fixture",
                    Guid.NewGuid(), Guid.NewGuid(), AetherMaintenanceServiceProtocol.HealthActionId,
                    4, i, null, null), out var failure))
                throw new InvalidOperationException("Diagnostic retention failed: " + failure);
        }
        var retained = await ReadDiagnosticsAsync(root);
        Check(retained.Length == 64 && retained[^1].ProcessedBytes == 69 &&
            retained[0].ProcessedBytes == 6, "diagnostic retention keeps only the last 64 entries");
        Console.WriteLine($"PASS: {_checks} isolated maintenance IPC assertions.");
        return 0;
    }

    internal static async Task<int> RunCallerAsync(string pipeName, string? restriction)
    {
        if (restriction is not null) RestrictOwnedCallerProcess(restriction == "service");
        var client = new AetherMaintenanceServiceClient(null, pipeName);
        var result = await client.SendAsync(AetherMaintenanceServiceProtocol.HealthActionId,
            HealthPolicy, CancellationToken.None);
        Console.WriteLine(result.ErrorCode ?? "NO_ERROR");
        return result.Status == AetherMaintenanceServiceStatus.Healthy ? 0 : 1;
    }

    private static async Task CheckSeparateCallerAsync(AetherMaintenanceServiceLedger ledger,
        AetherMaintenanceRuntimeSupervisor runtime, string root, string scenario)
    {
        var name = "AetherMaintenanceTest-" + Guid.NewGuid().ToString("N");
        await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var exe = Path.Combine(AppContext.BaseDirectory, scenario == "wrong-path"
            ? "OtherCaller.exe" : "SystemCockpit.exe");
        if (scenario == "wrong-path")
            File.Copy(Path.Combine(AppContext.BaseDirectory, "SystemCockpit.exe"), exe);
        var start = new ProcessStartInfo(exe, "--maintenance-ipc-e2e-caller " + name +
            (scenario == "access-denied" ? " caller" : scenario == "impersonation" ? " service" : ""))
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory
        };
        using var caller = Process.Start(start) ??
            throw new InvalidOperationException("Separate caller process did not start.");
        var output = caller.StandardOutput.ReadToEndAsync();
        var errors = caller.StandardError.ReadToEndAsync();
        var handler = new AetherMaintenanceBackgroundService(
            NullLogger<AetherMaintenanceBackgroundService>.Instance);
        using var restrictedToken = scenario == "impersonation" ? CreateRestrictedTestToken() : null;
        var deniedProbes = 0;
        var serviceContextPhases = 0;
        try
        {
            await pipe.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await handler.HandleFixtureAsync(pipe, ledger, runtime,
                AetherMaintenanceCallerVerifier.VerifyFixtureAsync, CancellationToken.None,
                phase =>
                {
                    if (restrictedToken is not null &&
                        phase is "CallerOperation.ProcessIdentityImpersonation" or
                            "CallerOperation.ProcessPathImpersonation" or
                            "CallerOperation.ProcessImageRevalidationImpersonation")
                    {
                        if (!SetThreadToken(IntPtr.Zero, restrictedToken))
                            throw new Win32Exception(Marshal.GetLastWin32Error());
                        try
                        {
                            using var probe = Process.GetProcessById(caller.Id);
                            _ = probe.HasExited;
                        }
                        catch (Win32Exception error) when (error.NativeErrorCode == 5)
                        {
                            deniedProbes++;
                        }
                    }
                    if (restrictedToken is not null &&
                        phase is "CallerVerified" or "CallerOperation.ProductPathAndReparseCheck" or
                            "CallerOperation.ComponentManifestRead" or "CallerOperation.ServiceComponentsVerify" or
                            "CallerOperation.CallerFilesVerify" or "ManifestVerified")
                    {
                        if (OpenThreadToken(GetCurrentThread(), 0x0008, true, out var threadToken))
                        {
                            threadToken.Dispose();
                            throw new InvalidOperationException("Service phase ran while impersonating.");
                        }
                        var error = Marshal.GetLastWin32Error();
                        if (error != 1008) throw new Win32Exception(error);
                        serviceContextPhases++;
                    }
                    if (scenario == "exited" && phase == "CallerOperation.ProcessGetById" ||
                        scenario == "race" && phase == "CallerOperation.ProcessRevalidationHasExited")
                    {
                        caller.Kill();
                        caller.WaitForExit();
                    }
                }).WaitAsync(TimeSpan.FromSeconds(30));
            await caller.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            var diagnostics = await ReadDiagnosticsAsync(root);
            if (scenario == "wrong-path")
                Check(caller.ExitCode == 1 &&
                    (await output).Trim() == "MAINTENANCE_MANIFEST_REJECTED" &&
                    diagnostics.Any(d => d.PipeClientProcessId == caller.Id &&
                        d.ErrorCode == "MAINTENANCE_CALLER_PATH_MISMATCH"),
                    "real caller with a different executable path is rejected");
            else if (scenario == "exited")
                Check(caller.HasExited && diagnostics.Any(d =>
                    d.PipeClientProcessId == caller.Id && d.CallerProcessResolved == false &&
                    d.CallerOperation == "ProcessGetById" && d.ErrorCode is not null),
                    "real caller terminated before process resolution is rejected");
            else if (scenario == "race")
                Check(caller.HasExited && diagnostics.Any(d =>
                    d.PipeClientProcessId == caller.Id && d.CallerProcessResolved == true &&
                    d.CallerOperation == "ProcessRevalidationHasExited" &&
                    d.ErrorCode == "MAINTENANCE_CALLER_PROCESS_CHANGED"),
                    "caller exiting during identity verification is rejected");
            else if (scenario == "impersonation")
            {
                var response = (await output).Trim();
                Check(deniedProbes == 3 && serviceContextPhases == 6 && caller.ExitCode == 0 &&
                    response == "NO_ERROR",
                    $"caller identity verification succeeds when service-only process access is denied " +
                    $"(denied={deniedProbes}, service-phases={serviceContextPhases}, " +
                    $"exit={caller.ExitCode}, response={response}, " +
                    $"diagnostics={string.Join(",", diagnostics.Select(d => $"{d.Phase}:{d.CallerOperation}:{d.ExceptionType}:{d.ErrorCode}"))})");
            }
            else
            {
                var failures = diagnostics.Where(d => d.PipeClientProcessId == caller.Id &&
                    d.ErrorCode is not null).ToArray();
                if (!failures.Any(d => d.CallerOperation == "ProcessHasExited"))
                    Console.Error.WriteLine("Caller access-denied fixture: " + string.Join(", ", failures.Select(d =>
                        $"{d.CallerOperation}/{d.NativeErrorCode}/{d.ExceptionType}/{d.ErrorCode}")));
                Check(caller.ExitCode == 1 && failures.Any(d =>
                    d.CallerOperation == "ProcessHasExited" && d.NativeErrorCode == 5 &&
                    d.ExceptionType == "Win32Exception" && d.CallerProcessResolved == true),
                    "separate caller reproduces access denied at Process.HasExited");
            }
            var stderr = await errors;
            if (!string.IsNullOrEmpty(stderr))
                throw new InvalidOperationException("Separate caller failed: " + stderr);
        }
        finally
        {
            if (!caller.HasExited)
            {
                caller.Kill();
                await caller.WaitForExitAsync();
            }
        }
    }

    private static async Task<(AetherMaintenanceServiceStatus Status, AetherMaintenanceServiceResponse? Response,
        string? ErrorCode, SystemCockpit.Services.AetherMaintenanceIpcDiagnostic? Diagnostic)>
        MalformedResponseAsync(byte[] response)
    {
        var name = "AetherMaintenanceTest-" + Guid.NewGuid().ToString("N");
        await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var server = Task.Run(async () =>
        {
            await pipe.WaitForConnectionAsync();
            var header = new byte[4];
            await pipe.ReadExactlyAsync(header);
            var payload = new byte[BinaryPrimitives.ReadInt32LittleEndian(header)];
            await pipe.ReadExactlyAsync(payload);
            await pipe.WriteAsync(response);
            await pipe.FlushAsync();
            await pipe.DisposeAsync();
        });
        var client = new AetherMaintenanceServiceClient(null, name);
        var result = await client.SendAsync(AetherMaintenanceServiceProtocol.HealthActionId,
            HealthPolicy, CancellationToken.None);
        await server;
        return result;
    }

    private static async Task<(AetherMaintenanceBackgroundService Handler,
        (AetherMaintenanceServiceStatus Status, AetherMaintenanceServiceResponse? Response,
            string? ErrorCode, SystemCockpit.Services.AetherMaintenanceIpcDiagnostic? Diagnostic) Result)>
        ExchangeAsync(AetherMaintenanceServiceLedger ledger, AetherMaintenanceRuntimeSupervisor runtime,
            Func<AetherMaintenanceServiceRequest, AetherMaintenanceServiceRequest>? mutate = null,
            Func<NamedPipeServerStream, AetherMaintenanceServiceRequest, CancellationToken,
                Action<string>, Action<int>, Task<AetherMaintenanceCaller>>? verifier = null,
            Action<string>? phase = null, Guid? correlation = null,
            ILogger<AetherMaintenanceBackgroundService>? logger = null,
            TokenImpersonationLevel? impersonation = null)
    {
        var name = "AetherMaintenanceTest-" + Guid.NewGuid().ToString("N");
        await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var handler = new AetherMaintenanceBackgroundService(
            logger ?? NullLogger<AetherMaintenanceBackgroundService>.Instance);
        var server = Task.Run(async () =>
        {
            await pipe.WaitForConnectionAsync();
            await handler.HandleFixtureAsync(pipe, ledger, runtime,
                verifier ?? AetherMaintenanceCallerVerifier.VerifyFixtureAsync, CancellationToken.None, phase);
            await pipe.DisposeAsync();
        });
        var client = impersonation is not null
            ? new AetherMaintenanceServiceClient(name, impersonation.Value)
            : mutate is null ? new AetherMaintenanceServiceClient(null, name) :
                new AetherMaintenanceServiceClient(name, mutate);
        var result = await client.SendAsync(AetherMaintenanceServiceProtocol.HealthActionId,
            HealthPolicy, CancellationToken.None, correlation);
        await server;
        return (handler, result);
    }

    private static async Task<ServiceDiagnostic[]> ReadDiagnosticsAsync(string root) =>
        JsonSerializer.Deserialize<ServiceDiagnostic[]>(await File.ReadAllBytesAsync(
            Path.Combine(root, "maintenance-ipc-diagnostics.json")), JsonOptions)
        ?? throw new InvalidDataException("Diagnostic fixture is empty.");

    private static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Fixture source contains a reparse point.");
            CopyTree(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }

    private static void RestrictOwnedCallerProcess(bool serviceOnly)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User ?? throw new InvalidOperationException("Caller SID unavailable.");
        var deny = serviceOnly ? "RC" : sid.Value;
        var sddl = $"D:P(D;;0x00101000;;;{deny})(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;{sid.Value})(A;;GA;;;RC)";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, 1, out var descriptor, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            if (!SetKernelObjectSecurity(GetCurrentProcess(), 4, descriptor))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { LocalFree(descriptor); }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    private static SafeAccessTokenHandle CreateRestrictedTestToken()
    {
        if (!OpenProcessToken(GetCurrentProcess(), 0x000E, out var current))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        using (current)
        {
            var sid = new SecurityIdentifier(WellKnownSidType.RestrictedCodeSid, null);
            var bytes = new byte[sid.BinaryLength];
            sid.GetBinaryForm(bytes, 0);
            var pointer = Marshal.AllocHGlobal(bytes.Length);
            try
            {
                Marshal.Copy(bytes, 0, pointer, bytes.Length);
                var restriction = new SidAndAttributes { Sid = pointer };
                if (!CreateRestrictedToken(current, 1, 0, IntPtr.Zero, 0, IntPtr.Zero,
                        1, ref restriction, out var restricted))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                using (restricted)
                {
                    if (!DuplicateTokenEx(restricted, 0x000C, IntPtr.Zero, 2, 2, out var impersonation))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    return impersonation;
                }
            }
            finally { Marshal.FreeHGlobal(pointer); }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SidAndAttributes
    {
        internal IntPtr Sid;
        internal uint Attributes;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access,
        out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateRestrictedToken(SafeAccessTokenHandle existing, uint flags,
        uint disabledSidCount, IntPtr disabledSids, uint deletedPrivilegeCount, IntPtr deletedPrivileges,
        uint restrictedSidCount, ref SidAndAttributes restrictedSids, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(SafeAccessTokenHandle token, uint access,
        IntPtr attributes, int level, int type, out SafeAccessTokenHandle duplicate);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadToken(IntPtr thread, SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenThreadToken(IntPtr thread, uint access,
        [MarshalAs(UnmanagedType.Bool)] bool openAsSelf, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true,
        EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(
        string descriptor, uint revision, out IntPtr securityDescriptor, out uint size);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetKernelObjectSecurity(IntPtr handle, uint information, IntPtr descriptor);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private sealed class UnavailableLogger : ILogger<AetherMaintenanceBackgroundService>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) =>
            throw new InvalidOperationException("Fixture event log unavailable.");
    }
}
