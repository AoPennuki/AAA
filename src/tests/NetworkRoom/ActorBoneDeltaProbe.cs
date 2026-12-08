using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;
using TimelineRecorder.Mirror.V3;

internal static class ActorBoneDeltaProbe
{
    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });

    internal static async Task RunAsync(Uri relay, CancellationToken stop)
    {
        var role = Guid.NewGuid();
        string key = role.ToString("N");
        var bones = Enumerable.Range(0, BonePacketFormat.MaxBones).Select(i =>
            new MirrorBoneSample((ushort)i, new(i / 128f, -.5f, .125f),
                Quaternion.CreateFromAxisAngle(Vector3.UnitY, i / 512f), new(1.125f, 1, .875f))).ToArray();
        var profile = new MirrorActorProfile(role, "photo-layout", "photo-rig", bones.Select(item =>
            new MirrorBoneId(item.BoneIndex == 4 ? "j_kao" : $"j_part_{item.BoneIndex}", 0, MirrorBoneSlot.Character)).ToArray(), Empty);

        await using var p4Tap = await ActorDeltaWireTap.StartAsync(relay, stop);
        await using var p3Tap = await ActorDeltaWireTap.StartAsync(relay, stop);
        using var host = await MirrorPublisher.ConnectRoomAsync(p4Tap.Endpoint, stop);
        var room = host.RoomAccess!.Member;
        var admin = ActorDeltaProbe.MemberAt(room, relay);
        await admin.OpenNetworkRoomAsync(stop);
        long revision = (await host.PublishActorProfileAsync(profile, stop)).Revision;
        await admin.ReadRosterAsync(stop);

        var replica = new MirrorReplica();
        var subscriber = await MirrorSubscriber.ConnectRoomAsync(room, replica, [role], stop);
        try
        {
            var (old, p3) = await RelayConnection.OpenAsync(RelayConnection.Endpoint(p3Tap.Endpoint, false),
                new OpenSession(TransportSocket.Version, room.RoomCode, ActorRoles: [key],
                    MemberId: room.Id, MemberToken: room.Credential, ActorStateDeltas: true, ExtendedDutyActors: true), stop);
            using (old)
            {
                Require(p3.ActorStateDeltas && !p3.ActorBoneDeltas, "P3 subscribers negotiate the original channel delta");
                JsonElement oldAnchor = default;
                long oldAnchorSequence = 0;
                for (int i = 0; i < 48; i++)
                {
                    var expected = Frame(i);
                    long sequence = await Exchange(expected);
                    var legacy = await ActorDeltaProbe.ReadWireAsync(old, sequence, stop);
                    if (legacy.ActorStateBaseSequence is { } basis)
                    {
                        if (basis != oldAnchorSequence ||
                            !ActorStateDelta.TryApply(oldAnchor, legacy.Payload, out var decoded))
                            throw new InvalidOperationException("P3 client could not decode this state.");
                        Compare(MirrorActorPackets.ReadFrame(decoded, profile), expected);
                    }
                    else
                    {
                        oldAnchor = legacy.Payload;
                        oldAnchorSequence = legacy.Sequence;
                        Compare(MirrorActorPackets.ReadFrame(oldAnchor, profile), expected);
                    }
                    if (i != 47) await Task.Delay(50, stop);
                }

                var inbound = p4Tap.Samples.Where(sample => sample.Upstream && sample.Key == key).ToArray();
                var p4Output = p4Tap.Samples.Where(sample => !sample.Upstream && sample.Key == key).ToArray();
                var p3Output = p3Tap.Samples.Where(sample => !sample.Upstream && sample.Key == key).ToArray();
                Require(inbound.Length == 48 && p4Output.Length == 48 && p3Output.Length == 48 &&
                    inbound.Count(sample => sample.BoneChannel == "pose") >= 40 &&
                    p4Output.Count(sample => sample.BoneChannel == "pose") >= 40 &&
                    p3Output.All(sample => sample.BoneChannel == null) &&
                    p3Output.Any(sample => sample.BaseSequence != null), "wire carries sparse absolute bone edits only for opted-in clients");
                Require(p4Output.Sum(x => x.Bytes) < p3Output.Sum(x => x.Bytes) / 5,
                    "changing sparse body and face edits preserve values while reducing actual WebSocket byte count");
                Console.WriteLine($"WIRE 48 live frames with changing body and face bones | publish {inbound.Sum(x => x.Bytes)} B, " +
                    $"P4 delivery {p4Output.Sum(x => x.Bytes)} B, P3 delivery {p3Output.Sum(x => x.Bytes)} B");
                Require(true, "all 48 frames exactly preserve removals, new bones, null channels, IK, pose and effects");
            }

            long offsetBaseline = await Exchange(Frame(48) with { BoneOffsets = true });
            long offsetEdit = await Exchange(Frame(49) with { BoneOffsets = true });
            long native = await Exchange(Frame(50) with { PoseMode = false, Bones = [], IkTargets = [] });
            long resumed = await Exchange(Frame(51));
            Require(p4Tap.Samples.Any(s => s.Sequence == offsetBaseline && !s.Upstream && s.BaseSequence == null) &&
                p4Tap.Samples.Any(s => s.Sequence == offsetEdit && !s.Upstream && s.BoneChannel == "poseOffsets") &&
                p4Tap.Samples.Any(s => s.Sequence == native && !s.Upstream && s.BaseSequence == null) &&
                p4Tap.Samples.Any(s => s.Sequence == resumed && !s.Upstream && s.BaseSequence == null),
                "absolute and offset channels establish distinct anchors and native mode clears all pose and IK");
            await subscriber.DisposeAsync();
            subscriber = await MirrorSubscriber.ConnectRoomAsync(room, replica, [role], stop);
            while (ActorDeltaProbe.CountAnchors(p4Tap, key, resumed) < 2)
                await Task.Delay(10, stop);
            await Exchange(Frame(52));
            Require(p4Tap.Samples.Count(s => !s.Upstream && s.Sequence == resumed && s.BaseSequence == null) >= 2,
                "observer resume starts with an independent full frame before accepting bone edits");
        }
        finally { await subscriber.DisposeAsync(); }

        ValidateCodec(profile, Frame(0), Frame(1));
        await ValidateWireRejectionsAsync(relay, profile, Frame(0), Frame(1), stop, boneDeltas: true);
        await ValidateWireRejectionsAsync(relay, profile, Frame(0), Frame(1), stop, boneDeltas: false);

        async Task<long> Exchange(MirrorActorFrame frame)
        {
            var receipt = await ActorDeltaProbe.SendLiveAsync(host, profile, frame, revision, stop);
            long sequence = ActorDeltaProbe.AcceptedSequence(receipt);
            var remote = await ActorDeltaProbe.ReadActorAsync(subscriber, profile, sequence, stop);
            Compare(remote.Frame, frame);
            return sequence;
        }

        MirrorActorFrame Frame(int t)
        {
            var pose = bones.Where(bone => t % 2 == 0 ? bone.BoneIndex != 9 : bone.BoneIndex != 12).ToArray();
            pose[4] = pose[4] with { Position = t % 3 == 1 ? null : new Vector3(t / 32f, 0, 0),
                Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, t / 96f) };
            pose[5] = pose[5] with { Position = new Vector3(t % 2 == 0 ? 0f : -0f, 0, 0) };
            pose[^1] = pose[^1] with { Scale = new Vector3(1, 1, 1 + t / 64f) };
            return new(role, new(new(t / 2f, 2, 3), .5f, null), pose, Empty,
                JsonSerializer.SerializeToElement(new { jaw = t / 64f, eyes = new[] { .25f, .9f } }))
            {
                SampleTimeMs = t * 50, PoseMode = true, IkTargets = [new(22, new(t / 64f, 2, 3))]
            };
        }
    }

    private static void ValidateCodec(MirrorActorProfile profile, MirrorActorFrame before, MirrorActorFrame after)
    {
        var start = MirrorActorPackets.Frame(before, profile);
        var end = MirrorActorPackets.Frame(after, profile);
        Require(ActorStateDelta.TryCreate(start, end, out var delta, boneDeltas: true) &&
            ActorStateDelta.TryApply(start, delta, out var full, profile.Bones.Count) && JsonElement.DeepEquals(full, end),
            "bone edit rebuilds the exact serialized pose, including signed floating-point bytes");
        Require(!ActorStateDelta.TryApply(start, delta, out _), "P3 semantics reject an unnegotiated extension");
        foreach (var (record, reason) in BadRecords())
        {
            Require(!ActorStateDelta.TryApply(start, BoneEdit(record), out _, profile.Bones.Count), reason);
        }
        var offset = MirrorActorPackets.Frame(before with { BoneOffsets = true }, profile);
        Require(!ActorStateDelta.TryApply(offset, delta, out _, profile.Bones.Count), "incompatible absolute and offset anchors are rejected");
        var dense = MirrorActorPackets.Frame(after with
        {
            Bones = after.Bones.Select(bone => bone with { Scale = new Vector3(4, 3, 2) }).ToArray()
        }, profile);
        Require(!ActorStateDelta.TryCreate(start, dense, out var densePatch, boneDeltas: true) ||
            !densePatch.TryGetProperty("bone", out _),
            "dense pose changes fall back to a complete channel or full frame");
    }

    private static IEnumerable<(byte[] Record, string Label)> BadRecords()
    {
        yield return ([4, 0, 1, 0], "truncated transforms are rejected");
        yield return ([4, 0, 0, 4, 0, 0], "duplicate and unsorted indexes are rejected");
        yield return ([0, 2, 0], "out-of-rig indexes are rejected");
        yield return ([9, 0, 0], "deletion requires a bone present in the independent baseline");
        yield return ([0, 0, 8], "unsupported masks are rejected");
        var nan = new byte[15];
        nan[2] = BonePacketFormat.Position;
        BinaryPrimitives.WriteSingleLittleEndian(nan.AsSpan(3), float.NaN);
        yield return (nan, "nonfinite position components are rejected");
        var rotation = new byte[19];
        rotation[2] = BonePacketFormat.Rotation;
        yield return (rotation, "zero quaternion is rejected");
    }

    private static async Task ValidateWireRejectionsAsync(Uri relay, MirrorActorProfile profile, MirrorActorFrame start,
        MirrorActorFrame finish, CancellationToken stop, bool boneDeltas)
    {
        string key = profile.RoleId.ToString("N");
        var (publisher, hello) = await RelayConnection.OpenAsync(RelayConnection.Endpoint(relay, true),
            new OpenSession(TransportSocket.Version, AllowResume: true, RequirePairing: true, ActorStateDeltas: true, ActorBoneDeltas: boneDeltas), stop);
        using (publisher)
        {
            Require(hello.ActorBoneDeltas == boneDeltas, "server confirms the bone extension independently");
            long revision = (await Write(new("actor_profile", 1, key, MirrorActorPackets.Profile(profile)))).Revision;
            var before = MirrorActorPackets.Frame(start, profile);
            var after = MirrorActorPackets.Frame(finish, profile);
            Require((await Write(new("actor_state", 2, key, before, revision))).Accepted &&
                ActorStateDelta.TryCreate(before, after, out _, boneDeltas: true), "wire validator establishes a full baseline");
            var malformed = await Write(new("actor_state", 3, key, BoneEdit([4, 0, 1]), revision, ActorStateBaseSequence: 2));
            Require(!malformed.Accepted && malformed.Reason == "Invalid actor state delta", "relay rejects malformed bone delta before committing the sample");
            ActorStateDelta.TryCreate(before, after, out var valid, boneDeltas: true);
            var result = await Write(new("actor_state", 3, key, valid, revision, ActorStateBaseSequence: 2));
            Require(boneDeltas ? result.Accepted : !result.Accepted && result.Reason == "Invalid actor state delta",
                boneDeltas ? "a valid bone delta recovers from rejection using the same full baseline" :
                    "the relay rejects otherwise valid bone edits from a P3 publisher");
        }

        Task<MirrorWriteResult> Write(WriteMessage write) => RelayConnection.WriteAsync(publisher, write, stop);
    }

    private static JsonElement BoneEdit(byte[] record) => TransportSocket.PayloadElement(new
    {
        set = Empty,
        remove = Array.Empty<string>(),
        bone = new { channel = "pose", records = record }
    });

    private static void Compare(MirrorActorFrame sample, MirrorActorFrame expected) =>
        RequireExact(sample.Root == expected.Root && sample.PoseMode == expected.PoseMode && sample.BoneOffsets == expected.BoneOffsets &&
            sample.SampleTimeMs == expected.SampleTimeMs && sample.Bones.SequenceEqual(expected.Bones) &&
            sample.IkTargets.SequenceEqual(expected.IkTargets) && JsonElement.DeepEquals(sample.Animation, expected.Animation) &&
            JsonElement.DeepEquals(sample.Effects, expected.Effects));

    private static void RequireExact(bool same)
    {
        if (!same) throw new InvalidOperationException("Bone reconstruction changed an authored frame.");
    }

    private static void Require(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        Console.WriteLine("PASS " + name);
    }
}
