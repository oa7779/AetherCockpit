using System.Globalization;
using System.IO;
using SystemCockpit.Services;

internal static class AetherLocalGermanSpeechTests
{
    internal static async Task<int> RealPlaybackAsync()
    {
        using var voices = new System.Speech.Synthesis.SpeechSynthesizer();
        var german = voices.GetInstalledVoices().Where(voice =>
            voice.Enabled && AetherWindowsGermanSpeechOutput.IsGermanVoice(voice.VoiceInfo.Culture))
            .Select(voice => voice.VoiceInfo.Name).ToArray();
        if (german.Length == 0) throw new InvalidOperationException("Keine deutsche Windows-Stimme verfügbar.");
        Console.WriteLine("Deutsche Stimmen: " + string.Join(", ", german));
        using var output = new AetherWindowsGermanSpeechOutput();
        using var cancel = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        output.Started += (_, _) => started.TrySetResult();
        var playback = output.SpeakAsync(
            "Dies ist ein kurzer lokaler Test der AETHER Sprachausgabe. " +
            "Die Wiedergabe wird anschließend kontrolliert gestoppt. " +
            "Es werden keine Modellanfragen durchgeführt.", cancel.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            float? peak = null;
            for (var index = 0; index < 15 && !playback.IsCompleted; index++)
            {
                var sample = AudioTopology.ReadOwnPlaybackPeak();
                if (sample.HasValue) peak = Math.Max(peak ?? 0, sample.Value);
                await Task.Delay(100).ConfigureAwait(false);
            }
            if (peak is null or <= 0)
                throw new InvalidOperationException("Keine tatsächliche Wiedergabeaktivität in der eigenen Audiositzung gemessen.");
            Console.WriteLine($"Gemessener Spitzenpegel der eigenen Audiositzung: {peak:F3}");
            cancel.Cancel();
            try { await playback.ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                Console.WriteLine("Lokale Wiedergabe kontrolliert abgebrochen.");
                return 3;
            }
            throw new InvalidOperationException("Die Testwiedergabe war vor dem Stopp bereits beendet.");
        }
        finally
        {
            cancel.Cancel();
            try { await playback.ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        }
    }

    private sealed class FakeSpeechOutput : IAetherGermanSpeechOutput
    {
        public event EventHandler? Started { add { } remove { } }
        internal int Calls { get; private set; }
        internal string? SpokenText { get; private set; }
        public Task SpeakAsync(string text, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls++;
            SpokenText = text;
            return Task.CompletedTask;
        }
        public void Dispose() { }
    }

    internal static int Run()
    {
        var assertions = 0;
        void Check(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new InvalidDataException("Local German speech contract: " + message);
        }

        Check(!new CockpitSettings().LocalGermanSpeechEnabled &&
            new CockpitSettings().AetherPresencePreset == "core",
            "Speech must default off and the standard presence preset must remain the default.");
        Check(AetherWindowsGermanSpeechOutput.IsGermanVoice(CultureInfo.GetCultureInfo("de-DE")) &&
            AetherWindowsGermanSpeechOutput.IsGermanVoice(CultureInfo.GetCultureInfo("de-AT")) &&
            !AetherWindowsGermanSpeechOutput.IsGermanVoice(CultureInfo.GetCultureInfo("en-US")),
            "Only German Windows voices may be selected.");

        var output = new FakeSpeechOutput();
        var controller = new AetherLocalSpeechController(output);
        var disabledRejected = false;
        try
        {
            controller.SpeakVisibleAnswerAsync(false, "Nicht sprechen.", CancellationToken.None)
                .GetAwaiter().GetResult();
        }
        catch (InvalidOperationException)
        {
            disabledRejected = true;
        }
        Check(disabledRejected && output.Calls == 0,
            "Disabled speech must never reach the local output.");
        const string visibleAnswer = "Die lokale Antwort bleibt auf dem Gerät.";
        controller.SpeakVisibleAnswerAsync(true, visibleAnswer, CancellationToken.None)
            .GetAwaiter().GetResult();
        Check(output.Calls == 1 && output.SpokenText == visibleAnswer,
            "Explicit speech must use only the supplied visible product answer.");

        foreach (var invalid in new[] { "", " \r\n " })
        {
            try
            {
                controller.SpeakVisibleAnswerAsync(true, invalid, CancellationToken.None)
                    .GetAwaiter().GetResult();
                throw new InvalidOperationException("Empty speech input was accepted.");
            }
            catch (ArgumentException)
            {
                Check(output.Calls == 1, "Invalid speech text must not reach the output.");
            }
        }
        try
        {
            controller.SpeakVisibleAnswerAsync(true, new string('x', 20_001), CancellationToken.None)
                .GetAwaiter().GetResult();
            throw new InvalidOperationException("Oversized speech input was accepted.");
        }
        catch (ArgumentException)
        {
            Check(output.Calls == 1, "Oversized speech text must not reach the output.");
        }
        return assertions;
    }
}
