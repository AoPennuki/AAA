#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Net.WebSockets;
using TimelineRecorder.Entities;

namespace TimelineRecorder.Mirror.Aaa;

public sealed record AaaMirrorRoomImportResult(bool RoomAvailable, IReadOnlyList<AaaMirrorImportResult> Roles);

public sealed partial class AaaMirrorRoomSession
{
    private sealed class BatchImport(Func<TimelineActorEntity, string> readRig, CancellationToken cancellation)
    {
        internal Func<TimelineActorEntity, string> ReadRig { get; } = readRig;
        internal CancellationToken Cancellation { get; } = cancellation;
        internal TaskCompletionSource<AaaMirrorRoomImportResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task<IReadOnlyDictionary<Guid, long>?>? Check { get; set; }
        internal IReadOnlyDictionary<Guid, long>? Requested { get; set; }
        internal IReadOnlyDictionary<Guid, long>? Authorized { get; set; }
        internal long LastCheck { get; set; }
    }

    private BatchImport? batchImport;

    // Invoke after the user chooses import. Advance completes the request on the controller thread.
    public Task<AaaMirrorRoomImportResult> RequestImportApprovedRolesAsync(Func<TimelineActorEntity, string> readRig,
        CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(readRig);
        cancellation.ThrowIfCancellationRequested();
        if (Receiver.Completion.IsCompleted) return Task.FromResult(new AaaMirrorRoomImportResult(false, []));
        if (batchImport is not null) throw new InvalidOperationException("An approved role import is already in progress.");
        var batch = new BatchImport(readRig, cancellation);
        StartImportCheck(batch);
        batchImport = batch;
        return batch.Result.Task;
    }

    private void AdvanceImport(string? loadedLayout)
    {
        if (batchImport is not { } batch || batch.Check is { IsCompleted: false }) return;
        if (batch.Cancellation.IsCancellationRequested || Receiver.Completion.IsCompleted)
        {
            if (batch.Check?.Exception is { } error) LastControlFault = error.GetBaseException();
            FinishImport(batch, roomAvailable: false);
            return;
        }

        if (batch.Check is { } check)
        {
            batch.Check = null;
            if (check.IsCompletedSuccessfully)
            {
                batch.Authorized = check.Result;
                batch.Requested ??= batch.Authorized;
            }
            else if (batch.Requested is not null && (check.IsCanceled ||
                check.Exception?.GetBaseException() is IOException or WebSocketException or HttpRequestException))
            {
                batch.Authorized = null;
                LastControlFault = check.Exception?.GetBaseException();
            }
            else
            {
                batchImport = null;
                if (check.Exception is { } error) batch.Result.TrySetException(error.InnerExceptions);
                else batch.Result.TrySetCanceled();
                return;
            }
        }

        if (batch.Authorized is { } grants && grants.All(entry =>
                Receiver.View.Actors.GetValueOrDefault(entry.Key)?.Profile.GrantId == entry.Value))
        {
            // A manual request in flight can still name one of these roles. Let it identify its selected unit first.
            if (grants.Count != 0 && mounts.Values.Any(mount => !mount.Pairing.IsCompleted)) return;
            FinishImport(batch, roomAvailable: true, loadedLayout);
        }
        else if (clock.GetElapsedTime(batch.LastCheck) >= TimeSpan.FromSeconds(1))
            StartImportCheck(batch);
    }

    private void StartImportCheck(BatchImport batch)
    {
        batch.LastCheck = clock.GetTimestamp();
        batch.Check = ReadImportGrantsAsync(batch.Requested, batch.Cancellation);
    }

    private async Task<IReadOnlyDictionary<Guid, long>?> ReadImportGrantsAsync(IReadOnlyDictionary<Guid, long>? requested,
        CancellationToken cancellation)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token, cancellation);
        return await Receiver.FollowApprovedRolesAsync(requested, stop.Token).ConfigureAwait(false);
    }

    private void FinishImport(BatchImport batch, bool roomAvailable, string? loadedLayout = null)
    {
        batchImport = null;
        if (batch.Cancellation.IsCancellationRequested)
        {
            batch.Result.TrySetCanceled(batch.Cancellation);
            return;
        }
        try
        {
            var results = roomAvailable && batch.Authorized is { Count: > 0 } grants
                ? Receiver.ImportApprovedRoles(grants.Keys, loadedLayout, batch.ReadRig).ToDictionary(result => result.Role)
                : [];
            var roles = batch.Requested?.Keys.Select(role =>
                results.GetValueOrDefault(role) ?? new AaaMirrorImportResult(role, AaaMirrorImportStatus.RoleUnavailable)).ToArray() ?? [];
            batch.Result.TrySetResult(new(roomAvailable, roles));
        }
        catch (Exception error) { batch.Result.TrySetException(error); }
    }
}
