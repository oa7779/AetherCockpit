using System.Speech.Synthesis;

namespace SystemCockpit.Services;

internal interface IAetherGermanSpeechOutput : IDisposable
{
    event EventHandler? Started;
    Task SpeakAsync(string text, CancellationToken token);
}

internal sealed class AetherLocalSpeechController(IAetherGermanSpeechOutput output)
{
    internal Task SpeakVisibleAnswerAsync(bool enabled, string answer, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!enabled)
            throw new InvalidOperationException("Lokale Sprachausgabe ist in den Einstellungen deaktiviert.");
        if (string.IsNullOrWhiteSpace(answer))
            throw new ArgumentException("Es gibt keine sichtbare Antwort zum Vorlesen.", nameof(answer));
        if (answer.Length > 20_000)
            throw new ArgumentException("Die sichtbare Antwort überschreitet das Vorleselimit.", nameof(answer));
        token.ThrowIfCancellationRequested();
        return output.SpeakAsync(answer, token);
    }
}

internal sealed class AetherWindowsGermanSpeechOutput : IAetherGermanSpeechOutput
{
    private readonly SpeechSynthesizer _synthesizer = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;
    public event EventHandler? Started;

    public async Task SpeakAsync(string text, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("AETHER verwendet die lokale Windows-Sprachsynthese.");

        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var voice = _synthesizer.GetInstalledVoices()
                .Where(item => item.Enabled && IsGermanVoice(item.VoiceInfo.Culture))
                .OrderBy(item => item.VoiceInfo.Culture.Name.Equals("de-DE", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .FirstOrDefault();
            if (voice is null)
                throw new NotSupportedException("Es ist keine aktivierte deutsche Windows-Stimme installiert.");

            _synthesizer.SelectVoice(voice.VoiceInfo.Name);
            _synthesizer.SetOutputToDefaultAudioDevice();
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<SpeakCompletedEventArgs> handler = (_, args) =>
            {
                if (args.Error is not null) completion.TrySetException(args.Error);
                else if (args.Cancelled) completion.TrySetCanceled(token);
                else completion.TrySetResult(true);
            };
            _synthesizer.SpeakCompleted += handler;
            EventHandler<SpeakStartedEventArgs> started = (_, _) => Started?.Invoke(this, EventArgs.Empty);
            _synthesizer.SpeakStarted += started;
            try
            {
                using var cancellation = token.Register(_synthesizer.SpeakAsyncCancelAll);
                _synthesizer.SpeakAsync(text);
                await completion.Task.WaitAsync(token).ConfigureAwait(false);
            }
            finally
            {
                _synthesizer.SpeakCompleted -= handler;
                _synthesizer.SpeakStarted -= started;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _synthesizer.SpeakAsyncCancelAll();
        _synthesizer.Dispose();
        _gate.Dispose();
    }

    internal static bool IsGermanVoice(System.Globalization.CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return culture.TwoLetterISOLanguageName.Equals("de", StringComparison.OrdinalIgnoreCase);
    }
}
