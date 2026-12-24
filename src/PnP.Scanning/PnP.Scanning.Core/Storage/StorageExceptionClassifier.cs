#nullable enable
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.Pipeline.Contracts.Module;

namespace PnP.Scanning.Core.Storage;

/// <summary>
/// Thrown when an assessment's local SQLite database file is missing or unavailable during an existing-assessment
/// storage operation. Recognized as a local storage failure (never a SharePoint acquisition failure) so workers abort
/// at a resumable checkpoint instead of recording a missing database as a SharePoint coverage gap.
/// </summary>
internal sealed class AssessmentStorageUnavailableException : FileNotFoundException
{
    internal AssessmentStorageUnavailableException(string message, string? fileName)
        : base(message, fileName)
    {
    }
}

/// <summary>
/// Distinguishes SharePoint acquisition faults from local database persistence and snapshot-integrity failures.
/// Local SQLite/EF Core errors must propagate and pause or terminate the run at its last durable checkpoint rather
/// than being swallowed and permanently recorded as SharePoint coverage gaps or failed page evidence.
/// </summary>
internal static class StorageExceptionClassifier
{
    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="error"/> or any nested/aggregated inner exception is a
    /// local storage persistence failure (<see cref="DbException"/>, <see cref="DbUpdateException"/>,
    /// <see cref="AssessmentStorageUnavailableException"/>) or a <see cref="SnapshotIntegrityException"/>.
    /// </summary>
    internal static bool IsLocalStorageOrIntegrityFailure(Exception? error)
    {
        if (error == null) return false;
        Stack<Exception> pending = new();
        pending.Push(error);
        while (pending.Count > 0)
        {
            Exception current = pending.Pop();
            if (current is SnapshotIntegrityException or DbException or DbUpdateException or AssessmentStorageUnavailableException)
                return true;
            if (current is AggregateException aggregate)
            {
                foreach (Exception inner in aggregate.InnerExceptions)
                    if (inner != null) pending.Push(inner);
            }
            else if (current.InnerException != null)
            {
                pending.Push(current.InnerException);
            }
        }

        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> only when <paramref name="error"/> represents a transient local storage or
    /// filesystem availability fault during settlement (SQLite busy/locked/I/O/cantopen/protocol, <see cref="IOException"/>,
    /// or temporary database-path unavailability) that is safe to retry with bounded backoff, excluding permanent
    /// schema/corrupt/constraint errors so permanent failures never loop forever.
    /// </summary>
    internal static bool IsTransientSettlementFailure(Exception? error)
    {
        if (error == null) return false;
        Stack<Exception> pending = new();
        pending.Push(error);
        while (pending.Count > 0)
        {
            Exception current = pending.Pop();
            if (current is SqliteException sqlite)
            {
                // 5=SQLITE_BUSY, 6=SQLITE_LOCKED, 10=SQLITE_IOERR, 14=SQLITE_CANTOPEN, 15=SQLITE_PROTOCOL
                if (sqlite.SqliteErrorCode is 5 or 6 or 10 or 14 or 15)
                    return true;
                return false;
            }

            if (current is IOException or KeyNotFoundException)
                return true;

            if (current is AggregateException aggregate)
            {
                foreach (Exception inner in aggregate.InnerExceptions)
                    if (inner != null) pending.Push(inner);
            }
            else if (current.InnerException != null)
            {
                pending.Push(current.InnerException);
            }
        }

        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> only when <paramref name="error"/> represents an online/source acquisition
    /// failure that may be recorded as coverage evidence, preserving independent operation timeouts (such as
    /// <see cref="TaskCanceledException"/> from HTTP timeouts while <paramref name="cancellationToken"/> is still live)
    /// while excluding genuine assessment cancellation and local storage/integrity failures.
    /// </summary>
    internal static bool IsAcquisitionFailure(Exception error, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested &&
        !(error is OperationCanceledException oce &&
          cancellationToken.CanBeCanceled &&
          oce.CancellationToken == cancellationToken) &&
        !IsLocalStorageOrIntegrityFailure(error);
}
