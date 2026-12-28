#nullable enable
using System.Collections.Concurrent;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;

namespace PnP.Scanning.Core.PageDependencies;

/// <summary>
/// One answer as the snapshot keeps it: how far the read went, why it stopped, and what SharePoint gave. At most one
/// of the reads is set.
/// </summary>
/// <param name="State">How far the read went.</param>
/// <param name="Error">Why it stopped, when it did.</param>
internal sealed record StoredRead(ReadState State, string? Error = null)
{
    /// <summary>The read of a listed page.</summary>
    public PageRead? Page { get; init; }

    /// <summary>The read of a file.</summary>
    public FileRead? File { get; init; }

    /// <summary>The read of a web.</summary>
    public WebRead? Web { get; init; }

    /// <summary>The read of a site collection.</summary>
    public SiteCollectionRead? SiteCollection { get; init; }

    /// <summary>The schema read of a list.</summary>
    public ListSchemaRead? ListSchema { get; init; }

    /// <summary>The content the walk scans, made by the same builders in collection and in analysis.</summary>
    internal DependencyContent ToContent()
    {
        DependencyContent? content =
            Page is not null ? DependencyContents.Page(Page)
            : File is not null ? DependencyContents.File(File)
            : Web is not null ? DependencyContents.Web(Web)
            : SiteCollection is not null ? DependencyContents.SiteCollection(SiteCollection)
            : ListSchema is not null ? DependencyContents.ListSchema(ListSchema)
            : null;
        return content is null ? DependencyContent.Answer(State) : content with { State = State };
    }
}

/// <summary>
/// Where the snapshot source keeps answers and finds them again: the snapshot of a running collection
/// (<c>Collection.JournalReadStore</c>) or a sealed snapshot (<see cref="SealedReadStore"/>).
/// </summary>
internal interface IReadStore
{
    /// <summary>Whether an answer is kept, without reading it.</summary>
    Task<bool> ContainsAsync(string identity, CancellationToken cancellationToken);

    /// <summary>The bytes of a kept answer, or null when none is kept.</summary>
    Task<byte[]?> TryReadAsync(string identity, CancellationToken cancellationToken);

    /// <summary>Keeps a new answer.</summary>
    /// <param name="identity">The identity of the answer.</param>
    /// <param name="read">The read it answers, such as Page or FileText.</param>
    /// <param name="status">How the pipeline counts it.</param>
    /// <param name="error">Why the read stopped, when it did.</param>
    /// <param name="bytes">The answer.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    Task KeepAsync(
        string identity,
        string read,
        AcquisitionStatus status,
        string? error,
        byte[] bytes,
        CancellationToken cancellationToken);

    /// <summary>Flushes any buffered writes durably to the underlying snapshot store.</summary>
    Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Finds answers in a sealed snapshot. It keeps nothing new.</summary>
internal sealed class SealedReadStore(ISnapshotReader snapshot) : IReadStore
{
    /// <inheritdoc />
    public async Task<bool> ContainsAsync(string identity, CancellationToken cancellationToken) =>
        await snapshot.TryReadByIdentityAsync(identity, cancellationToken) is not null;

    /// <inheritdoc />
    public async Task<byte[]?> TryReadAsync(string identity, CancellationToken cancellationToken) =>
        (await snapshot.TryReadByIdentityAsync(identity, cancellationToken))?.Artifact.GetBytes();

    /// <inheritdoc />
    public Task KeepAsync(
        string identity,
        string read,
        AcquisitionStatus status,
        string? error,
        byte[] bytes,
        CancellationToken cancellationToken) =>
        throw new InvalidOperationException("A sealed snapshot keeps no new answers.");
}

/// <summary>
/// The source of the walk, in collection and in analysis. It answers from what the snapshot keeps. In collection, with
/// SharePoint reads, an answer the snapshot does not keep yet is read from SharePoint and kept first; in analysis,
/// without them, it is Failed. Every answer the walk gets is decoded from the kept bytes, so a walk over the sealed
/// snapshot sees exactly what the collection walk saw.
/// </summary>
/// <remarks>
/// The identity of an answer is the read and the key, such as <c>FileText|file:contoso.sharepoint.com/...</c>: a file
/// can be read for its facts and later for its text, and the snapshot keeps both. Webs, lists and site collections are
/// found through the listed pages that were read, so the pages are read first. Concurrent callers requesting the same
/// identity share one single-flight read.
/// </remarks>
internal sealed class SnapshotSource(
    IReadStore store,
    ISharePointReads? sharePoint = null,
    Func<Exception, CancellationToken, bool>? isAcquisitionFailure = null) : IDependencySource
{
    private readonly Func<Exception, CancellationToken, bool> canRecordFailure =
        isAcquisitionFailure ?? ((_, token) => !token.IsCancellationRequested);
    private readonly ConcurrentDictionary<Guid, string> sites = new();
    private readonly ConcurrentDictionary<(Guid Site, Guid Web), WebLocation> webs = new();
    private readonly ConcurrentDictionary<string, Lazy<Task<StoredRead>>> inflight = new(StringComparer.Ordinal);
    private int asked;
    private int replayed;
    private long bytesKept;

    /// <summary>How many answers were read from SharePoint and kept.</summary>
    internal int Asked => Volatile.Read(ref asked);

    /// <summary>How many answers were found already kept.</summary>
    internal int Replayed => Volatile.Read(ref replayed);

    /// <summary>The bytes of the answers kept, compressed.</summary>
    internal long BytesKept => Interlocked.Read(ref bytesKept);

    /// <summary>The identity of the answer to one read of one dependency.</summary>
    internal static string Identity(ReadAs read, DependencyKey key) => $"{read}|{key.Value}";

    /// <summary>Flushes any buffered answers kept in the underlying store.</summary>
    internal Task FlushAsync(CancellationToken cancellationToken) => store.FlushAsync(cancellationToken);

    /// <summary>Records site and web URLs discovered from a listed page scope so parallel dependency fetches can address them.</summary>
    internal void RememberScope(PageScope scope)
    {
        sites.TryAdd(scope.SiteId, scope.SiteUrl);
        webs.TryAdd((scope.SiteId, scope.WebId), new WebLocation(scope.SiteUrl, scope.WebUrl));
    }

    /// <summary>Whether the underlying store already holds an answer for (<paramref name="read"/>, <paramref name="key"/>).</summary>
    internal Task<bool> ContainsAsync(DependencyKey key, ReadAs read, CancellationToken cancellationToken) =>
        store.ContainsAsync(Identity(read, key), cancellationToken);

    /// <summary>How the pipeline counts an answer. A missing file was read completely: SharePoint said it is not there.</summary>
    internal static AcquisitionStatus Status(ReadState state) => state switch
    {
        ReadState.Complete or ReadState.Missing => AcquisitionStatus.Complete,
        ReadState.Denied => AcquisitionStatus.Denied,
        ReadState.TooLarge => AcquisitionStatus.Partial,
        ReadState.NotRequested => AcquisitionStatus.NotAttempted,
        _ => AcquisitionStatus.Failed
    };

    /// <inheritdoc />
    public async Task<DependencyContent> ReadAsync(DependencyKey key, ReadAs read, CancellationToken cancellationToken) =>
        (await AnswerAsync(key, read, cancellationToken)).ToContent();

    /// <summary>
    /// The kept answer to one read, read from SharePoint and kept first when it is not kept yet. Concurrent callers
    /// asking for the same (<paramref name="read"/>, <paramref name="key"/>) share one single-flight fetch.
    /// </summary>
    internal async Task<StoredRead> AnswerAsync(DependencyKey key, ReadAs read, CancellationToken cancellationToken)
    {
        string identity = Identity(read, key);
        if (sharePoint is null)
            return await AnswerCoreAsync(identity, key, read, cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        Lazy<Task<StoredRead>>? mine = null;
        Lazy<Task<StoredRead>> lazy = inflight.GetOrAdd(
            identity,
            id =>
            {
                Lazy<Task<StoredRead>> created = new(async () =>
                {
                    try
                    {
                        return await AnswerCoreAsync(id, key, read, cancellationToken);
                    }
                    finally
                    {
                        inflight.TryRemove(id, out _);
                    }
                });
                mine = created;
                return created;
            });
        Task<StoredRead> task = lazy.Value;
        // The caller that owns the single-flight task awaits it directly (its token already drives AnswerCoreAsync)
        // so cancellation never orphans a finishing read past collection unwinding or store/reader disposal.
        if (ReferenceEquals(lazy, mine))
            return await task;

        try
        {
            return await task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw;
        }
    }

    private async Task<StoredRead> AnswerCoreAsync(
        string identity,
        DependencyKey key,
        ReadAs read,
        CancellationToken cancellationToken)
    {
        byte[]? bytes = await store.TryReadAsync(identity, cancellationToken);
        if (bytes is null)
        {
            if (sharePoint is null)
                return new StoredRead(ReadState.Failed, "The snapshot does not hold this read.");

            cancellationToken.ThrowIfCancellationRequested();
            StoredRead answer = await AskAsync(sharePoint, key, read, cancellationToken);
            AcquisitionStatus status = Status(answer.State);
            if (cancellationToken.IsCancellationRequested && status != AcquisitionStatus.Complete)
                cancellationToken.ThrowIfCancellationRequested();

            bytes = CollectionJson.Bytes(answer);
            // Once SharePoint has returned a complete answer, buffer it even if a concurrent Pause cancelled while
            // the read finished so unwinding FlushAsync persists it without starting an uncancellable mid-worker flush.
            await store.KeepAsync(identity, read.ToString(), status, answer.Error, bytes, cancellationToken);
            Interlocked.Increment(ref asked);
            Interlocked.Add(ref bytesKept, bytes.LongLength);
            cancellationToken.ThrowIfCancellationRequested();
        }
        else
        {
            Interlocked.Increment(ref replayed);
        }

        StoredRead kept = CollectionJson.Read<StoredRead>(bytes);
        if (sharePoint is not null && kept.Page?.Scope is PageScope scope)
            RememberScope(scope);

        return kept;
    }

    // One read of SharePoint. An exception other than cancellation is an answer too: Denied when access was refused,
    // else Failed, with its type and message. The reads of SharePoint answer every error they know themselves; this
    // keeps any other one as an answer without the collection side's error types.
    private async Task<StoredRead> AskAsync(
        ISharePointReads reads,
        DependencyKey key,
        ReadAs read,
        CancellationToken cancellationToken)
    {
        try
        {
            return read switch
            {
                ReadAs.Page when key.AsFile() is { } file =>
                    Stored(await reads.ReadPageAsync(file.Host, file.Path, cancellationToken), static (s, r) => s with { Page = r }),
                ReadAs.FileFacts or ReadAs.FileText when key.AsFile() is { } file =>
                    Stored(
                        await reads.ReadFileAsync(file.Host, file.Path, read == ReadAs.FileText, cancellationToken),
                        static (s, r) => s with { File = r }),
                ReadAs.Web when key.AsWeb() is { } web && webs.TryGetValue(web, out WebLocation? location) =>
                    Stored(await reads.ReadWebAsync(location, cancellationToken), static (s, r) => s with { Web = r }),
                ReadAs.SiteCollection when key.AsSite() is Guid site && sites.TryGetValue(site, out string? siteUrl) =>
                    Stored(
                        await reads.ReadSiteCollectionAsync(siteUrl, cancellationToken),
                        static (s, r) => s with { SiteCollection = r }),
                ReadAs.ListSchema when key.AsList() is { } list &&
                                       webs.TryGetValue((list.Site, list.Web), out WebLocation? location) =>
                    Stored(
                        await reads.ReadListSchemaAsync(location, list.List, cancellationToken),
                        static (s, r) => s with { ListSchema = r }),
                ReadAs.None => new StoredRead(ReadState.NotRequested),
                _ => new StoredRead(ReadState.Failed, "No listed page that was read is in the web or site collection of this read.")
            };
        }
        catch (Exception error) when (canRecordFailure(error, cancellationToken))
        {
            ReadState state = error is UnauthorizedAccessException ? ReadState.Denied : ReadState.Failed;
            return new StoredRead(state, $"{error.GetType().Name}: {error.Message}");
        }
    }

    private static StoredRead Stored<T>(ReadAnswer<T> answer, Func<StoredRead, T, StoredRead> set)
        where T : class
    {
        if (answer.State == ReadState.Complete && answer.Read is null)
            return new StoredRead(ReadState.Failed, "SharePoint gave no content.");

        StoredRead stored = new(answer.State, answer.Error);
        return answer.Read is null ? stored : set(stored, answer.Read);
    }
}
