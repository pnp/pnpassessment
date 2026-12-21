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

    /// <summary>Names the metadata entry that says whether a listing asked for ListItemAllFields of its files.</summary>
    internal const string ListItemRequestedKey = "listItemMetadataRequested";

    /// <summary>The error code of a list-owned file whose backing list item ID was omitted by a reduced listing.</summary>
    internal const string ListItemNotReadCode = "list_item_id_not_read";

    /// <summary>The error code recorded when the single-file ListItemAllFields recovery lookup failed.</summary>
    internal const string ListItemLookupFailedCode = "list_item_id_lookup_failed";

    /// <summary>Encodes the exact failure status (Denied, NotReturned, Failed) of an early ListItemAllFields lookup without colons.</summary>
    internal static string LookupFailedCode(string status) =>
        status switch
        {
            "Denied" => "list_item_id_lookup_failed_denied",
            "NotReturned" => "list_item_id_lookup_failed_not_returned",
            _ => ListItemLookupFailedCode,
        };

    /// <summary>Reads back the preserved failure status of an early ListItemAllFields lookup, if one was recorded.</summary>
    internal static bool TryReadLookupFailureStatus(string errorCodes, out string status)
    {
        status = null;
        if (string.IsNullOrWhiteSpace(errorCodes)) return false;
        foreach (string token in errorCodes.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(token, "list_item_id_lookup_failed_denied", StringComparison.Ordinal))
            {
                status = "Denied";
                return true;
            }

            if (string.Equals(token, "list_item_id_lookup_failed_not_returned", StringComparison.Ordinal))
            {
                status = "NotReturned";
                return true;
            }

            if (string.Equals(token, ListItemLookupFailedCode, StringComparison.Ordinal))
            {
                status = "Failed";
                return true;
            }
        }

        return false;
    }

    /// <summary>Explains <see cref="ListItemNotReadCode"/> to the person reading the report.</summary>
    internal const string ListItemNotReadDetail =
        "The reduced listing that found this file did not request ListItemAllFields, so whether it has a backing " +
        "list item was not read.";

    /// <summary>Records whether a listing asked for ListItemAllFields, as metadata of each file the listing returns.</summary>
    internal static (string Key, string Value) ListItemRequested(bool requested) =>
        (ListItemRequestedKey, requested ? "true" : "false");

    /// <summary>
    /// Says whether a list-owned file's backing list item ID was omitted because its listing did not request
    /// ListItemAllFields. Files outside any list (ListId == null) are never flagged.
    /// </summary>
    internal static bool ListItemMetadataOmitted(RawDiscoveryRecord record) =>
        record?.ListId != null &&
        record.ListItemId == null &&
        record.Metadata != null &&
        record.Metadata.TryGetValue(ListItemRequestedKey, out string requested) &&
        requested == "false";

    /// <summary>Checks whether a semicolon-delimited discovery error code list contains the given code.</summary>
    internal static bool HasCode(string errorCodes, string code) =>
        !string.IsNullOrWhiteSpace(errorCodes) &&
        errorCodes.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(code, StringComparer.Ordinal);

    /// <summary>Removes a code from a semicolon-delimited discovery error code list, returning null when none remain.</summary>
    internal static string RemoveCode(string errorCodes, string code)
    {
        if (string.IsNullOrWhiteSpace(errorCodes)) return errorCodes;
        string[] remaining = errorCodes
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(item => !string.Equals(item, code, StringComparison.Ordinal))
            .ToArray();
        return remaining.Length == 0 ? null : string.Join(';', remaining);
    }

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
