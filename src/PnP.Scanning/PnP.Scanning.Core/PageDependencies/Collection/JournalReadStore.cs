#nullable enable
using System.Security.Cryptography;
using System.Text;
using PnP.Scanning.Core.Pipeline.Collection.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;

namespace PnP.Scanning.Core.PageDependencies.Collection;

/// <summary>Keeps answers in the snapshot of a running collection and finds them again on restart.</summary>
internal sealed class JournalReadStore(ICollectionJournal journal, Guid assessmentId) : IReadStore
{
    /// <inheritdoc />
    public Task<bool> ContainsAsync(string identity, CancellationToken cancellationToken) =>
        journal.ContainsIdentityAsync(identity, cancellationToken);

    /// <inheritdoc />
    public async Task<byte[]?> TryReadAsync(string identity, CancellationToken cancellationToken) =>
        (await journal.TryReadByIdentityAsync(identity, cancellationToken))?.RawBytes;

    /// <inheritdoc />
    public Task KeepAsync(
        string identity,
        string read,
        AcquisitionStatus status,
        string? error,
        byte[] bytes,
        CancellationToken cancellationToken) =>
        journal.CommitAsync(
            new CollectionRecord(
                new CollectedObservation(Id(identity), identity, null, status, VersionedJson.From(new { read }), bytes, error),
                VersionedJson.From(new { stage = "PageDependencyReads", lastRead = identity })),
            cancellationToken);

    // The same answer gets the same id in every run of the assessment.
    private Guid Id(string identity) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes(assessmentId.ToString("D") + "|" + identity)).AsSpan(0, 16));
}
