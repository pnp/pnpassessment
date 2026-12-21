namespace PnP.Scanning.Core.Discovery;

/// <summary>
/// Marks a listed file whose setup path is unknown because its listing did not ask for the property bag. The second,
/// reduced listing of a folder asks only for the identity of its files, so a file found by that listing alone has an
/// empty setup path even when SharePoint serves it from a template. The mark keeps that empty value from reading as
/// "not served from a template".
/// </summary>
internal static class SetupPathEvidence
{
    /// <summary>Names the metadata entry that says whether a listing asked for the property bag of its files.</summary>
    internal const string RequestedKey = "setupPathRequested";

    /// <summary>The error code of a file whose setup path is unknown.</summary>
    internal const string NotReadCode = "setup_path_not_read";

    /// <summary>Explains <see cref="NotReadCode"/> to the person reading the report.</summary>
    internal const string NotReadDetail =
        "The setup path of this file is unknown: the listing that found it did not ask for its property bag, and " +
        "SharePoint serves the file from a template or its customization status is unknown. SetupPath is empty " +
        "because it was not read.";

    /// <summary>Records whether a listing asked for the property bag, as metadata of each file the listing returns.</summary>
    internal static (string Key, string Value) Requested(bool requested) =>
        (RequestedKey, requested ? "true" : "false");

    /// <summary>
    /// Says whether the setup path of a listed file is unknown: its listing did not ask for the property bag, it has no
    /// setup path, and its customization status is not None. A file SharePoint never served from a template has no
    /// setup path, so its empty value is known.
    /// </summary>
    internal static bool Unknown(RawDiscoveryRecord record)
    {
        if (record?.Metadata == null ||
            !record.Metadata.TryGetValue(RequestedKey, out string requested) ||
            requested != "false" ||
            !string.IsNullOrWhiteSpace(record.SetupPath))
            return false;

        string status;
        try
        {
            status = FileCustomizationStatus.Normalize(record.CustomizedPageStatusRaw);
        }
        catch (InvalidDataException)
        {
            status = null;
        }

        return status != "None";
    }
}
