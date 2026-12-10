using System.Globalization;

namespace SystemCockpit.Services;

internal enum StorageMonitoringDisposition
{
    Disabled,
    ActiveMassStorage,
    PassiveInventoryOnly,
    Unknown
}

internal enum StorageMonitoringMode
{
    Automatic,
    InternalMassStorageOnly,
    Disabled
}

internal sealed record StorageDeviceDescriptor(
    string? BusType = null,
    string? MediaType = null,
    string? DeviceType = null,
    string? DriveType = null,
    string? PnpClass = null,
    string? InterfaceType = null,
    bool? Removable = null);

internal static class StorageDevicePolicy
{
    internal static StorageMonitoringMode ParseMode(string? value) => value switch
    {
        "internal" => StorageMonitoringMode.InternalMassStorageOnly,
        "disabled" => StorageMonitoringMode.Disabled,
        _ => StorageMonitoringMode.Automatic
    };

    internal static StorageMonitoringDisposition Classify(StorageDeviceDescriptor device,
        StorageMonitoringMode mode = StorageMonitoringMode.Automatic)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (mode == StorageMonitoringMode.Disabled)
            return StorageMonitoringDisposition.Disabled;

        var values = new[]
        {
            device.BusType, device.MediaType, device.DeviceType, device.DriveType,
            device.PnpClass, device.InterfaceType
        };
        if (values.Any(IsOptical) || device.DriveType is not null &&
            int.TryParse(device.DriveType, NumberStyles.Integer, CultureInfo.InvariantCulture, out var driveType) &&
            driveType == 5)
            return StorageMonitoringDisposition.PassiveInventoryOnly;

        var withoutMedium = values.Any(value => Contains(value, "No Media", "NoMedia", "CardReader",
            "Memory Card", "Floppy"));
        if (withoutMedium || device.Removable == true && !IsKnownMassStorageMedia(device.MediaType))
            return StorageMonitoringDisposition.PassiveInventoryOnly;

        if (!IsKnownMassStorageMedia(device.MediaType))
            return StorageMonitoringDisposition.Unknown;
        if (!IsSupportedBus(device.BusType, device.InterfaceType))
            return StorageMonitoringDisposition.Unknown;
        if (mode == StorageMonitoringMode.InternalMassStorageOnly &&
            (IsUsb(device.BusType, device.InterfaceType) || device.Removable == true))
            return StorageMonitoringDisposition.PassiveInventoryOnly;
        return StorageMonitoringDisposition.ActiveMassStorage;
    }

    internal static StorageDeviceDescriptor FromDictionary(IReadOnlyDictionary<string, string> fields) =>
        new(fields.GetValueOrDefault("BusType"), fields.GetValueOrDefault("MediaType"),
            fields.GetValueOrDefault("DeviceType"), fields.GetValueOrDefault("DriveType"),
            fields.GetValueOrDefault("PnpClass"), fields.GetValueOrDefault("InterfaceType"),
            bool.TryParse(fields.GetValueOrDefault("Removable"), out var removable) ? removable : null);

    private static bool IsKnownMassStorageMedia(string? value) =>
        value is not null && (NormalizedNumber(value) is 3 or 4 or 5 ||
            Contains(value, "HDD", "SSD", "Hard Disk", "Solid State"));

    private static bool IsSupportedBus(string? bus, string? transport)
    {
        var value = string.Join(" ", bus, transport);
        return NormalizedNumber(bus) is 7 or 9 or 10 or 11 or 17 ||
            Contains(value, "NVMe", "SATA", "SAS", "SCSI", "USB", "UASP");
    }

    private static bool IsUsb(string? bus, string? transport) =>
        NormalizedNumber(bus) == 7 || Contains(string.Join(" ", bus, transport), "USB", "UASP");

    private static bool IsOptical(string? value) =>
        Contains(value, "CDROM", "CD-ROM", "CD DVD", "DVD", "Blu-Ray", "BluRay", "Optical", "ATAPI");

    private static int? NormalizedNumber(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static bool Contains(string? value, params string[] fragments) =>
        value is not null && fragments.Any(fragment =>
            value.Contains(fragment, StringComparison.OrdinalIgnoreCase));
}
