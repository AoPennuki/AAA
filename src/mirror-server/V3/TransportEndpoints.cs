using System.Net.WebSockets;
using System.Text.Json;

namespace TimelineRecorder.Mirror.V3;

internal sealed class TransportEndpoints(WebApplication app, SemaphoreSlim connections)
{
    private const int Version = TransportSocket.Version;
    private enum Connection { Publish, Subscribe, Edit, Pair }
    private readonly PublisherSessions sessions = new(
        TimeSpan.FromSeconds(Math.Clamp(app.Configuration.GetValue("MirrorV3:PublisherGraceSeconds", 30), 1, 60)),
        app.Lifetime.ApplicationStopping);
    private readonly int subscriberLimit = Math.Clamp(app.Configuration.GetValue("MirrorV3:MaxSubscribersPerRoom", 240), 1, 512);

    private readonly System.Threading.RateLimiting.TokenBucketRateLimiter upgrades = new(new()
    {
        TokenLimit = 128, TokensPerPeriod = 96, ReplenishmentPeriod = TimeSpan.FromSeconds(1),
        AutoReplenishment = true, QueueLimit = 0, QueueProcessingOrder = System.Threading.RateLimiting.QueueProcessingOrder.OldestFirst
    });

    internal void Map()
    {
        app.Lifetime.ApplicationStopped.Register(upgrades.Dispose);
        app.MapGet("/mirror/v3/publish", (HttpContext context) => RunAsync(context, Connection.Publish));
        app.MapGet("/mirror/v3/subscribe", (HttpContext context) => RunAsync(context, Connection.Subscribe));
        app.MapGet("/mirror/v3/edit", (HttpContext context) => RunAsync(context, Connection.Edit));
        app.MapGet("/mirror/v3/pair", (HttpContext context) => RunAsync(context, Connection.Pair));
    }

    private async Task RunAsync(HttpContext context, Connection connection)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        using var upgradePermit = upgrades.AttemptAcquire();
        if (!upgradePermit.IsAcquired)
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            return;
        }
        if (!connections.Wait(0))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(
                context.RequestAborted, app.Lifetime.ApplicationStopping);
            try
            {
                OpenSession? hello;
                using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
                {
                    handshake.CancelAfter(TimeSpan.FromSeconds(8));
                    if (connection == Connection.Pair)
                    {
                        await PairAsync(socket, handshake.Token);
                        return;
                    }
                    hello = await TransportSocket.ReceiveAsync<OpenSession>(socket, handshake.Token);
                }
                if (hello is null) return;
                if (!ValidHello(hello, connection) || connection == Connection.Publish && hello.Code == null && !hello.RequirePairing)
                    throw new JsonException("Invalid handshake.");

                switch (connection)
                {
                    case Connection.Publish: await PublishAsync(socket, hello, stop.Token); break;
                    case Connection.Subscribe: await SubscribeAsync(socket, hello, stop); break;
                    case Connection.Edit: await EditAsync(socket, hello, stop.Token); break;
                }
            }
            catch (JsonException)
            {
                await CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, "Invalid v3 message");
            }
            catch (OperationCanceledException) { }
            catch (WebSocketException) { }
            finally
            {
                await CloseAsync(socket, WebSocketCloseStatus.NormalClosure, "Session ended");
            }
        }
        finally
        {
            connections.Release();
        }
    }

    private static bool ValidHello(OpenSession hello, Connection connection) =>
        hello.Version == Version && hello.AfterRevision is not < 0 &&
        (!hello.ExtendedDutyActors || connection == Connection.Subscribe && hello.MemberId is not null) &&
        (!hello.ActorBoneDeltas || hello.ActorStateDeltas && connection is (Connection.Publish or Connection.Subscribe)) &&
        (!(hello.RootTrackDeltas || hello.AnimationTrackDeltas) || connection == Connection.Publish || connection == Connection.Subscribe && hello.ActorTracks && hello.LargeTimelineTracks) &&
        (!hello.SceneSkyModes || connection == Connection.Publish) &&
        (!hello.SceneAssemblies || hello.SceneObjectTracks) &&
        (!hello.SceneObjectTracks || connection == Connection.Publish || connection == Connection.Subscribe && hello.MemberId != null && hello.LargeTimelineTracks) &&
        (!hello.CameraTrackDeltas || hello.MemberId != null &&
            (connection == Connection.Edit || connection == Connection.Subscribe && hello.LargeTimelineTracks)) &&
        (hello.CueReaderId is null || hello.CueReaderId != Guid.Empty && connection == Connection.Subscribe && hello.MemberId is not null) &&
        connection switch
        {
            Connection.Publish => hello.ActorRoles is null && hello.ActorGrants is null &&
                hello.EditorToken is null && hello.AfterRevision is null && !hello.ActorTracks && !hello.LargeTimelineTracks &&
                (hello.MemberId is null
                    ? hello.MemberToken is null && hello.PublisherId is null &&
                      (hello.Code is null) == (hello.ResumeToken is null) &&
                      (!hello.RequirePairing || hello.AllowResume && hello.Code is null)
                    : hello.MemberId != Guid.Empty && hello.MemberToken is not null && hello.Code is not null &&
                      hello.ResumeToken is null && !hello.AllowResume && !hello.RequirePairing),
            Connection.Subscribe => hello.EditorToken is null && !hello.AllowResume && hello.ResumeToken is null &&
                !hello.RequirePairing && hello.PublisherId is null && (hello.MemberId is null) == (hello.MemberToken is null) &&
                (!hello.ActorTracks || hello.MemberId is not null) &&
                (!hello.LargeTimelineTracks || hello.MemberId is not null) &&
                (hello.ActorRoles is null || TransportSocket.ValidActorRoles(hello.ActorRoles,
                    hello.ExtendedDutyActors ? TransportSocket.MaxActorRecords : TransportSocket.StandardActorRecords)) &&
                (hello.ActorGrants is null || hello.MemberId is not null && hello.ActorRoles is { } selected &&
                    hello.ActorGrants.Count == selected.Length &&
                    selected.All(role => hello.ActorGrants.TryGetValue(role, out long grant) && grant > 0)),
            Connection.Edit => hello.ActorRoles is null && hello.ActorGrants is null && !hello.AllowResume &&
                hello.ResumeToken is null && hello.AfterRevision is null &&
                !hello.RequirePairing && hello.PublisherId is null && !hello.ActorTracks && !hello.LargeTimelineTracks &&
                (hello.MemberId is null
                    ? hello.MemberToken is null && IsEditorCredential(hello.EditorToken)
                    : hello.EditorToken is null && IsEditorCredential(hello.MemberToken)),
            _ => false
        };

    private static bool IsEditorCredential(string? token) => token is { Length: 64 } && token.All(Uri.IsHexDigit);

    private async Task PairAsync(WebSocket socket, CancellationToken cancellation)
    {
        var command = await TransportSocket.ReceiveAsync<PairingCommand>(socket, cancellation);
        if (command is null) return;
        var reply = command.Version != Version ? RoomPairing.Denied :
            command.Type == "network_short_join" ? sessions.JoinShortCode(command) :
            sessions.Find(command.RoomCode)?.Pair(command) ?? RoomPairing.Denied;
        await TransportSocket.SendAsync(socket, reply, cancellation);
    }

    private async Task PublishAsync(WebSocket socket, OpenSession hello, CancellationToken cancellation)
    {
        if (hello.MemberId is { } member)
        {
            await PublishMemberAsync(socket, hello, member, cancellation);
            return;
        }

        var room = sessions.Open(hello);
        if (room is null)
        {
            await CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, "Publisher session unavailable");
            return;
        }

        try
        {
            await StreamWritesAsync(socket, new SessionOpened("opened", Version, room.Code, room.ResumeToken,
                room.Transport.LastSequence, room.Transport.RequiresPairing, LargeTimelineTracks: room.Transport.RequiresPairing,
                ActorStateDeltas: hello.ActorStateDeltas, ActorBoneDeltas: hello.ActorBoneDeltas,
                RootTrackDeltas: room.Transport.RequiresPairing && hello.RootTrackDeltas,
                AnimationTrackDeltas: room.Transport.RequiresPairing && hello.AnimationTrackDeltas,
                SceneObjectTracks: room.Transport.RequiresPairing && hello.SceneObjectTracks,
                SceneAssemblies: room.Transport.RequiresPairing && hello.SceneAssemblies,
                SceneSkyModes: room.Transport.RequiresPairing && hello.SceneSkyModes),
                message => room.Transport.Write(message, actorBoneDeltas: hello.ActorBoneDeltas),
                cancellation);
        }
        finally
        {
            sessions.Detach(room, socket.CloseStatus == WebSocketCloseStatus.NormalClosure);
        }
    }

    private async Task PublishMemberAsync(WebSocket socket, OpenSession hello, Guid member, CancellationToken cancellation)
    {
        var session = sessions.Find(hello.Code);
        var publisher = session?.AttachMemberPublisher(member, hello.MemberToken, hello.PublisherId, sessions.Grace);
        if (session is null || publisher is null)
        {
            await CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, "Member publisher unavailable");
            return;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, publisher.Revoked.Token);
        try
        {
            await StreamWritesAsync(socket, new SessionOpened("opened", Version, hello.Code, LastSequence: publisher.LastSequence,
                RequirePairing: true, PublisherId: publisher.Id, LargeTimelineTracks: true, ActorStateDeltas: hello.ActorStateDeltas, ActorBoneDeltas: hello.ActorBoneDeltas,
                RootTrackDeltas: hello.RootTrackDeltas, AnimationTrackDeltas: hello.AnimationTrackDeltas,
                SceneObjectTracks: hello.SceneObjectTracks, SceneAssemblies: hello.SceneAssemblies, SceneSkyModes: hello.SceneSkyModes),
                message => session.Write(message, publisher, hello.ActorBoneDeltas), stop.Token);
        }
        finally { session.DetachMemberPublisher(publisher, socket.CloseStatus == WebSocketCloseStatus.NormalClosure, sessions.Grace); }
    }

    private static async Task StreamWritesAsync(WebSocket socket, SessionOpened opened, Func<WriteMessage, WriteReceipt> write,
        CancellationToken cancellation)
    {
        using var limiter = new System.Threading.RateLimiting.TokenBucketRateLimiter(new()
        {
            TokenLimit = 400, TokensPerPeriod = 360, ReplenishmentPeriod = TimeSpan.FromSeconds(1),
            AutoReplenishment = true, QueueLimit = 0, QueueProcessingOrder = System.Threading.RateLimiting.QueueProcessingOrder.OldestFirst
        });
        await TransportSocket.SendAsync(socket, opened, cancellation);
        while (!cancellation.IsCancellationRequested)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            idle.CancelAfter(TimeSpan.FromSeconds(45));
            var message = await TransportSocket.ReceiveAsync<WriteMessage>(socket, idle.Token, opened.LargeTimelineTracks);
            if (message is null) return;
            using var permit = limiter.AttemptAcquire();
            if (!permit.IsAcquired) throw new JsonException("Publisher rate limit");
            var receipt = RoomSkyMode.IsKey(message.Key) && !opened.SceneSkyModes
                ? new WriteReceipt("rejected", message.Sequence, 0, "Room sky mode was not negotiated")
                : !opened.SceneAssemblies && (message.PlacementDeleted || TransportSocket.IsAssemblyContainer(message.Key, message.Payload))
                ? new WriteReceipt("rejected", message.Sequence, 0, "Scene assemblies were not negotiated")
                : TransportSocket.IsSceneObjectTrack(message.Key) && !opened.SceneObjectTracks
                ? new WriteReceipt("rejected", message.Sequence, 0, "Scene object tracks were not negotiated")
                : message.ActorStateBaseSequence != null && (!opened.ActorStateDeltas || message.Type != "actor_state")
                ? new WriteReceipt("rejected", message.Sequence, 0, "Actor state delta was not negotiated")
                : message.Type == TimelineKeyframeDelta.WriteType &&
                    !TimelineKeyframeDelta.SupportsTrack(message.Key, opened.RootTrackDeltas, opened.AnimationTrackDeltas)
                    ? new WriteReceipt("rejected", message.Sequence, 0, "Actor timeline patch was not negotiated")
                    : write(message);
            await TransportSocket.SendAsync(socket, receipt, cancellation);
        }
    }

    private async Task SubscribeAsync(WebSocket socket, OpenSession hello, CancellationTokenSource stop)
    {
        var roles = hello.ActorRoles?.ToHashSet(StringComparer.Ordinal);
        if (sessions.Find(hello.Code) is not { } session ||
            session.Subscribe(roles, subscriberLimit, hello.MemberId, hello.MemberToken, hello.ActorGrants,
                hello.ActorTracks, hello.LargeTimelineTracks, hello.CueReaderId, hello.SceneObjectTracks, hello.SceneAssemblies,
                hello.ExtendedDutyActors) is not { } subscriber)
        {
            await CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, "Code unavailable or subscriber limit reached");
            return;
        }

        try
        {
            using var sendStop = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, subscriber.Revoked.Token);
            bool rootTrackDeltas = subscriber.ActorTracks && subscriber.LargeTimelineTracks && hello.RootTrackDeltas;
            bool animationTrackDeltas = subscriber.ActorTracks && subscriber.LargeTimelineTracks && hello.AnimationTrackDeltas;
            bool cameraTrackDeltas = subscriber.LargeTimelineTracks && hello.CameraTrackDeltas;
            await TransportSocket.SendAsync(socket, new SessionOpened("opened", Version, ActorGrants: subscriber.Grants,
                SubscriberId: subscriber.Id, RoomId: session.RoomId, LargeTimelineTracks: subscriber.LargeTimelineTracks,
                AppliedCueAcks: subscriber.CueReader != null, ActorStateDeltas: hello.ActorStateDeltas, ActorBoneDeltas: hello.ActorBoneDeltas,
                RootTrackDeltas: rootTrackDeltas, AnimationTrackDeltas: animationTrackDeltas,
                CameraTrackDeltas: cameraTrackDeltas, SceneObjectTracks: subscriber.SceneObjectTracks, SceneAssemblies: subscriber.SceneAssemblies), sendStop.Token);
            var send = StreamAsync(socket, session, subscriber, hello.AfterRevision, hello.ActorStateDeltas, hello.ActorBoneDeltas,
                rootTrackDeltas, animationTrackDeltas, cameraTrackDeltas, sendStop.Token, stop.Token);
            Task receive = subscriber.CueReader != null
                ? ReadCueReceiptsAsync(socket, session, subscriber, stop.Token)
                : TransportSocket.ReceiveAsync<OpenSession>(socket, stop.Token);
            var completed = await Task.WhenAny(send, receive);
            if (completed == send && !stop.IsCancellationRequested)
            {
                if (subscriber.Revoked.IsCancellationRequested)
                    await CloseAsync(socket, WebSocketCloseStatus.NormalClosure, "Room membership ended");
                else if (send.IsCompletedSuccessfully)
                    await CloseAsync(socket, WebSocketCloseStatus.NormalClosure, "Pairing ended");
                if (socket.State == WebSocketState.CloseSent)
                {
                    try { await receive.WaitAsync(TimeSpan.FromSeconds(1), stop.Token); }
                    catch (TimeoutException) { }
                }
            }
            stop.Cancel();
            try { await Task.WhenAll(send, receive); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        finally
        {
            session.Unsubscribe(subscriber);
        }
    }

    private static async Task ReadCueReceiptsAsync(WebSocket socket, TransportSession session,
        TransportSession.Subscription subscriber, CancellationToken cancellation)
    {
        while (await TransportSocket.ReceiveAsync<CueApplicationReceipt>(socket, cancellation) is { } receipt)
        {
            if (receipt.Type != "cue_done" || receipt.Revision <= 0)
                throw new System.Text.Json.JsonException("Invalid actor-cue receipt.");
            session.AcknowledgeActorCue(subscriber, receipt);
        }
    }

    private async Task EditAsync(WebSocket socket, OpenSession hello, CancellationToken cancellation)
    {
        var session = sessions.Find(hello.Code);
        var grant = session?.AttachEditor(hello);
        if (session is null || grant is null)
        {
            await CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, "Editor credential unavailable");
            return;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, grant.Revoked.Token);
        try
        {
            bool cameraTrackDeltas = session.RequiresPairing && hello.CameraTrackDeltas;
            await TransportSocket.SendAsync(socket,
                new SessionOpened("opened", Version, LastSequence: grant.LastReceipt?.Sequence ?? 0,
                    LargeTimelineTracks: session.RequiresPairing, CameraTrackDeltas: cameraTrackDeltas), stop.Token);
            while (await TransportSocket.ReceiveAsync<WriteMessage>(socket, stop.Token, session.RequiresPairing) is { } message)
                await TransportSocket.SendAsync(socket, session.Edit(message, grant, cameraTrackDeltas), stop.Token);
        }
        finally { session.DetachEditor(grant); }
    }

    private static async Task StreamAsync(WebSocket socket, TransportSession session,
        TransportSession.Subscription subscriber, long? revision, bool actorStateDeltas, bool actorBoneDeltas,
        bool rootTrackDeltas, bool animationTrackDeltas, bool cameraTrackDeltas, CancellationToken streamStop, CancellationToken connectionStop)
    {
        var wake = subscriber.Wake.Reader;
        var latestStates = new Dictionary<string, long>(StringComparer.Ordinal);
        var actorAnchors = new Dictionary<string, (Delivery Frame, long SentAt)>(StringComparer.Ordinal);
        var trackRevisions = new Dictionary<string, long>(StringComparer.Ordinal);
        bool initial = true;
        while (!streamStop.IsCancellationRequested)
        {
            var batch = session.Read(revision, latestStates, subscriber);
            if (batch.Ended) return;
            if (batch.Snapshot)
            {
                latestStates.Clear();
                actorAnchors.Clear();
                trackRevisions.Clear();
                await DeliverAsync(new Delivery("snapshot_begin", batch.Revision) { RemovedPlacements = batch.RemovedPlacements });
            }
            foreach (var item in batch.Changes)
            {
                if (!subscriber.CanSend(item) ||
                    item.ExpiresAtUnixMs is { } expiry && expiry <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                    continue;
                if (item.Type == "project_upsert" &&
                    (item.Key == CameraKeyframeDelta.Key || TransportSocket.TryActorTrackKey(item.Key, out _)))
                {
                    await DeliverTrackAsync(item, batch.Snapshot);
                    continue;
                }
                if (!subscriber.LargeTimelineTracks && IsPackedTrack(item))
                {
                    if (!batch.Snapshot) await DeliverAsync(item with { Type = "project_remove", Payload = default });
                }
                else await DeliverAsync(item.PlacementDeleted && !subscriber.SceneAssemblies ? item with { PlacementDeleted = false } : item);
                if (item.Type == "project_remove") trackRevisions.Remove(item.Key!);
                if (item.Type == "actor_remove")
                {
                    latestStates.Remove(item.Key!);
                    trackRevisions.Remove(TransportSocket.ActorTrackPrefix + item.Key + ":root");
                    trackRevisions.Remove(TransportSocket.ActorTrackPrefix + item.Key + ":animation");
                }
                if (item.Type is "actor_remove" or "actor_profile") actorAnchors.Remove(item.Key!);
            }
            bool progressed = batch.Snapshot || batch.Revision != revision || initial;
            if (progressed)
            {
                await DeliverAsync(new Delivery(batch.Snapshot ? "snapshot_end" : "synced", batch.Revision));
                initial = false;
            }
            revision = batch.Revision;
            foreach (var state in batch.States)
            {
                if (!subscriber.CanSend(state)) continue;
                await DeliverStateAsync(state);
                latestStates[state.Key ?? ""] = state.Sequence;
            }
            var follow = session.ReadFollow(revision, subscriber);
            if (follow.Length != 0)
            {
                var grants = new Dictionary<string, long>(StringComparer.Ordinal);
                foreach (var item in follow)
                {
                    var profile = item.Profile;
                    if (!subscriber.CanSend(profile)) continue;
                    await DeliverAsync(profile with { Type = "follow_profile" });
                    grants.Add(profile.Key!, item.Grant);
                    foreach (var track in item.Tracks)
                        if (subscriber.CanSend(track) && (subscriber.LargeTimelineTracks || !IsPackedTrack(track)))
                        {
                            await DeliverAsync(track with { Type = "follow_track", TimelineBaseRevision = null });
                            if (TimelineKeyframeDelta.SupportsTrack(track.Key, rootTrackDeltas, animationTrackDeltas))
                                trackRevisions[track.Key!] = track.Revision;
                        }
                }
                if (grants.Count != 0)
                    await DeliverAsync(new Delivery("follow_end", batch.Revision, ActorGrants: grants));
            }
            if (progressed || follow.Length != 0)
                foreach (var cue in session.ReadActorCues(batch.Revision, subscriber))
                    if (session.CanDeliverActorCue(subscriber, cue))
                        await DeliverAsync(cue);
            if (follow.Length == 0 && !progressed && batch.States.Length == 0 && !await wake.WaitToReadAsync(streamStop))
                return;
            wake.TryRead(out _);
        }

        async Task DeliverTrackAsync(Delivery item, bool snapshot)
        {
            string key = item.Key!;
            if (!subscriber.LargeTimelineTracks && IsPackedTrack(item))
            {
                if (!snapshot)
                    await DeliverAsync(item with { Type = "project_remove", Payload = default, TimelineBaseRevision = null });
                return;
            }

            // A resumed or newly scoped stream establishes its own baseline after sending a full track.
            bool supportsDelta = key == CameraKeyframeDelta.Key ? cameraTrackDeltas :
                TimelineKeyframeDelta.SupportsTrack(key, rootTrackDeltas, animationTrackDeltas);
            bool sendPatch = supportsDelta && !snapshot && item.TimelineBaseRevision is { } baseline &&
                trackRevisions.GetValueOrDefault(key) == baseline;
            await DeliverAsync(sendPatch ? item with { Payload = item.TimelinePatch } : item with { TimelineBaseRevision = null });
            if (supportsDelta) trackRevisions[key] = item.Revision;
        }

        async Task DeliverStateAsync(Delivery state)
        {
            if (!actorStateDeltas || state.Type != "actor_state" || state.Key is not { } key)
            {
                await DeliverAsync(state);
                return;
            }

            long now = Environment.TickCount64;
            if (actorAnchors.TryGetValue(key, out var anchor) && anchor.Frame.ProfileRevision == state.ProfileRevision &&
                now - anchor.SentAt < ActorStateDelta.FullFrameIntervalMs &&
                ActorStateDelta.TryCreate(anchor.Frame.Payload, state.Payload, out var patch, actorBoneDeltas))
            {
                await DeliverAsync(state with { Payload = patch, ActorStateBaseSequence = anchor.Frame.Sequence });
                return;
            }
            await DeliverAsync(state);
            actorAnchors[key] = (state, now);
        }

        Task DeliverAsync(Delivery message)
        {
            streamStop.ThrowIfCancellationRequested();
            Func<bool>? canContinue = message.Type is ("project_upsert" or "follow_track") &&
                TransportSocket.IsActorTrackKey(message.Key) && TimelineTrackEnvelope.IsPacked(message.Payload)
                ? () => subscriber.CanSend(message) : null;
            return TransportSocket.SendAsync(socket, message, connectionStop, subscriber.LargeTimelineTracks, canContinue);
        }
    }

    private static bool IsPackedTrack(Delivery value) =>
        value.Type == "project_upsert" && TransportSocket.IsTimelineKey(value.Key) && TimelineTrackEnvelope.IsPacked(value.Payload);

    private static async Task CloseAsync(WebSocket socket, WebSocketCloseStatus status, string reason)
    {
        if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { await socket.CloseOutputAsync(status, reason, timeout.Token); }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
    }
}
