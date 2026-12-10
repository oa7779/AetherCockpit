using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SystemCockpit.Services;

public enum AetherDesignVariant { SynthwaveHorizon, NeonGrid, OutrunMainboard }

[Flags]
public enum AetherDesignComponent { None = 0, Wallpaper = 1, ColorMode = 2 }

public enum AetherDesignColorMode { Dark, Light }
public enum AetherDesignConsent { None, Confirmed }

public sealed record AetherDesignInfo(
    AetherDesignVariant Variant, string Id, string DisplayName, string Description, uint PreviewAccentRgb,
    AetherDesignColorMode? ColorMode)
{
    public AetherDesignComponent Components => AetherDesignComponent.Wallpaper |
        (ColorMode.HasValue ? AetherDesignComponent.ColorMode : AetherDesignComponent.None);
}

public readonly record struct AetherDesignSelection(
    AetherDesignVariant Variant, AetherDesignComponent Components,
    AetherDesignColorMode? ColorMode = null);
public sealed record AetherDesignPreview(AetherDesignInfo Design, AetherDesignComponent Selected, bool HasBundledWallpaper);
public sealed record AetherDesignPrototype(string FileName, ReadOnlyMemory<byte> Content);

/// <summary>Optional design metadata and in-memory export. No file paths or OS settings are accepted.</summary>
public sealed class AetherDesignPackages
{
    private const int MaxAssetBytes = 8 * 1024 * 1024;
    private const string WallpaperEntry = @"DesktopBackground\Wallpaper.png";
    private const string ResourcePrefix = "SystemCockpit.Assets.DesignPackages.4K.aether-";
    private static readonly uint[] PngCrcTable = CreateCrcTable();
    private static readonly IReadOnlyDictionary<AetherDesignVariant, AetherDesignInfo> Designs =
        new AetherDesignInfo[]
        {
            new(AetherDesignVariant.SynthwaveHorizon, "synthwave-horizon",
                "AETHER Synthwave Horizon", "Klassischer Neon-Horizont, Wireframe-Berge und ruhige Iconflächen.",
                0x24FFE3, AetherDesignColorMode.Dark),
            new(AetherDesignVariant.NeonGrid, "neon-grid",
                "AETHER Neon Grid", "Minimaler Nachtraum mit präzisem Cyan-/Magenta-Raster und viel Negativraum.",
                0xF56AFF, AetherDesignColorMode.Dark),
            new(AetherDesignVariant.OutrunMainboard, "outrun-mainboard",
                "AETHER Outrun Mainboard", "Synthwave-Landschaft mit abstrakten Leiterbahnen, die in das Raster übergehen.",
                0xA855FF, AetherDesignColorMode.Dark)
        }.ToDictionary(design => design.Variant);

    public static IReadOnlyList<AetherDesignInfo> Catalog { get; } = Array.AsReadOnly(Designs.Values.ToArray());

    private readonly Func<string, Stream?> _openResource;

    public AetherDesignPackages()
        : this(OpenBundledResource) { }

    internal AetherDesignPackages(Func<string, Stream?> openResource) => _openResource = openResource;

    internal Stream? OpenPreviewResource(AetherDesignSelection selection) =>
        _openResource(ResourceName(Validate(selection)));

    public static AetherDesignSelection Select(AetherDesignVariant variant, AetherDesignComponent components,
        AetherDesignColorMode? colorMode = null)
    {
        var selection = new AetherDesignSelection(variant, components, colorMode);
        Validate(selection);
        return selection;
    }

    /// <summary>Removes selected components from a draft. It never uninstalls or deletes anything.</summary>
    public static AetherDesignSelection Remove(AetherDesignSelection selection, AetherDesignComponent components)
    {
        Validate(selection);
        if (components == AetherDesignComponent.None || (components & selection.Components) != components)
            throw new ArgumentException("Only selected components can be removed.", nameof(components));
        return selection with
        {
            Components = selection.Components & ~components,
            ColorMode = components.HasFlag(AetherDesignComponent.ColorMode) ? null : selection.ColorMode
        };
    }

    public AetherDesignPreview Preview(AetherDesignSelection selection)
    {
        var design = Validate(selection);
        using var resource = _openResource(ResourceName(design));
        return new(design, selection.Components, resource is not null);
    }

    /// <summary>Builds a CAB prototype; this method never saves, opens or installs it.</summary>
    public AetherDesignPrototype CreatePrototype(AetherDesignSelection selection)
    {
        var design = Validate(selection);
        if (selection.Components != AetherDesignComponent.Wallpaper)
            throw new ArgumentException("Prototype export requires a wallpaper-only selection.", nameof(selection));

        var wallpaper = ReadWallpaper(design);
        var theme = Encoding.ASCII.GetBytes(
            $"[Theme]\r\nDisplayName={design.DisplayName}\r\n\r\n" +
            $"[Control Panel\\Desktop]\r\nWallpaper={WallpaperEntry}\r\nTileWallpaper=0\r\nWallpaperStyle=10\r\n\r\n" +
            "[VisualStyles]\r\n\r\n[MasterThemeSelector]\r\nMTSM=DABJDKT\r\n");
        return new($"aether-{design.Id}.deskthemepack",
            BuildCabinet($"aether-{design.Id}.theme", theme, wallpaper));
    }

    internal AetherDesignChange Prepare(AetherDesignSelection selection)
    {
        var design = Validate(selection);
        if (selection.Components == AetherDesignComponent.None)
            throw new ArgumentException("Select at least one component.", nameof(selection));
        return new(
            selection.Components.HasFlag(AetherDesignComponent.Wallpaper)
                ? (ReadOnlyMemory<byte>)ReadWallpaper(design) : (ReadOnlyMemory<byte>?)null,
            selection.Components.HasFlag(AetherDesignComponent.ColorMode)
                ? selection.ColorMode ?? design.ColorMode : null);
    }

    private static AetherDesignInfo Validate(AetherDesignSelection selection)
    {
        if (!Designs.TryGetValue(selection.Variant, out var design))
            throw new ArgumentOutOfRangeException(nameof(selection), "Unknown design variant.");
        if ((selection.Components & ~design.Components) != 0)
            throw new ArgumentOutOfRangeException(nameof(selection), "Unsupported design component.");
        if (!selection.Components.HasFlag(AetherDesignComponent.ColorMode) && selection.ColorMode.HasValue)
            throw new ArgumentOutOfRangeException(nameof(selection), "A color mode requires the color component.");
        return design;
    }

    // Both resource and archive names come from fixed catalog IDs, not user input.
    private static string ResourceName(AetherDesignInfo design) => $"{ResourcePrefix}{design.Id}-4k.png";

    private static Stream? OpenBundledResource(string name)
    {
        var manifest = typeof(AetherDesignPackages).Assembly.GetManifestResourceStream(name);
        if (manifest is not null) return manifest;
        if (!name.StartsWith(ResourcePrefix, StringComparison.Ordinal)) return null;
        var fileName = name[ResourcePrefix.Length..];
        try
        {
            return Application.GetResourceStream(new Uri(
                $"/SystemCockpit;component/Assets/DesignPackages/4K/aether-{fileName}", UriKind.Relative))?.Stream;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private byte[] ReadWallpaper(AetherDesignInfo design)
    {
        using var resource = _openResource(ResourceName(design))
            ?? throw new InvalidOperationException($"No bundled wallpaper for {design.DisplayName}.");
        using var buffer = new MemoryStream();
        Span<byte> block = stackalloc byte[8192];
        int read;
        while ((read = resource.Read(block)) != 0)
        {
            if (buffer.Length + read > MaxAssetBytes)
                throw new InvalidDataException("Bundled wallpaper exceeds the size limit.");
            buffer.Write(block[..read]);
        }

        var bytes = buffer.ToArray();
        ValidatePng(bytes);
        buffer.Position = 0;
        try
        {
            var decoder = new PngBitmapDecoder(buffer, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            if (decoder.Frames.Count != 1)
                throw new InvalidDataException("Bundled wallpaper must be a single PNG image.");
            if (decoder.Frames[0].PixelWidth != 3840 || decoder.Frames[0].PixelHeight != 2160)
                throw new InvalidDataException("Freigegebenes AETHER-Wallpaper muss 3840x2160 sein.");
            var pixels = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
            int stride = checked(pixels.PixelWidth * 4);
            pixels.CopyPixels(new byte[checked(stride * pixels.PixelHeight)], stride, 0);
        }
        catch (Exception ex) when (ex is FileFormatException or NotSupportedException or ArgumentException or
            InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            throw new InvalidDataException("Bundled wallpaper could not be decoded.", ex);
        }
        return bytes;
    }

    private static void ValidatePng(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (bytes.StartsWith(signature))
        {
            bytes = bytes[signature.Length..];
            bool header = false, image = false;
            while (bytes.Length >= 12)
            {
                uint length = BinaryPrimitives.ReadUInt32BigEndian(bytes);
                if (length > bytes.Length - 12) break;
                var typeAndData = bytes.Slice(4, 4 + (int)length);
                uint crc = uint.MaxValue;
                foreach (byte value in typeAndData)
                    crc = PngCrcTable[(byte)(crc ^ value)] ^ (crc >> 8);
                bytes = bytes[(4 + typeAndData.Length)..];
                if (~crc != BinaryPrimitives.ReadUInt32BigEndian(bytes)) break;
                bytes = bytes[4..];

                var type = typeAndData[..4];
                if (!header)
                {
                    if (!type.SequenceEqual("IHDR"u8) || length != 13) break;
                    uint width = BinaryPrimitives.ReadUInt32BigEndian(typeAndData[4..]);
                    uint height = BinaryPrimitives.ReadUInt32BigEndian(typeAndData[8..]);
                    if (width is 0 or > 8192 || height is 0 or > 8192 || width * height > 16_777_216)
                        break;
                    header = true;
                }
                else if (type.SequenceEqual("IHDR"u8) || type.SequenceEqual("acTL"u8) ||
                    type.SequenceEqual("fcTL"u8) || type.SequenceEqual("fdAT"u8))
                    break;
                else if (type.SequenceEqual("IDAT"u8) && length > 0)
                    image = true;
                else if (type.SequenceEqual("IEND"u8))
                {
                    if (image && length == 0 && bytes.IsEmpty) return;
                    break;
                }
            }
        }
        throw new InvalidDataException("Bundled wallpaper must be a bounded, single PNG without trailing data.");
    }

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint crc = i;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) == 1 ? 0xEDB88320u : 0u);
            table[i] = crc;
        }
        return table;
    }

    private static byte[] BuildCabinet(string themeName, byte[] theme, byte[] wallpaper)
    {
        // One folder, two fixed-name files and uncompressed CFDATA blocks (32 KiB max).
        const int fileTableOffset = 36 + 8;
        const int blockSize = 32768;
        int dataOffset = fileTableOffset + (16 + themeName.Length + 1) + (16 + WallpaperEntry.Length + 1);
        byte[] payload = [.. theme, .. wallpaper];
        int blocks = (payload.Length + blockSize - 1) / blockSize;
        int size = dataOffset + blocks * 8 + payload.Length;
        using var output = new MemoryStream(size);
        using var writer = new BinaryWriter(output);
        writer.Write("MSCF"u8);
        writer.Write(0);
        writer.Write(size);
        writer.Write(0);
        writer.Write(fileTableOffset);
        writer.Write(0);
        writer.Write((byte)3); // minor version
        writer.Write((byte)1); // major version
        writer.Write((ushort)1); // folders
        writer.Write((ushort)2); // files
        writer.Write((ushort)0); // flags
        writer.Write((ushort)0); // set ID
        writer.Write((ushort)0); // cabinet index
        writer.Write(dataOffset);
        writer.Write((ushort)blocks);
        writer.Write((ushort)0); // compression: none
        WriteFile(themeName, theme.Length, 0);
        WriteFile(WallpaperEntry, wallpaper.Length, theme.Length);
        for (int offset = 0; offset < payload.Length; offset += blockSize)
        {
            ushort count = (ushort)Math.Min(blockSize, payload.Length - offset);
            writer.Write(0); // checksum omitted
            writer.Write(count);
            writer.Write(count);
            writer.Write(payload.AsSpan(offset, count));
        }
        return output.ToArray();

        void WriteFile(string name, int length, int offset)
        {
            writer.Write(length);
            writer.Write(offset);
            writer.Write((ushort)0); // folder index
            writer.Write((ushort)33); // DOS date: 1980-01-01
            writer.Write((ushort)0); // DOS time: 00:00
            writer.Write((ushort)0x20); // archive attribute
            writer.Write(Encoding.ASCII.GetBytes(name));
            writer.Write((byte)0);
        }
    }
}

public sealed record AetherDesignChange(ReadOnlyMemory<byte>? WallpaperPng, AetherDesignColorMode? ColorMode);
public sealed record AetherDesignCheckpoint<TState>(AetherDesignSelection Selection, TState PriorState) where TState : class;

/// <summary>A trusted host adapter; capture must return a detached snapshot and restore only the indicated components.</summary>
public interface IAetherDesignDesktop<TState> where TState : class
{
    TState Capture(AetherDesignComponent components);
    void Apply(AetherDesignChange change);
    void Restore(AetherDesignComponent components, TState priorState);
}

/// <summary>One reversible application at a time, owned by a single host UI thread. No OS adapter is included.</summary>
public sealed class AetherDesignSession<TState>(
    AetherDesignPackages packages, IAetherDesignDesktop<TState> desktop) where TState : class
{
    private readonly AetherDesignPackages _packages = packages ?? throw new ArgumentNullException(nameof(packages));
    private readonly IAetherDesignDesktop<TState> _desktop = desktop ?? throw new ArgumentNullException(nameof(desktop));
    private bool _busy;

    public AetherDesignCheckpoint<TState>? Checkpoint { get; private set; }

    public void Apply(AetherDesignSelection selection, AetherDesignConsent consent)
    {
        DemandConsent(consent);
        if (Checkpoint is not null)
            throw new InvalidOperationException("Restore the prior desktop state before applying another design.");

        _busy = true;
        try
        {
            var change = _packages.Prepare(selection);
            var prior = _desktop.Capture(selection.Components)
                ?? throw new InvalidOperationException("The desktop adapter did not capture a restorable state.");
            // Keep the checkpoint even if the adapter partially applies and then throws.
            Checkpoint = new(selection, prior);
            _desktop.Apply(change);
        }
        finally { _busy = false; }
    }

    public bool Restore(AetherDesignConsent consent)
    {
        DemandConsent(consent);
        if (Checkpoint is not { } checkpoint) return false;

        _busy = true;
        try
        {
            _desktop.Restore(checkpoint.Selection.Components, checkpoint.PriorState);
            Checkpoint = null;
            return true;
        }
        finally { _busy = false; }
    }

    private void DemandConsent(AetherDesignConsent consent)
    {
        if (consent != AetherDesignConsent.Confirmed)
            throw new InvalidOperationException("Explicit desktop change confirmation is required.");
        if (_busy)
            throw new InvalidOperationException("A desktop change is already in progress.");
    }
}
