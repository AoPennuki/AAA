using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using TimelineRecorder.Mirror.V3;

if (args.Length == 0)
{
    Console.Error.WriteLine("Usage: dotnet AaaMirror.Client.Smoke.dll <relay-origin> [--link-host | --link-guest]");
    Environment.ExitCode = 2;
    return;
}
var relay = new Uri(args[0]);
int timeoutSeconds = args switch
{
    [_, "--link-host" or "--link-guest"] => 180,
    [_, "--room-scale"] => 95,
    _ => relay.IsLoopback ? 35 : 120
};
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
var ct = timeout.Token;
if (args is [_, "--link-host" or "--link-guest"])
{
    await RemoteLinkProbe.RunAsync(relay, hosting: args[1] == "--link-host", ct);
    return;
}
if (args is [_, "--room-scale"])
{
    await RoomScaleProbe.RunAsync(relay, ct);
    return;
}
if (args is [_, "--camera-track-deltas"] or [_, "--camera-track-legacy"])
{
    await CameraTrackDeltaProbe.RunAsync(relay, ct, expectDelta: args[1] == "--camera-track-deltas");
    return;
}
if (args is [_, "--animation-track-deltas"])
{
    await AnimationTrackDeltaProbe.RunAsync(relay, ct);
    return;
}
if (args is [_, "--root-track-deltas"])
{
    await RootTrackDeltaProbe.RunAsync(relay, ct);
    return;
}
if (args is [_, "--bone-deltas"])
{
    await ActorBoneDeltaProbe.RunAsync(relay, ct);
    return;
}
if (args is [_, "--actor-deltas"])
{
    await ActorDeltaProbe.RunAsync(relay, ct);
    return;
}
if (args is [_, "--cue-replay"])
{
    await CueReplayProbe.RunAsync(relay, ct);
    return;
}
if (args is [_, "--control-epochs"])
{
    await ControlEpochProbe.RunAsync(relay, ct);
    return;
}
var role = Guid.Parse("fd92f5d8-495f-47fe-a231-ff30778b39fc");
var profile = new MirrorActorProfile(role, "qa-layout", "qa-rig", [new("j_kao", 0, MirrorBoneSlot.Character)],
    JsonSerializer.SerializeToElement(new { })) { DisplayName = "QA actor" };
MirrorActorFrame Frame(int x) => new(role, new(new(x, 2, 3), 1.25f, Quaternion.Identity),
    [new(0, new Vector3(.5f, 0, 0), Quaternion.Identity, null)],
    JsonSerializer.SerializeToElement(new { Slots = new[] { new { ActionTimelineId = 123 + x } } }),
    JsonSerializer.SerializeToElement(new { Visible = true, Eyes = new { Mode = x } })) { PoseMode = true };
void Check(bool ok, string label)
{
    if (!ok) throw new InvalidOperationException(label);
    Console.Error.WriteLine($"PASS {label}");
}
async Task ReadFrame(MirrorSubscriber sub, int x)
{
    while (await sub.ReadNextAsync(ct) is { } update)
        if (update.View.Actors.GetValueOrDefault(role)?.State is { } state)
        {
            var frame = MirrorActorPackets.ReadFrame(state.Data, profile);
            if (frame.Root.Position.X != x) continue;
            var expected = Frame(x);
            Check(frame.Root == expected.Root && frame.PoseMode && frame.Bones.SequenceEqual(expected.Bones) &&
                JsonElement.DeepEquals(frame.Animation, expected.Animation) && JsonElement.DeepEquals(frame.Effects, expected.Effects),
                $"remote frame {x} root, orientation, bone pose, animation and effects payload");
            return;
        }
    throw new IOException("Subscription ended");
}
if (args.Length > 1)
{
    if (!MirrorActorInvite.TryParse(await Console.In.ReadLineAsync(ct), out var invite)) throw new InvalidDataException();
    var member = new MirrorRoomMember(relay, invite.RoomCode, "QA guest");
    Check(!await member.EnterNetworkRoomAsync(invite with { Token = new string('0', 64) }, ct), "invalid ticket rejected");
    Check(await member.EnterNetworkRoomAsync(invite, ct), "guest admitted");
    using var writer = await MirrorPublisher.ConnectMemberAsync(member, ct);
    await member.ReadRosterAsync(ct);
    await using var sub = await MirrorSubscriber.ConnectRoomAsync(member, new(), [role], ct);
    await ReadFrame(sub, 1);
    Check(!(await writer.PublishActorProfileAsync(profile, ct)).Accepted, "viewer write denied");
    Check(!await member.AssignControllerAsync(role, member.Id, ct), "self-grant denied");
    Console.WriteLine(member.Id);
    await Console.In.ReadLineAsync(ct);
    await member.ReadRosterAsync(ct);
    var ack = await writer.PublishActorProfileAsync(profile, ct);
    Check(ack.Accepted && (await writer.PublishActorStateAsync(profile, Frame(2), ack.Revision, ct)).Accepted, "guest writes");
    Console.WriteLine("written");
    await Console.In.ReadLineAsync(ct);
    Check(!(await writer.PublishActorStateAsync(profile, Frame(3), ack.Revision, ct)).Accepted, "revocation enforced");
    Console.WriteLine("revoked");
    await Console.In.ReadLineAsync(ct);
    await writer.ReconnectAsync(ct);
    Check((await member.ReadRosterAsync(ct)).Roles.Single().Controller == Guid.Empty, "publisher resume and disconnect release");
    await member.LeaveAsync(ct);
    return;
}
using var host = await MirrorPublisher.ConnectRoomAsync(relay, ct);
var admin = host.RoomAccess.Member;
var ticket = await admin.OpenNetworkRoomAsync(ct);
var initial = await host.PublishActorProfileAsync(profile, ct);
Check(initial.Accepted && (await host.PublishActorStateAsync(profile, Frame(1), initial.Revision, ct)).Accepted, "host publishes");
var observer = new MirrorRoomMember(relay, ticket.RoomCode, "QA observer");
Check(await observer.EnterNetworkRoomAsync(ticket, ct), "independent observer joins");
await observer.ReadRosterAsync(ct);
await admin.ReadRosterAsync(ct);
await using var observe = await MirrorSubscriber.ConnectRoomAsync(observer, new(), [role], ct);
await using var hostSub = await MirrorSubscriber.ConnectRoomAsync(admin, new(), [role], ct);
await ReadFrame(observe, 1);
await ReadFrame(hostSub, 1);
var info = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false };
foreach (var arg in new[] { Assembly.GetExecutingAssembly().Location, relay.AbsoluteUri, "guest" }) info.ArgumentList.Add(arg);
using var child = Process.Start(info);
await child.StandardInput.WriteLineAsync(ticket.ToString());
var id = Guid.Parse(await child.StandardOutput.ReadLineAsync(ct));
Check(await admin.AssignControllerAsync(role, id, ct), "host delegates");
Check(!(await host.PublishActorStateAsync(profile, Frame(9), initial.Revision, ct)).Accepted, "concurrent host write denied");
await child.StandardInput.WriteLineAsync("control");
Check(await child.StandardOutput.ReadLineAsync(ct) == "written", "guest action acknowledged");
await ReadFrame(observe, 2);
await ReadFrame(hostSub, 2);
Check(await admin.AssignControllerAsync(role, Guid.Empty, ct), "host reclaims");
await child.StandardInput.WriteLineAsync("revoke");
Check(await child.StandardOutput.ReadLineAsync(ct) == "revoked", "revocation observed");
Check(await admin.AssignControllerAsync(role, id, ct), "reassign before transport drop");
await child.StandardInput.WriteLineAsync("disconnect");
await child.WaitForExitAsync(ct);
Check(child.ExitCode == 0, "guest process completed");
Check(!(await admin.ReadRosterAsync(ct)).Members.Any(m => m.Id == id), "leave removes member");
var fresh = await host.PublishActorProfileAsync(profile, ct);
Check((await host.PublishActorStateAsync(profile, Frame(4), fresh.Revision, ct)).Accepted, "host resumes writes");
await ReadFrame(observe, 4);
await host.EndAsync(ct);
Check(!await observer.EnterNetworkRoomAsync(ticket, ct), "closed room refuses ticket");
