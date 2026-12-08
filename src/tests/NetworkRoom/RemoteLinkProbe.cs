using System.Diagnostics;
using System.Net.WebSockets;
using System.Numerics;
using System.Text.Json;
using TimelineRecorder.Mirror.V3;

internal static class RemoteLinkProbe
{
    private const string Layout = "qa.remote-link.lvb";
    private const int LastStep = 200, ReconnectStep = 122, SampleMs = 50;
    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });
    private static readonly MirrorBoneSample Bone = new(0, new(.25f, .5f, 0), Quaternion.Identity, Vector3.One);

    internal static async Task RunAsync(Uri relay, bool hosting, CancellationToken token)
    {
        _ = RelayConnection.Endpoint(relay, publish: true);
        var startUtc = DateTimeOffset.UtcNow;
        using var sessionStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        token = sessionStop.Token;
        MirrorRoomMember? member = null;
        if (!hosting)
        {
            Console.Error.WriteLine("Paste the isolated room's short code.");
            var code = await Console.In.ReadLineAsync(token);
            member = await MirrorRoomMember.JoinShortCodeAsync(relay, code ?? "", "Remote link guest", token)
                ?? throw new InvalidOperationException("The short code was declined.");
        }

        await using var publisher = hosting ? await MirrorActorPublisherSession.OpenRoomAsync(relay, token) :
            await MirrorActorPublisherSession.OpenMemberAsync(member!, token);
        member ??= publisher.RoomAccess!.Member;
        if (hosting)
        {
            var invite = await member.OpenNetworkRoomAsync(token);
            Require(invite.ShortCode != null, "isolated relay issues a short join code");
            Console.WriteLine(invite.DisplayCode);
        }

        var profile = new MirrorActorProfile(Guid.NewGuid(), Layout, "qa.remote-link",
            [new("j_kao", 0, MirrorBoneSlot.Character)], Empty) { DisplayName = "QA link motion" };
        Require((await publisher.PublishAsync(profile, RunFrame(profile.RoleId, -1), token)).Accepted,
            "local publisher registers its independent role");

        NetworkRole? peer;
        do
        {
            var roster = await member.ReadRosterAsync(token);
            peer = roster.Roles.SingleOrDefault(role => role.Id != profile.RoleId);
            if (peer == null) await Task.Delay(150, token);
        }
        while (peer == null);
        Require(peer.Owner != member.Id && peer.Owner == peer.Controller, "remote role has an independent owner");

        var replica = new MirrorReplica();
        var target = new LinkTarget();
        var playback = new MirrorActorPlayback(target, peer.Id);
        MirrorSubscriber? receiver = null;
        Task<MirrorUpdate?>? pending = null;
        Task? sending = null;
        long receivedSequence = 0, lastReceiveMs = 0, worstReceiveGap = 0, cutStartedMs = 0, recoveryMs = 0;
        int lastReceivedStep = -1, receivedStates = 0, accepted = 0;
        bool signaledDone = false;
        try
        {
            receiver = await MirrorSubscriber.ConnectRoomAsync(member, replica, [peer.Id], token);
            sending = SendMotion();
            while (true)
            {
                if (sending.IsFaulted || sending.IsCanceled) await sending;
                for (int drained = 0; drained < 32; drained++)
                {
                    pending ??= receiver.ReadNextAsync(token);
                    if (!pending.IsCompleted) break;
                    var update = await pending ?? throw new IOException("The room subscription ended.");
                    pending = null;
                    playback.Accept(update, DateTimeOffset.UtcNow);
                    if (update.View.Actors.GetValueOrDefault(peer.Id)?.State is not { } state || state.Sequence <= receivedSequence)
                        continue;
                    receivedSequence = state.Sequence;
                    lastReceivedStep = state.Data.GetProperty("effects").GetProperty("Step").GetInt32();
                    long now = Environment.TickCount64;
                    if (lastReceiveMs != 0) worstReceiveGap = Math.Max(worstReceiveGap, now - lastReceiveMs);
                    lastReceiveMs = now;
                    receivedStates++;
                    if (cutStartedMs != 0 && recoveryMs == 0 && lastReceivedStep > ReconnectStep) recoveryMs = now - cutStartedMs;
                }
                playback.Advance(DateTimeOffset.UtcNow, Layout);
                if (lastReceivedStep >= ReconnectStep && cutStartedMs == 0)
                {
                    cutStartedMs = Environment.TickCount64;
                    await CloseReceiver(receiver, pending);
                    pending = null;
                    playback.Reset();
                    await Task.Delay(800, token);
                    receiver = await MirrorSubscriber.ConnectRoomAsync(member, replica, [peer.Id], token);
                }
                else if (target.Step >= LastStep && sending.IsCompletedSuccessfully)
                {
                    if (!signaledDone && (!hosting || lastReceivedStep > LastStep))
                    {
                        Require(recoveryMs >= 800 && target.Final == RunFrame(peer.Id, LastStep).Root.Position &&
                            target.FinalYaw == 1.25f && target.FinalPose &&
                            target.Action == 73 && target.Face == 4, "reconnected peer applies the exact final root, turn, pose, action and face");
                        Require(target.ForwardSteps > 0 && target.BackwardSteps == 0 && target.HighestJump > .25f,
                            "real playback buffer renders the forward segment and the jump on the remote role");
                        Require((await publisher.PublishAsync(profile, RunFrame(profile.RoleId, LastStep + 1), token)).Accepted,
                            "relay confirms the peer completion marker");
                        signaledDone = true;
                    }
                    if (signaledDone && lastReceivedStep > LastStep) break;
                }
                await Task.Delay(16, token);
            }

            if (hosting)
            {
                while ((await member.ReadRosterAsync(token)).Members.Any(row => row.Id == peer.Owner))
                    await Task.Delay(150, token);
                Require(true, "the guest leaves cleanly");
            }
            else
                await member.LeaveAsync(token);

            Console.WriteLine(JsonSerializer.Serialize(new
            {
                Format = "AAA remote link probe v1",
                Scope = "network transport and substitute render target",
                Side = hosting ? "host" : "guest",
                Scheme = relay.Scheme,
                Loopback = relay.IsLoopback,
                StartUtc = startUtc,
                EndUtc = DateTimeOffset.UtcNow,
                AcceptedLiveFrames = Volatile.Read(ref accepted),
                ReceivedStates = receivedStates,
                GreatestReceiveGapMs = worstReceiveGap,
                SubscriberRecoveryMs = recoveryMs,
                target.StableFrames,
                target.ForwardSteps,
                target.BackwardSteps,
                target.LongestHoldMs,
                target.LargestForwardStep,
                target.HighestJump
            }));
        }
        finally
        {
            sessionStop.Cancel();
            if (receiver != null) await CloseReceiver(receiver, pending);
            if (sending != null)
            {
                try { await sending; }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            }
        }

        async Task SendMotion()
        {
            var time = Stopwatch.StartNew();
            for (int step = 0; step < LastStep; step++)
            {
                token.ThrowIfCancellationRequested();
                var frame = RunFrame(profile.RoleId, step);
                await publisher.PublishLiveAsync(profile, frame, receipt =>
                {
                    if (receipt.Accepted) Interlocked.Increment(ref accepted);
                });
                await Task.Delay((int)Math.Max(0, (step + 1) * SampleMs - time.ElapsedMilliseconds), token);
            }
            Require((await publisher.PublishAsync(profile, RunFrame(profile.RoleId, LastStep), token)).Accepted,
                "the sender commits its final keyframe");
        }
    }

    private static async Task CloseReceiver(MirrorSubscriber receiver, Task<MirrorUpdate?>? pending)
    {
        await receiver.DisposeAsync();
        if (pending == null) return;
        // Disposing the socket interrupts the outstanding receive.
        try { await pending; }
        catch (Exception error) when (error is IOException or WebSocketException or ObjectDisposedException or OperationCanceledException) { }
    }

    private static MirrorActorFrame RunFrame(Guid role, int step)
    {
        float x = Math.Clamp(step, 0, 80) * .125f;
        float y = step is > 85 and < 115 ? MathF.Sin((step - 85) * MathF.PI / 30) * 1.5f : 0;
        float z = Math.Clamp(step - 80, 0, 99) * .04f;
        float yaw = step >= 80 ? 1.25f : 0;
        bool precise = step >= 160;
        return new(role, new(new(x, y, z), yaw, Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw)),
            precise ? [Bone] : [],
            JsonSerializer.SerializeToElement(new { Action = step >= 80 ? 73 : 42 }),
            JsonSerializer.SerializeToElement(new { Step = step, Face = precise ? 4 : 0 }))
        { SampleTimeMs = Environment.TickCount64, PoseMode = precise };
    }

    private static void Require(bool condition, string text)
    {
        if (!condition) throw new InvalidOperationException(text);
        Console.Error.WriteLine("PASS " + text);
    }

    private sealed class LinkTarget : IMirrorActorTarget
    {
        internal int Step { get; private set; } = -1;
        internal int StableFrames { get; private set; }
        internal int ForwardSteps { get; private set; }
        internal int BackwardSteps { get; private set; }
        internal long LongestHoldMs { get; private set; }
        internal float LargestForwardStep { get; private set; }
        internal float HighestJump { get; private set; }
        internal float FinalYaw { get; private set; }
        internal Vector3 Final { get; private set; }
        internal bool FinalPose { get; private set; }
        internal int Action { get; private set; }
        internal int Face { get; private set; }
        private float? previousX;
        private long lastAdvanceMs;

        public bool TryBeginProfile(MirrorActorProfile profile, long revision) => profile.LayoutId == Layout;
        public bool IsModelReady(long revision) => true;
        public bool TryApplyCue(MirrorActorCue cue, long revision) => true;
        public void Release() { previousX = null; lastAdvanceMs = 0; }
        public bool TryApplyFrame(MirrorActorFrame frame, long sequence) => TryApplyBufferedFrame(frame, null, 0, sequence);
        public bool TryApplyBufferedFrame(MirrorActorFrame before, MirrorActorFrame? after, float amount, long sequence)
        {
            var published = amount >= 1 && after != null ? after : before;
            Final = after == null ? before.Root.Position : Vector3.Lerp(before.Root.Position, after.Root.Position, amount);
            FinalYaw = published.Root.Yaw;
            FinalPose = published.PoseMode && published.Bones is [var bone] && bone == Bone;
            Step = published.Effects.GetProperty("Step").GetInt32();
            Face = published.Effects.GetProperty("Face").GetInt32();
            Action = published.Animation.GetProperty("Action").GetInt32();
            HighestJump = Math.Max(HighestJump, Final.Y);
            if (Final.X is > .5f and < 9.5f)
            {
                StableFrames++;
                long now = Environment.TickCount64;
                if (previousX is { } x)
                {
                    float displacement = Final.X - x;
                    if (displacement < -.001f) BackwardSteps++;
                    if (displacement > .001f)
                    {
                        ForwardSteps++;
                        LargestForwardStep = Math.Max(LargestForwardStep, displacement);
                        lastAdvanceMs = now;
                    }
                    else LongestHoldMs = Math.Max(LongestHoldMs, now - lastAdvanceMs);
                }
                else lastAdvanceMs = now;
                previousX = Final.X;
            }
            else previousX = null;
            return true;
        }
    }
}
