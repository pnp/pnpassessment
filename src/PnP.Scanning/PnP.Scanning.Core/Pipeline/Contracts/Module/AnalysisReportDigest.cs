using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Globalization;
using System.Buffers;

namespace PnP.Scanning.Core.Pipeline.Contracts.Module;

/// <summary>Hashes the established report-row JSON representation without buffering or size-limiting escaped payload strings.</summary>
internal static class AnalysisReportDigest
{
    /// <summary>
    /// Compares strings in UTF-8 byte order (identical to SQLite BINARY collation), preventing UTF-16 vs UTF-8
    /// ordering divergence on supplementary-plane Unicode characters (e.g. U+1F600 vs U+F900).
    /// </summary>
    internal static IComparer<string> Utf8Ordinal { get; } = new Utf8OrdinalComparer();

    private sealed class Utf8OrdinalComparer : IComparer<string>
    {
        public int Compare(string x, string y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x == null) return -1;
            if (y == null) return 1;
            // Zero-allocation UTF-8 byte order comparison: Rune.DecodeFromUtf16 maps valid scalars identically
            // to UTF-8 code-point order and normalizes unpaired surrogates to U+FFFD (matching Encoding.UTF8 / SQLite).
            ReadOnlySpan<char> sx = x.AsSpan();
            ReadOnlySpan<char> sy = y.AsSpan();
            int ix = 0;
            int iy = 0;
            while (ix < sx.Length && iy < sy.Length)
            {
                // Fast ASCII / BMP non-surrogate path
                char cx = sx[ix];
                char cy = sy[iy];
                if (cx == cy && !char.IsSurrogate(cx))
                {
                    ix++;
                    iy++;
                    continue;
                }

                Rune.DecodeFromUtf16(sx[ix..], out Rune rx, out int cxLen);
                Rune.DecodeFromUtf16(sy[iy..], out Rune ry, out int cyLen);
                int cmp = rx.Value.CompareTo(ry.Value);
                if (cmp != 0) return cmp;
                ix += cxLen;
                iy += cyLen;
            }

            return (sx.Length - ix).CompareTo(sy.Length - iy);
        }
    }

    /// <summary>Streams the same ordered properties, default JSON escaping and BOM-free UTF-8 bytes used by existing published digests.</summary>
    internal static string Compute(IEnumerable<AnalysisReportRow> rows)
    {
        using SHA256 algorithm = SHA256.Create();
        using CryptoStream crypto = new(Stream.Null, algorithm, CryptoStreamMode.Write);
        using (StreamWriter output = new(crypto, new UTF8Encoding(false), 8192, leaveOpen: true))
        {
            output.Write('[');
            bool first = true;
            foreach (AnalysisReportRow row in rows.OrderBy(x => x.Kind, Utf8Ordinal)
                         .ThenBy(x => x.Key, Utf8Ordinal))
                WriteRow(output, row.Kind, row.Key, row.Ordinal, row.Payload.Json, ref first);

            output.Write(']');
        }

        crypto.FlushFinalBlock();
        return Convert
            .ToHexString(algorithm.Hash ?? throw new CryptographicException("The report digest did not finalize."))
            .ToLowerInvariant();
    }

    /// <summary>Streams the same ordered properties, default JSON escaping and BOM-free UTF-8 bytes from already-ordered rows.</summary>
    internal static async Task<string> ComputeOrderedAsync(
        IAsyncEnumerable<(string Kind, string Key, int Ordinal, string PayloadJson)> orderedRows,
        CancellationToken token)
    {
        using SHA256 algorithm = SHA256.Create();
        using CryptoStream crypto = new(Stream.Null, algorithm, CryptoStreamMode.Write);
        using (StreamWriter output = new(crypto, new UTF8Encoding(false), 8192, leaveOpen: true))
        {
            output.Write('[');
            bool first = true;
            await foreach ((string kind, string key, int ordinal, string payloadJson) in orderedRows.WithCancellation(
                               token))
                WriteRow(output, kind, key, ordinal, payloadJson, ref first);

            output.Write(']');
        }

        crypto.FlushFinalBlock();
        return Convert
            .ToHexString(algorithm.Hash ?? throw new CryptographicException("The report digest did not finalize."))
            .ToLowerInvariant();
    }

    private static void WriteRow(
        TextWriter output,
        string kind,
        string key,
        int ordinal,
        string payloadJson,
        ref bool first)
    {
        if (!first) output.Write(',');
        first = false;
        output.Write("{\"Kind\":");
        WriteString(output, kind);
        output.Write(",\"Key\":");
        WriteString(output, key);
        output.Write(",\"Ordinal\":");
        output.Write(ordinal.ToString(CultureInfo.InvariantCulture));
        output.Write(",\"payload\":");
        WriteString(output, payloadJson);
        output.Write('}');
    }

    /// <summary>Encodes the remaining complete input through a fixed destination buffer, preserving surrogate pairs and default JSON escaping.</summary>
    private static void WriteString(TextWriter output, string value)
    {
        output.Write('"');
        Span<char> buffer = stackalloc char[4096];
        ReadOnlySpan<char> remaining = value.AsSpan();
        while (!remaining.IsEmpty)
        {
            OperationStatus status = JavaScriptEncoder.Default.Encode(
                remaining,
                buffer,
                out int consumed,
                out int written,
                isFinalBlock: true);
            if (consumed == 0 || status is not (OperationStatus.Done or OperationStatus.DestinationTooSmall))
                throw new InvalidDataException("The default report JSON encoder could not advance.");
            output.Write(buffer[..written]);
            remaining = remaining[consumed..];
        }

        output.Write('"');
    }
}