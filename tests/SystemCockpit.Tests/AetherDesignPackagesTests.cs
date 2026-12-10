using System.IO;
using System.Text;
using System.Windows;
using SystemCockpit.Services;
using static SystemCockpit.Services.AetherDesignComponent;
using static SystemCockpit.Services.AetherDesignVariant;

internal static class AetherDesignPackagesTests
{
    internal static int Run()
    {
        int checks = 0;
        var emptyBundle = new AetherDesignPackages(_ => null);
        var desktop = new Desktop();
        var session = new AetherDesignSession<DesktopState>(emptyBundle, desktop);
        var both = AetherDesignPackages.Select(SynthwaveHorizon, Wallpaper | ColorMode, AetherDesignColorMode.Light);
        var colorsOnly = AetherDesignPackages.Remove(both, Wallpaper);
        var noSelection = AetherDesignPackages.Remove(colorsOnly, ColorMode);

        Check(AetherDesignPackages.Catalog.Select(x => x.Variant).ToHashSet().SetEquals(
            [SynthwaveHorizon, NeonGrid, OutrunMainboard]), "Exact approved product family");
        var preview = emptyBundle.Preview(both);
        Check(preview.Selected == both.Components && preview.Design.ColorMode == AetherDesignColorMode.Dark &&
            !preview.HasBundledWallpaper, "Preview shows exact selection and missing art");
        Check(emptyBundle.Preview(AetherDesignPackages.Select(NeonGrid, Wallpaper)).Design.ColorMode is
            AetherDesignColorMode.Dark, "Neon Grid recommends dark mode without forcing application");
        var unsupportedWindows = AetherWindowsDesignCapabilities.FromBuild(26199, true, true, true);
        var referenceWindows = AetherWindowsDesignCapabilities.FromBuild(
            AetherWindowsDesignCapabilities.Windows1125H2Build, true, true, true);
        Check(!unsupportedWindows.Windows1125H2OrLater &&
            !unsupportedWindows.WallpaperAvailable && !unsupportedWindows.ColorModeAvailable,
            "Windows releases before 11 25H2 do not offer the new design apply contract");
        Check(referenceWindows.Windows1125H2OrLater && referenceWindows.Allows(Wallpaper | ColorMode) &&
            referenceWindows.ScreensaverInstalled && referenceWindows.RollbackAvailable,
            "Windows 11 25H2 reference enables supported personalization capabilities");
        Check(!WindowsDesignCapabilityDetector.Read(false, 26200, "missing", true, true).WallpaperAvailable,
            "Non-Windows hosts never advertise Windows personalization capabilities");
        Check(!AetherWindowsDesignCapabilities.FromBuild(27000, true, false, true).WallpaperAvailable &&
            AetherWindowsDesignCapabilities.FromBuild(27000, true, false, true).ColorModeAvailable,
            "Later Windows builds use independent feature capability checks");
        Reject<ArgumentException>(() => AetherDesignPackages.Remove(colorsOnly, Wallpaper));
        Reject<ArgumentException>(() => AetherDesignPackages.Remove(both, None));
        Reject<ArgumentException>(() => AetherDesignPackages.Remove(both, (AetherDesignComponent)4));
        Reject<ArgumentOutOfRangeException>(() => AetherDesignPackages.Select((AetherDesignVariant)99, Wallpaper));
        Reject<ArgumentOutOfRangeException>(() => AetherDesignPackages.Select((AetherDesignVariant)99, ColorMode));
        Reject<ArgumentOutOfRangeException>(() => AetherDesignPackages.Select(NeonGrid, Wallpaper, AetherDesignColorMode.Dark));
        Reject<ArgumentOutOfRangeException>(() => emptyBundle.Preview(new(OutrunMainboard, (AetherDesignComponent)4)));
        Reject<InvalidOperationException>(() => session.Apply(colorsOnly, AetherDesignConsent.None));
        Reject<InvalidOperationException>(() => session.Apply(colorsOnly, (AetherDesignConsent)2));
        Reject<InvalidOperationException>(() => session.Restore(AetherDesignConsent.None));
        Reject<ArgumentException>(() => session.Apply(noSelection, AetherDesignConsent.Confirmed));
        Reject<InvalidOperationException>(() => session.Apply(both, AetherDesignConsent.Confirmed));
        Check(session.Checkpoint is null && desktop.State == Desktop.Original && desktop.Calls.Count == 0,
            "Preview, selection, removal, denied apply and missing art never call the desktop");

        session.Apply(colorsOnly, AetherDesignConsent.Confirmed);
        Check(session.Checkpoint is { PriorState: var prior } && prior == Desktop.Original &&
            desktop.State == Desktop.Original with { Color = AetherDesignColorMode.Light },
            "Explicit apply captures the prior record and changes only the chosen component");
        Reject<InvalidOperationException>(() => session.Apply(colorsOnly, AetherDesignConsent.Confirmed));
        Reject<InvalidOperationException>(() => session.Restore(AetherDesignConsent.None));
        Check(session.Restore(AetherDesignConsent.Confirmed) && desktop.State == Desktop.Original &&
            !session.Restore(AetherDesignConsent.Confirmed) &&
            desktop.Calls.SequenceEqual(["capture:ColorMode", "apply:Light", "restore:ColorMode"]),
            "Restore is explicit, scoped and consumes the checkpoint; no unrelated operation is dispatched");

        desktop.FailApply = true;
        Reject<IOException>(() => session.Apply(colorsOnly, AetherDesignConsent.Confirmed));
        Check(session.Checkpoint?.PriorState == Desktop.Original, "A partial apply retains the checkpoint");
        desktop.FailRestore = true;
        Reject<IOException>(() => session.Restore(AetherDesignConsent.Confirmed));
        Check(session.Checkpoint?.PriorState == Desktop.Original, "Failed restore remains retryable");
        desktop.FailRestore = false;
        Check(session.Restore(AetherDesignConsent.Confirmed) && desktop.State == Desktop.Original, "Restore retry");

        var wallpaper = AetherDesignPackages.Select(SynthwaveHorizon, Wallpaper);
        Reject<ArgumentException>(() => emptyBundle.CreatePrototype(both));
        Reject<InvalidOperationException>(() => emptyBundle.CreatePrototype(wallpaper));
        Reject<InvalidDataException>(() => WithImage("not an image"u8.ToArray()).CreatePrototype(wallpaper));
        Reject<InvalidDataException>(() => WithImage(new byte[8 * 1024 * 1024 + 1]).CreatePrototype(wallpaper));

        using var logo = Application.GetResourceStream(
            new Uri("/SystemCockpit;component/Assets/aether-logo.png", UriKind.Relative))!.Stream;
        using var fixture = new MemoryStream();
        var canonical = System.Windows.Media.Imaging.BitmapFrame.Create(logo);
        var target = new System.Windows.Media.Imaging.RenderTargetBitmap(3840, 2160, 96, 96,
            System.Windows.Media.PixelFormats.Pbgra32);
        var visual = new System.Windows.Media.DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(System.Windows.Media.Brushes.Black, null, new System.Windows.Rect(0, 0, 3840, 2160));
            drawing.DrawImage(canonical, new System.Windows.Rect(1560, 160, 720, 720));
        }
        target.Render(visual);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(target));
        encoder.Save(fixture);
        byte[] image = fixture.ToArray();
        Reject<InvalidDataException>(() => WithImage([.. image, 0x00]).CreatePrototype(wallpaper));
        byte[] corrupted = (byte[])image.Clone();
        corrupted[29] ^= 0x01; // IHDR checksum
        Reject<InvalidDataException>(() => WithImage(corrupted).CreatePrototype(wallpaper));

        int resourceOpens = 0;
        var bundle = new AetherDesignPackages(name =>
        {
            Check(name == "SystemCockpit.Assets.DesignPackages.4K.aether-synthwave-horizon-4k.png",
                "Only the approved 4K catalog resource is opened");
            resourceOpens++;
            return new MemoryStream(image, writable: false);
        });
        Check(bundle.Preview(wallpaper).HasBundledWallpaper, "Preview discovers an embedded asset without applying");
        var export = bundle.CreatePrototype(wallpaper);
        Check(export.FileName == "aether-synthwave-horizon.deskthemepack", "Fixed output basename");
        var files = ReadPrototype(export.Content);
        Check(files.Keys.Order().SequenceEqual(new[] { @"DesktopBackground\Wallpaper.png", "aether-synthwave-horizon.theme" }.Order())
            && files[@"DesktopBackground\Wallpaper.png"].SequenceEqual(image),
            "Archive contains just the exact bundled PNG and a fixed-name .theme; no arbitrary paths");
        string theme = Encoding.ASCII.GetString(files["aether-synthwave-horizon.theme"]);
        Check(theme.Split("\r\n").Where(x => x.StartsWith('[')).SequenceEqual(
            ["[Theme]", @"[Control Panel\Desktop]", "[VisualStyles]", "[MasterThemeSelector]"]) &&
            theme.Contains(@"Wallpaper=DesktopBackground\Wallpaper.png", StringComparison.Ordinal) &&
            !theme.Contains(".exe", StringComparison.OrdinalIgnoreCase),
            "Theme contains no bootloader/BCD/EFI or executable directives, cursors, sounds, lock screen or login settings");

        var imageDesktop = new Desktop();
        var imageSession = new AetherDesignSession<DesktopState>(bundle, imageDesktop);
        int beforeDeniedApply = resourceOpens;
        Reject<InvalidOperationException>(() => imageSession.Apply(wallpaper, AetherDesignConsent.None));
        Check(resourceOpens == beforeDeniedApply && imageDesktop.Calls.Count == 0,
            "Unauthorized apply does not open assets or call the desktop");
        imageSession.Apply(wallpaper, AetherDesignConsent.Confirmed);
        Check(imageDesktop.LastChange?.WallpaperPng is { } png && png.Span.SequenceEqual(image) &&
            imageDesktop.LastChange.ColorMode is null && imageSession.Restore(AetherDesignConsent.Confirmed) &&
            imageDesktop.State == Desktop.Original, "Wallpaper-only apply and restore leave color mode alone");

        var bundled = new AetherDesignPackages();
        foreach (var design in AetherDesignPackages.Catalog)
        {
            var selection = AetherDesignPackages.Select(design.Variant, Wallpaper);
            Check(bundled.Preview(selection).HasBundledWallpaper,
                $"{design.Id} approved 4K availability is represented exactly");
            Check(bundled.CreatePrototype(selection).FileName == $"aether-{design.Id}.deskthemepack",
                $"{design.Id} approved 4K prototype export");
        }
        return checks;

        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            checks++;
        }

        void Reject<TException>(Action action) where TException : Exception
        {
            try { action(); }
            catch (TException) { checks++; return; }
            throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
        }
    }

    private static AetherDesignPackages WithImage(byte[] bytes) => new(_ => new MemoryStream(bytes, writable: false));

    private static Dictionary<string, byte[]> ReadPrototype(ReadOnlyMemory<byte> bytes)
    {
        using var stream = new MemoryStream(bytes.ToArray());
        using var reader = new BinaryReader(stream);
        if (!reader.ReadBytes(4).AsSpan().SequenceEqual("MSCF"u8)) throw new InvalidDataException("Not a CAB");
        stream.Position = 8;
        if (reader.ReadInt32() != bytes.Length) throw new InvalidDataException("CAB size mismatch");
        stream.Position = 16;
        int filesOffset = reader.ReadInt32();
        stream.Position = 26;
        if (reader.ReadUInt16() != 1) throw new InvalidDataException("Expected one folder");
        int fileCount = reader.ReadUInt16();
        stream.Position = 36;
        int dataOffset = reader.ReadInt32();
        int dataBlocks = reader.ReadUInt16();
        if (reader.ReadUInt16() != 0) throw new InvalidDataException("Expected uncompressed cabinet");

        stream.Position = dataOffset;
        using var data = new MemoryStream();
        for (int i = 0; i < dataBlocks; i++)
        {
            reader.ReadUInt32();
            int length = reader.ReadUInt16();
            if (reader.ReadUInt16() != length) throw new InvalidDataException("Invalid block length");
            data.Write(reader.ReadBytes(length));
        }
        var payload = data.ToArray();
        stream.Position = filesOffset;
        var result = new Dictionary<string, byte[]>();
        for (int i = 0; i < fileCount; i++)
        {
            int length = reader.ReadInt32();
            int offset = reader.ReadInt32();
            stream.Position += 8;
            var name = new StringBuilder();
            for (byte value = reader.ReadByte(); value != 0; value = reader.ReadByte()) name.Append((char)value);
            result.Add(name.ToString(), payload.AsSpan(offset, length).ToArray());
        }
        return result;
    }

    private sealed record DesktopState(string Wallpaper, AetherDesignColorMode Color);

    private sealed class Desktop : IAetherDesignDesktop<DesktopState>
    {
        public static DesktopState Original { get; } = new("prior.png", AetherDesignColorMode.Dark);
        public DesktopState State { get; private set; } = Original;
        public List<string> Calls { get; } = [];
        public AetherDesignChange? LastChange { get; private set; }
        public bool FailApply { get; set; }
        public bool FailRestore { get; set; }

        public DesktopState Capture(AetherDesignComponent components)
        {
            Calls.Add($"capture:{components}");
            return State;
        }

        public void Apply(AetherDesignChange change)
        {
            Calls.Add($"apply:{change.ColorMode}");
            LastChange = change;
            State = new(change.WallpaperPng.HasValue ? "applied.png" : State.Wallpaper, change.ColorMode ?? State.Color);
            if (FailApply) throw new IOException("Partial apply");
        }

        public void Restore(AetherDesignComponent components, DesktopState priorState)
        {
            Calls.Add($"restore:{components}");
            if (FailRestore) throw new IOException("Restore failed");
            State = new(components.HasFlag(Wallpaper) ? priorState.Wallpaper : State.Wallpaper,
                components.HasFlag(ColorMode) ? priorState.Color : State.Color);
        }
    }
}
