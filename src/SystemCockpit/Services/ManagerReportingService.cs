using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SystemCockpit.Services;

internal sealed class ManagerReportingService : IDisposable, IAetherBusinessConnector
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly byte[] Entropy = SHA256.HashData(Encoding.UTF8.GetBytes("AETHER Manager device token v1"));
    private static readonly TimeSpan StatusInterval = TimeSpan.FromMinutes(5);
    private readonly object _sync = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly SemaphoreSlim _clientGate = new(1, 1);
    private readonly GuardianCaseDeliveryQueue _healthQueue = new();
    private readonly Action<string> _statusChanged;
    private readonly Func<CancellationToken, Task<string?>> _loadToken;
    private readonly Func<HttpMessageHandler> _handlerFactory;
    private HttpClient _http;
    private CockpitSettings _settings = new();
    private CancellationTokenSource? _activeCycle;
    private bool _disposed;
    private bool _performanceMode;

    public ManagerReportingService(Action<string> statusChanged)
        : this(statusChanged, LoadTokenAsync, CreateHandler) { }

    internal ManagerReportingService(Action<string> statusChanged,
        Func<CancellationToken, Task<string?>> loadToken, Func<HttpMessageHandler>? handlerFactory = null)
    {
        _statusChanged = statusChanged ?? throw new ArgumentNullException(nameof(statusChanged));
        _loadToken = loadToken ?? throw new ArgumentNullException(nameof(loadToken));
        _handlerFactory = handlerFactory ?? CreateHandler;
        _http = CreateClient();
    }

    public bool HasDeviceToken => File.Exists(TokenPath);
    internal async Task QueueHealthCaseAsync(GuardianCase incident, CancellationToken token)
    {
        await _healthQueue.EnqueueAsync(incident, token).ConfigureAwait(false);
        Wake();
    }

    internal async Task DrainHealthQueueOnceAsync(CancellationToken token)
    {
        var settings = CurrentSettings();
        if (!settings.ManagerClientMode || !settings.ManagerReportingEnabled) return;
        var deviceToken = await _loadToken(token).ConfigureAwait(false);
        if (deviceToken is null) return;
        var baseUri = NormalizeServerUrl(settings.ManagerServerUrl);
        var device = await GetDeviceStatusAsync(baseUri, deviceToken, token).ConfigureAwait(false);
        if (!string.Equals(device.State, "approved", StringComparison.Ordinal))
            return;
        await SubmitPendingHealthCasesAsync(baseUri, deviceToken, token).ConfigureAwait(false);
    }

    public void Configure(CockpitSettings settings)
    {
        CancellationTokenSource? active;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _settings = settings;
            active = _activeCycle;
        }

        try { active?.Cancel(); }
        catch (ObjectDisposedException) { }
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Wake();
        }
    }

    internal void SetPerformanceMode(bool active)
    {
        lock (_sync) _performanceMode = active;
        Wake();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _wake.Dispose();
            _disposed = true;
        }
        _http.Dispose();
        _clientGate.Dispose();
    }

    public async Task<EnrollmentResult> EnrollAsync(string serverUrl, string code, CancellationToken cancellationToken)
    {
        var baseUri = NormalizeServerUrl(serverUrl);
        if (string.IsNullOrWhiteSpace(code) || code.Length > 64)
            throw new ArgumentException(DesktopUiText.Get("ManagerClient.InvalidCode"), nameof(code));

        var version = typeof(ManagerReportingService).Assembly.GetName().Version?.ToString() ?? "unknown";
        EnrollmentResponse result;
        await _clientGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var response = await _http.PostAsJsonAsync(new Uri(baseUri, "api/v1/enroll"),
                new EnrollmentRequest(code.Trim(), Environment.MachineName, version), JsonOptions, cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            result = await response.Content.ReadFromJsonAsync<EnrollmentResponse>(JsonOptions, cancellationToken)
                .ConfigureAwait(false) ?? throw new InvalidDataException(DesktopUiText.Get("ManagerClient.EmptyEnrollment"));
            if (result.DeviceId == Guid.Empty || string.IsNullOrWhiteSpace(result.DeviceToken) ||
                result.State != "pending")
                throw new InvalidDataException(DesktopUiText.Get("ManagerClient.InvalidEnrollment"));
        }
        finally { _clientGate.Release(); }

        await SaveTokenAsync(result.DeviceToken, cancellationToken);
        return new EnrollmentResult(result.DeviceId, result.State);
    }

    internal async Task<ManagerConnectionRecoveryResult> ReconnectAetherServerAsync(CancellationToken token)
    {
        var settings = CurrentSettings();
        if (!settings.ManagerClientMode || !settings.ManagerReportingEnabled)
            return new(false, null, "AETHER-Manager-Reporting ist nicht aktiviert.", DateTimeOffset.UtcNow);
        var deviceToken = await _loadToken(token).ConfigureAwait(false);
        if (deviceToken is null)
            return new(false, null, "Der geschützte AETHER-Gerätetoken ist nicht vorhanden.", DateTimeOffset.UtcNow);

        CancellationTokenSource? active;
        lock (_sync) active = _activeCycle;
        try { active?.Cancel(); }
        catch (ObjectDisposedException) { }

        await _clientGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var old = _http;
            _http = CreateClient();
            old.Dispose();
        }
        finally { _clientGate.Release(); }

        try
        {
            var baseUri = NormalizeServerUrl(settings.ManagerServerUrl);
            var device = await GetDeviceStatusAsync(baseUri, deviceToken, token).ConfigureAwait(false);
            var approved = string.Equals(device.State, "approved", StringComparison.Ordinal);
            var message = approved ? "AETHER-Serverstatus authentifiziert und freigegeben."
                : NonApprovedStatus(device.State);
            _statusChanged(message);
            return new(approved, device.State, message, DateTimeOffset.UtcNow);
        }
        finally { Wake(); }
    }

    internal async Task<ManagerConnectionProbeResult> ProbeAetherServerAsync(CancellationToken token)
    {
        var settings = CurrentSettings();
        if (!settings.ManagerClientMode || !settings.ManagerReportingEnabled)
            return new(false, false, false, null, "AETHER-Manager-Reporting ist nicht aktiviert.", DateTimeOffset.UtcNow);
        var deviceToken = await _loadToken(token).ConfigureAwait(false);
        if (deviceToken is null)
            return new(true, false, false, null, "Der geschützte AETHER-Gerätetoken ist nicht vorhanden.", DateTimeOffset.UtcNow);
        try
        {
            var device = await GetDeviceStatusAsync(NormalizeServerUrl(settings.ManagerServerUrl),
                deviceToken, token).ConfigureAwait(false);
            return new(true, true, false, device.State, NonApprovedStatus(device.State), DateTimeOffset.UtcNow);
        }

        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new(true, false, true, null, "AETHER-Manager-Statusprüfung hat das Zeitlimit überschritten.",
                DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException)
        {
            Trace.TraceWarning("AETHER Manager-Verbindungsprobe fehlgeschlagen: {0}", ex);
            return new(true, false, true, null, "AETHER-Manager nicht erreichbar (" + ex.GetType().Name + ").",
                DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException)
        {
            Trace.TraceWarning("AETHER Manager-Antwort verletzt den Statusvertrag: {0}", ex);
            return new(true, true, false, null, "AETHER-Manager ist erreichbar, aber die Statusantwort ist ungültig.",
                DateTimeOffset.UtcNow);
        }
    }

    public async Task<AetherBusinessConnection> ProbeAsync(CancellationToken token)
    {
        var result = await ProbeAetherServerAsync(token).ConfigureAwait(false);
        return AetherConnectivityMapper.FromManagerProbe(result);
    }

    internal async Task<ManagerConnectionProbeResult> ProbeEnrollmentAsync(
        string serverUrl, CancellationToken token)
    {
        var deviceToken = await _loadToken(token).ConfigureAwait(false);
        if (deviceToken is null)
            return new(false, false, false, null, "Gerätetoken ist nicht konfiguriert.", DateTimeOffset.UtcNow);
        try
        {
            var device = await GetDeviceStatusAsync(NormalizeServerUrl(serverUrl), deviceToken, token)
                .ConfigureAwait(false);
            return new(true, true, false, device.State,
                string.Equals(device.State, "approved", StringComparison.Ordinal)
                    ? "Zentralverwaltung verbunden."
                    : NonApprovedStatus(device.State), DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new(true, false, true, null, "Managerprüfung hat das Zeitlimit überschritten.",
                DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or
            InvalidDataException or JsonException)
        {
            return new(true, false, ex is not InvalidDataException && ex is not JsonException, null,
                "Manager ist nicht erreichbar oder antwortet nicht gemäß Vertrag.", DateTimeOffset.UtcNow);
        }
    }

    internal async Task<bool> ProbePublicEndpointAsync(string serverUrl, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            new Uri(NormalizeServerUrl(serverUrl), "health"));
        await _clientGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var response = await _http.SendAsync(request, token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        finally { _clientGate.Release(); }
    }

    internal async Task DisconnectAsync(CancellationToken token)
    {
        await _clientGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (File.Exists(TokenPath)) File.Delete(TokenPath);
        }
        finally { _clientGate.Release(); }
    }

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        var nextReportAt = DateTimeOffset.MinValue;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var settings = CurrentSettings();
                if (_performanceMode && settings.PerformanceReduceServerSync)
                {
                    await _wake.WaitAsync(TimeSpan.FromMinutes(15), stoppingToken);
                    continue;
                }
                if (!settings.ManagerClientMode || !settings.ManagerReportingEnabled)
                {
                    await _wake.WaitAsync(StatusInterval, stoppingToken);
                    continue;
                }

                using var cycle = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                lock (_sync)
                    _activeCycle = cycle;
                var retryAfter = StatusInterval;
                try
                {
                    var token = await _loadToken(cycle.Token);
                    if (token is null)
                    {
                        _statusChanged(DesktopUiText.Get("ManagerClient.NotEnrolled"));
                    }
                    else
                    {
                        var baseUri = NormalizeServerUrl(settings.ManagerServerUrl);
                        var device = await GetDeviceStatusAsync(baseUri, token, cycle.Token);
                        if (device.State != "approved")
                        {
                            _statusChanged(NonApprovedStatus(device.State));
                        }
                        else
                        {
                            await SubmitPendingHealthCasesAsync(baseUri, token, cycle.Token);
                            if (DateTimeOffset.UtcNow < nextReportAt)
                            {
                                retryAfter = Min(StatusInterval, nextReportAt - DateTimeOffset.UtcNow);
                                _statusChanged(DesktopUiText.Get("ManagerClient.NextReport"));
                            }
                            else
                            {
                                await SubmitDiagnosticReportAsync(baseUri, token, cycle.Token);
                                nextReportAt = DateTimeOffset.UtcNow.AddHours(1);
                                retryAfter = TimeSpan.FromHours(1);
                                _statusChanged(DesktopUiText.Format("ManagerClient.ReportSent", DateTimeOffset.Now));
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (
                    cycle.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
                {
                    continue;
                }
                catch (OperationCanceledException ex) when (!stoppingToken.IsCancellationRequested)
                {
                    Trace.TraceError("AETHER Zentralverwaltung: {0}", ex);
                    _statusChanged(DesktopUiText.Format("ManagerClient.Timeout", ex.Message));
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or
                    InvalidDataException or JsonException or CryptographicException or InvalidOperationException or
                    TimeoutException or System.ComponentModel.Win32Exception)
                {
                    Trace.TraceError("AETHER Zentralverwaltung: {0}", ex);
                    _statusChanged(DesktopUiText.Format("ManagerClient.Failure", ex.Message));
                }
                finally
                {
                    lock (_sync)
                        if (ReferenceEquals(_activeCycle, cycle))
                            _activeCycle = null;
                }

                await _wake.WaitAsync(retryAfter, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private CockpitSettings CurrentSettings()
    {
        lock (_sync)
            return _settings;
    }

    internal static string NonApprovedStatus(string? state) => state switch
    {
        "pending" => DesktopUiText.Get("ManagerClient.Pending"),
        "revoked" => DesktopUiText.Get("ManagerClient.Revoked"),
        _ => DesktopUiText.Format("ManagerClient.UnknownState", state ?? DesktopUiText.Get("ManagerClient.MissingState"))
    };

    private async Task<DeviceStatus> GetDeviceStatusAsync(Uri baseUri, string token,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, "api/v1/device"));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        await _clientGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<DeviceStatus>(JsonOptions, cancellationToken)
                .ConfigureAwait(false) ?? throw new InvalidDataException(DesktopUiText.Get("ManagerClient.EmptyStatus"));
        }
        finally { _clientGate.Release(); }
    }

    private async Task SubmitDiagnosticReportAsync(Uri baseUri, string token,
        CancellationToken cancellationToken)
    {
        var snapshotJson = await CommandRunner.PowerShellAsync(DiagnosticAssistants.CollectionScript, cancellationToken);
        var report = DiagnosticAssistants.Analyze(DiagnosticAssistants.Parse(snapshotJson));
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "api/v1/reports"))
        {
            Content = JsonContent.Create(new ReportRequest(report.CapturedAt,
                JsonSerializer.SerializeToElement(report, JsonOptions)), options: JsonOptions)
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        await _clientGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
        }
        finally { _clientGate.Release(); }
    }

    private async Task SubmitPendingHealthCasesAsync(Uri baseUri, string token, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var delivery in await _healthQueue.PendingAsync(cancellationToken).ConfigureAwait(false))
        {
            if (delivery.NextAttemptAt is { } next && next > now) continue;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "api/v1/health-cases"))
                {
                    Content = JsonContent.Create(new
                    {
                        deliveryKey = delivery.DeliveryKey,
                        caseId = delivery.CaseId,
                        capturedAt = delivery.QueuedAt,
                        category = delivery.Category,
                        severity = delivery.Severity,
                        payload = JsonDocument.Parse(delivery.Payload).RootElement.Clone()
                    }, options: JsonOptions)
                };
                request.Headers.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
                await _clientGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                }
                finally { _clientGate.Release(); }
                await _healthQueue.MarkAttemptAsync(delivery.DeliveryKey, true, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or JsonException)
            {
                Trace.TraceWarning("AETHER Health-Fallübertragung wird begrenzt später erneut versucht: {0}", ex);
                await _healthQueue.MarkAttemptAsync(delivery.DeliveryKey, false, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private static Uri NormalizeServerUrl(string serverUrl)
    {
        if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 ||
            uri.AbsolutePath != "/" || (!uri.IsLoopback && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException(DesktopUiText.Get("ManagerClient.InvalidUrl"));
        return new Uri(uri.AbsoluteUri.EndsWith('/') ? uri.AbsoluteUri : uri.AbsoluteUri + "/", UriKind.Absolute);
    }

    private static TimeSpan Min(TimeSpan first, TimeSpan second) =>
        first < second ? first : second;

    private static string TokenPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AetherCockpit", "Manager", "device-token.bin");

    private static async Task<string?> LoadTokenAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(TokenPath))
            return null;
        var protectedBytes = await File.ReadAllBytesAsync(TokenPath, cancellationToken);
        var clearBytes = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
        return Encoding.UTF8.GetString(clearBytes);
    }

    private static async Task SaveTokenAsync(string token, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(TokenPath)!;
        Directory.CreateDirectory(directory);
        var protectedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(token), Entropy, DataProtectionScope.CurrentUser);
        var temporaryPath = TokenPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporaryPath, protectedBytes, cancellationToken);
            File.Move(temporaryPath, TokenPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private sealed record EnrollmentRequest(string Code, string MachineName, string CockpitVersion);
    private sealed record EnrollmentResponse(Guid DeviceId, string State, string DeviceToken);
    private sealed record DeviceStatus(Guid Id, string MachineName, string CockpitVersion, string State,
        DateTimeOffset EnrolledAt, DateTimeOffset? LastReportAt);
    private sealed record ReportRequest(DateTimeOffset CapturedAt, JsonElement Report);

    private HttpClient CreateClient() => new(_handlerFactory(), disposeHandler: true)
    {
        Timeout = TimeSpan.FromMinutes(2)
    };

    private static HttpMessageHandler CreateHandler() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1)
    };

    private void Wake()
    {
        lock (_sync)
        {
            if (_disposed) return;
            try { _wake.Release(); }
            catch (SemaphoreFullException) { }
        }
    }
}

internal sealed record EnrollmentResult(Guid DeviceId, string State);
internal sealed record ManagerConnectionRecoveryResult(bool Connected, string? ServerState,
    string Detail, DateTimeOffset CheckedAt);
internal sealed record ManagerConnectionProbeResult(bool Enabled, bool Reachable, bool ConnectionFailure,
    string? ServerState, string Detail, DateTimeOffset CheckedAt);
