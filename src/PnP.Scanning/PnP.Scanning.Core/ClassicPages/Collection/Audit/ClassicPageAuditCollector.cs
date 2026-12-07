using PnP.Scanning.Core.ClassicPages.Contracts.Module;
using PnP.Scanning.Core.ClassicPages.Collection.Module;
#nullable enable
using System.Text.Json;
using System.Threading.Tasks.Dataflow;
using PnP.Core.Services;
using PnP.Scanning.Core.ClassicPages.Contracts.Audit;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Authentication;
using PnP.Scanning.Core.Services;

namespace PnP.Scanning.Core.ClassicPages.Collection.Audit;

/// <summary>
/// Preserves an audit HTTP response or transport failure with its receipt time.
/// </summary>
internal sealed record ClassicAuditHttpReceipt(
    int StatusCode,
    string Body,
    DateTime ReceivedAtUtc,
    string? Error = null);

/// <summary>
/// Collects journaled audit query and pagination receipts for a fixed time window.
/// </summary>
internal sealed class ClassicPageAuditCollector(
    StartRequest options,
    AuthenticationManager authentication,
    HttpClient? client = null,
    Func<CancellationToken, Task<string>>? tokenProvider = null,
    TimeSpan? pollInterval = null)
{
    /// <summary>
    /// Collects and journals settled coverage for every fixed audit subwindow.
    /// </summary>
    internal async Task CollectAsync(ClassicCollectionScope scope, AcquisitionJournal journal, CancellationToken token)
    {
        Enum.TryParse<Microsoft365Environment>(options.Environment, out Microsoft365Environment cloud);
        string graph = CloudManager.GetMicrosoftGraphAuthority(cloud);
        Func<CancellationToken, Task<string>>? provider = tokenProvider ?? (_ =>
            authentication.GetAccessTokenAsync(new[] { "https://" + graph + "/.default" }));
        string? skip = cloud is not (Microsoft365Environment.Production or Microsoft365Environment.PreProduction)
            ? "SovereignCloud"
            : null;
        if (skip == null)
        {
            try
            {
                // The wait for a sign-in that is still pending ends with the collection.
                await provider(token).WaitAsync(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                skip = "TokenError: " + ex.Message;
            }
        }

        List<(DateTime Start, DateTime End)>? windows = ClassicPageAuditClient.SplitWindow(
            scope.AuditWindowStart,
            scope.AuditWindowEnd,
            2);
        ActionBlock<int>? workers = new ActionBlock<int>(
            async chunk =>
            {
                (DateTime start, DateTime end) = windows[chunk];
                await journal.ReadOrAcquireAsync(
                    "AuditChunk",
                    chunk.ToString(),
                    async () => skip != null
                        ? new ClassicPageAuditChunkSource(chunk, start, end, null, "skipped", skip)
                        : await CollectChunkAsync(chunk, start, end, scope, journal, graph, provider, token),
                    token,
                    x => x.Status == "succeeded"
                        ? AcquisitionStatus.Complete
                        : x.Status == "skipped"
                            ? AcquisitionStatus.NotAttempted
                            : AcquisitionStatus.Failed,
                    x => x.Error);
            },
            new ExecutionDataflowBlockOptions
            {
                MaxDegreeOfParallelism = Math.Min(7, Math.Max(1, options.Threads)),
                BoundedCapacity = 7,
                CancellationToken = token
            });
        try
        {
            for (int index = 0; index < windows.Count; index++)
                if (!await workers.SendAsync(index, token))
                    break;
        }
        finally
        {
            workers.Complete();
            await workers.Completion;
        }
    }

    /// <summary>
    /// Replays or acquires one audit query and its complete authority-checked pagination chain.
    /// </summary>
    private async Task<ClassicPageAuditChunkSource> CollectChunkAsync(
        int chunk,
        DateTime start,
        DateTime end,
        ClassicCollectionScope scope,
        AcquisitionJournal journal,
        string graph,
        Func<CancellationToken, Task<string>> provider,
        CancellationToken token)
    {
        string? endpoint = "https://" + graph + "/v1.0/security/auditLog/queries";
        string? queryId = null;

        // Settle a failed subwindow while retaining any query identity already submitted.
        ClassicPageAuditChunkSource Failed(string error) => new(chunk, start, end, queryId, "failed", error);
        Dictionary<string, object>? query = new Dictionary<string, object>
        {
            ["filterStartDateTime"] = start.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["filterEndDateTime"] = end.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["recordTypeFilters"] = new[] { "sharePoint" },
            ["operationFilters"] = new[] { "ClassicPageViewed", "ClassicPageCreated", "ClassicPageEdited" },
        };
        if (scope.ExplicitSites && scope.SiteCollectionUrls.Length > 0)
            query["objectIdFilters"] = scope.SiteCollectionUrls.Select(x => x.TrimEnd('/') + "/*").ToArray();
        ClassicAuditHttpReceipt? submitted = await journal.ReadOrAcquireAsync(
            "AuditSubmit",
            chunk.ToString(),
            () => RequestAsync(endpoint, JsonSerializer.Serialize(query), provider, token),
            token);
        if (submitted.Error != null || submitted.StatusCode is < 200 or >= 300)
            return Failed(
                submitted.StatusCode == 403
                    ? "NoPermission: AuditLogsQuery-SharePoint.Read.All"
                    : "SubmitError: " + (submitted.Error ?? submitted.Body));
        try
        {
            using JsonDocument? doc = JsonDocument.Parse(submitted.Body);
            queryId = doc.RootElement.GetProperty("id").GetString();
            if (string.IsNullOrEmpty(queryId)) return Failed("SubmitError: response contained no query ID");
        }
        catch (JsonException error)
        {
            return Failed("ParseError: " + error.Message);
        }

        int poll = 0;
        while (true)
        {
            string? key = chunk + "|" + poll++;
            if (!await journal.ContainsAsync("AuditPoll", key, token)) await Task.Delay(pollInterval ?? TimeSpan.FromSeconds(60), token);
            ClassicAuditHttpReceipt? receipt = await journal.ReadOrAcquireAsync(
                "AuditPoll",
                key,
                () => RequestAsync(endpoint + "/" + Uri.EscapeDataString(queryId), null, provider, token),
                token);
            if (receipt.Error != null || receipt.StatusCode is < 200 or >= 300)
                return Failed("PollError: " + (receipt.Error ?? receipt.Body));
            string status;
            try
            {
                using JsonDocument? doc = JsonDocument.Parse(receipt.Body);
                status = doc.RootElement.GetProperty("status").GetString() ?? "";
            }
            catch (Exception error) when (error is JsonException or KeyNotFoundException)
            {
                return Failed("ParseError: " + error.Message);
            }

            Serilog.Log.Information("Audit query {QueryId}: {Status}", queryId, status);
            if (status is "failed" or "cancelled") return Failed("QueryFailed: " + status);
            if (status == "succeeded") break;
            if (receipt.ReceivedAtUtc - submitted.ReceivedAtUtc >= TimeSpan.FromMinutes(90))
                return Failed("QueryTimeout: " + queryId);
        }

        string? next = endpoint + "/" + Uri.EscapeDataString(queryId) + "/records?$top=5000";
        int pageIndex = 0;
        HashSet<string>? seen = new HashSet<string>(StringComparer.Ordinal);
        while (next != null)
        {
            if (!seen.Add(next)) return Failed("RecordsError: repeated continuation");
            if (!Uri.TryCreate(next, UriKind.Absolute, out Uri? requestUri) || requestUri.Scheme != "https" ||
                !requestUri.Host.Equals(graph, StringComparison.OrdinalIgnoreCase) ||
                !requestUri.AbsolutePath.StartsWith("/v1.0/security/auditLog/queries/", StringComparison.Ordinal))
                return Failed("RecordsError: continuation is outside the selected Graph authority");
            int ordinal = pageIndex++;
            string? url = next;
            ClassicPageAuditPageSource? response = await journal.ReadOrAcquireAsync(
                "AuditPage",
                chunk + "|" + ordinal,
                async () =>
                {
                    ClassicAuditHttpReceipt? receipt = await RequestAsync(url, null, provider, token);
                    string? continuation = null;
                    try
                    {
                        using JsonDocument? parsed = JsonDocument.Parse(receipt.Body);
                        continuation = parsed.RootElement.TryGetProperty("@odata.nextLink", out JsonElement link)
                            ? link.GetString()
                            : null;
                    }
                    catch (JsonException)
                    {
                        /* Persist the original body before settling its parse failure. */
                    }

                    return new ClassicPageAuditPageSource(
                        chunk,
                        queryId,
                        ordinal,
                        receipt.Body,
                        continuation,
                        receipt.StatusCode,
                        receipt.Error);
                },
                token);
            if (response.Error != null || response.StatusCode is < 200 or >= 300)
                return Failed("RecordsError: " + (response.Error ?? response.Body));
            try
            {
                using JsonDocument? doc = JsonDocument.Parse(response.Body);
                if (!doc.RootElement.TryGetProperty("value", out JsonElement records) ||
                    records.ValueKind != JsonValueKind.Array)
                    return Failed("ParseError: records response has no value array");
                next = doc.RootElement.TryGetProperty("@odata.nextLink", out JsonElement continuation)
                    ? continuation.GetString()
                    : null;
            }
            catch (JsonException error)
            {
                return Failed("ParseError: " + error.Message);
            }
        }

        return new(chunk, start, end, queryId, "succeeded", null);
    }

    /// <summary>
    /// Captures a bounded HTTP response body or explicit transport failure without hiding cancellation.
    /// </summary>
    private async Task<ClassicAuditHttpReceipt> RequestAsync(
        string url,
        string? body,
        Func<CancellationToken, Task<string>> provider,
        CancellationToken token)
    {
        try
        {
            using HttpResponseMessage? response = await ClassicPageAuditClient.SendWithRetryAsync(
                client ?? AuthenticationManager.HttpClient,
                () =>
                {
                    HttpRequestMessage? request = new HttpRequestMessage(
                        body == null ? HttpMethod.Get : HttpMethod.Post,
                        url);
                    if (body != null)
                        request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
                    return request;
                },
                provider,
                token);
            const int maximumBytes = 16 * 1024 * 1024;
            if (response.Content.Headers.ContentLength > maximumBytes)
                throw new InvalidDataException("Audit response exceeds the acquisition limit.");
            await using Stream? stream = await response.Content.ReadAsStreamAsync(token);
            using MemoryStream? bodyBytes = new MemoryStream();
            byte[]? buffer = new byte[16 * 1024];
            int count;
            while ((count = await stream.ReadAsync(buffer, token)) != 0)
            {
                if (bodyBytes.Length + count > maximumBytes)
                    throw new InvalidDataException("Audit response exceeds the acquisition limit.");
                await bodyBytes.WriteAsync(buffer.AsMemory(0, count), token);
            }

            return new(
                (int)response.StatusCode,
                new System.Text.UTF8Encoding(false, true).GetString(bodyBytes.ToArray()),
                DateTime.UtcNow);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            return new(0, "", DateTime.UtcNow, error.GetType().Name + ": " + error.Message);
        }
    }
}