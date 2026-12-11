using System.Numerics;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;

if (args is ["--dof-camera-pointer"])
{
    CameraHandoffProbe.VerifyStickyDof();
    CameraHandoffProbe.VerifyDofTrackPreview();
    CameraGestureProbe.Verify();
    return;
}

if (args is ["--scene-vfx-take"])
{
    SceneVfxTakeProbe.Verify();
    return;
}

if (args is ["--scene-placement", var placementPack])
{
    ScenePlacementReadinessProbe.Verify(placementPack);
    return;
}

if (args is ["--world-index-boot", var indexSqpack, var indexCache])
{
    WorldIndexBootProbe.Verify(indexSqpack, indexCache).GetAwaiter().GetResult();
    return;
}

if (args is ["--environment-client", var environmentImage])
{
    EnvironmentClientProbe.Verify(environmentImage);
    EnvironmentSettingsProbe.Verify();
    return;
}

if (args is ["--hy-action-sqpack", var hyActionSqPack])
{
    HyActionProbe.Verify(hyActionSqPack);
    return;
}

if (args is ["--hy-map-sqpack", var hyGameImage, var hySqPack])
{
    HyMapResourceProbe.Verify(hyGameImage, hySqPack);
    return;
}

if (args is ["--world-assembly-sqpack", var sqpack, var assemblyProject])
{
    TrajectoryProbe.VerifyWorldAssemblyResources(sqpack, assemblyProject);
    return;
}

if (args is ["--airship-assemblies", var airshipSqpack])
{
    TrajectoryProbe.VerifyAirshipAssemblies(airshipSqpack);
    return;
}

if (args is ["--world-model-assemblies"])
{
    TrajectoryProbe.VerifyWorldAssemblyPicker();
    return;
}

if (args is ["--evercold-catalog"] or ["--evercold-catalog", _])
{
    EvercoldCatalogProbe.Verify(args.Length == 2 ? args[1] : null);
    return;
}

if (args is ["--move-controller"])
{
    MoveControllerProbe.Verify();
    return;
}

if (args is ["--aoi"])
{
    AoiProbe.Verify();
    return;
}

if (args is ["--camera-client-image", var clientImage])
{
    CameraGestureProbe.Verify();
    CameraGestureProbe.VerifyClientImage(clientImage);
    return;
}

foreach (bool nativeHinge in new[] { false, true })
foreach (BodyEffector hand in new[] { BodyEffector.LeftHand, BodyEffector.RightHand })
foreach (bool oppositeHandPinned in new[] { false, true })
foreach (int direction in new[] { 1, -1 })
{
    var rig = Rig(nativeHinge: nativeHinge);
    var initial = ActorFullBodyIk.RestTargets(rig, new Dictionary<ActorBoneId, ActorBoneAdjustment>());
    var targets = initial.Where(x => x.Key.IsFoot || x.Key == hand || oppositeHandPinned).ToDictionary();
    var pose = new Dictionary<ActorBoneId, ActorBoneAdjustment>();
    var initialJoints = Calculate(rig, pose);
    int wrist = rig.Effectors[hand], elbow = rig.Joints[wrist].Parent, shoulder = rig.Joints[elbow].Parent;
    var pivot = initialJoints[shoulder].Position;
    var side = hand == BodyEffector.LeftHand ? 1f : -1f;
    Vector3? previousWrist = null, previousElbow = null;
    Quaternion? previousRotation = null;
    float worstJump = 0, worstAngle = 0, maximumPinError = 0, startHeight = 0, endHeight = 0;
    int frozen = 0, longestFreeze = 0, failed = 0;
    for (int i = 0; i <= 100; i++)
    {
        float angle = direction * (80 - 160 * i / 100f) * MathF.PI / 180f;
        var request = pivot + new Vector3(side * 2 * MathF.Cos(angle), 2 * MathF.Sin(angle), .1f);
        if (ActorFullBodyIk.TryMoveTarget(rig, targets, hand, targets[hand].Position, request,
                out var result, out _, out _)) pose = result;
        else failed++;
        var points = Calculate(rig, pose);
        var end = points[wrist].Position;
        endHeight = end.Y;
        if (i == 0) startHeight = endHeight;
        if (previousWrist is { } previous)
        {
            float step = Vector3.Distance(end, previous);
            frozen = step < .00003f ? frozen + 1 : 0;
            longestFreeze = Math.Max(frozen, longestFreeze);
            worstJump = Math.Max(worstJump, Math.Max(step, Vector3.Distance(points[elbow].Position, previousElbow!.Value)));
            worstAngle = Math.Max(worstAngle, 2 * MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(points[wrist].Rotation,
                previousRotation!.Value)), 0, 1)) * 180 / MathF.PI);
        }
        previousWrist = end;
        previousElbow = points[elbow].Position;
        previousRotation = points[wrist].Rotation;
        foreach (var pin in targets.Where(pin => pin.Key != hand))
            maximumPinError = Math.Max(maximumPinError, Vector3.Distance(points[rig.Effectors[pin.Key]].Position, pin.Value.Position));
    }
    float directionalTravel = direction * (startHeight - endHeight);
    Console.WriteLine($"hinge={nativeHinge} hand={hand.BoneName} fourthPin={oppositeHandPinned} direction={direction} failed={failed} frozen={longestFreeze} jointJump={worstJump:F5} wristAngle={worstAngle:F2} pinError={maximumPinError:F5} travel={directionalTravel:F5}");
    if (failed != 0 || longestFreeze != 0 || worstJump > .032f || worstAngle > 4f ||
        maximumPinError > ActorFullBodyIk.DragTolerance || directionalTravel < 1f)
        Environment.ExitCode = 1;
}

foreach (var hand in new[] { BodyEffector.LeftHand, BodyEffector.RightHand })
{
    var rig = Rig(nativeHinge: true);
    var pose = new Dictionary<ActorBoneId, ActorBoneAdjustment>();
    var targets = ActorFullBodyIk.RestTargets(rig, pose);
    int wrist = rig.Effectors[hand], elbow = rig.Joints[wrist].Parent, shoulder = rig.Joints[elbow].Parent;
    var points = Calculate(rig, pose);
    var pivot = points[shoulder].Position;
    var normal = Vector3.Normalize(points[wrist].Position - pivot);
    var tangent = Vector3.Normalize(Vector3.Cross(Vector3.UnitZ, normal));
    float rest = Vector3.Distance(pivot, points[wrist].Position);
    int failed = 0;
    float worstJump = 0, worstPin = 0;
    for (int i = 0; i <= 120; i++)
    {
        float arc = i * MathF.PI / 120;
        float radius = rest + .30f * MathF.Sin(arc);
        var target = pivot + radius * (normal * MathF.Cos(.18f * MathF.Sin(arc)) +
            tangent * MathF.Sin(.18f * MathF.Sin(arc)));
        if (ActorFullBodyIk.TryMoveTarget(rig, targets, hand, targets[hand].Position, target,
                out var result, out _, out _)) pose = result;
        else failed++;
        var next = Calculate(rig, pose);
        worstJump = Math.Max(worstJump, Math.Max(Vector3.Distance(points[wrist].Position, next[wrist].Position),
            Vector3.Distance(points[elbow].Position, next[elbow].Position)));
        foreach (var pin in targets.Where(pin => pin.Key != hand))
            worstPin = Math.Max(worstPin, Vector3.Distance(next[rig.Effectors[pin.Key]].Position, pin.Value.Position));
        points = next;
    }
    Console.WriteLine($"reach crossing {hand.BoneName}: failed={failed} jointJump={worstJump:F5} pinError={worstPin:F5} returnError={Vector3.Distance(points[wrist].Position, pivot + rest * normal):F5}");
    if (worstJump > .06f || worstPin > ActorFullBodyIk.DragTolerance ||
        Vector3.Distance(points[wrist].Position, pivot + rest * normal) > ActorFullBodyIk.DragTolerance)
        Environment.ExitCode = 1;
}

RootSourceProbe.Verify();
CameraHandoffProbe.Verify();
EnvironmentSettingsProbe.Verify();
WorldModelPickerProbe.Verify();
CameraBakeProbe.Verify();
ActorToolkitProbe.Verify();
ActorTransportProbe.Verify();
ActorToolkitProbe.VerifyMirrorClearProtection();
TrajectoryProbe.Verify();
CameraGestureProbe.Verify();
RouteGroupPointerProbe.Verify();
NestedRouteGroupProbe.Verify();
MapLayerProbe.Verify();
MapStageIntegrationProbe.Verify();

var pluginAssembly = typeof(TimelineRecorder.Recording.TimelineController).Assembly;
var worldPanel = pluginAssembly.GetType("TimelineRecorder.Ui.DirectorPropertiesPanel", throwOnError: true)!;
const System.Reflection.BindingFlags panelMethods = System.Reflection.BindingFlags.Instance |
    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
bool hiddenMap = worldPanel.GetMethod("DrawLocalMapLayers", panelMethods) == null &&
    worldPanel.GetMethod("DrawLocalMapDiagnostics", panelMethods) == null &&
    worldPanel.GetMethod("DrawPrimaryMapStage", panelMethods) == null;
bool environmentAvailable = worldPanel.GetMethod("DrawWorldWorkspaceTools", panelMethods) != null &&
    worldPanel.GetMethod("DrawEnvironmentVisuals", panelMethods) == null &&
    pluginAssembly.GetType("TimelineRecorder.Ui.PluginWindow", throwOnError: true)!
        .GetProperty("OpenExternalEnvironment", panelMethods)?.PropertyType == typeof(Func<bool>);
var ktisisAssembly = System.Reflection.Assembly.Load("Aaa.Ktisis");
var ktisisRuntime = ktisisAssembly.GetType("Ktisis.Ktisis", throwOnError: true)!;
bool integrated = typeof(IDisposable).IsAssignableFrom(ktisisRuntime) &&
    !typeof(Dalamud.Plugin.IDalamudPlugin).IsAssignableFrom(ktisisRuntime) &&
    ktisisAssembly.GetManifestResourceNames().Contains("Ktisis.Data.Schema.Views.xml") &&
    ktisisAssembly.GetManifestResourceNames().Any(name => name.StartsWith("Ktisis.Localization.Data.", StringComparison.Ordinal));
bool publicResources = !pluginAssembly.GetManifestResourceNames().Any(name =>
    name is "AAA.BoneNames.json" or "AAA.ModelNameHints.json" or "AAA.VfxPaths758.json" ||
    name.EndsWith(".LegacyTattoo.png", StringComparison.Ordinal));
bool publicAssembly = hiddenMap && environmentAvailable && publicResources && integrated;
Console.WriteLine($"{(publicAssembly ? "PASS" : "FAIL")} public DLL: map UI absent={hiddenMap}, Ktisis environment entry={environmentAvailable}, excluded assets absent={publicResources}");
Console.WriteLine($"{(integrated ? "PASS" : "FAIL")} bundled Ktisis retains original workspace resources and registers no plugin entry");
if (!publicAssembly) Environment.ExitCode = 1;


static BodyIkPose[] Calculate(BodyIkRig rig, Dictionary<ActorBoneId, ActorBoneAdjustment> edits) =>
    ActorFullBodyIk.Forward(rig, rig.Joints.Select(j => edits.GetValueOrDefault(j.Bone).Position ?? j.Position).ToArray(),
        rig.Joints.Select(j => edits.GetValueOrDefault(j.Bone).Rotation ?? j.Rotation).ToArray());

static BodyIkRig Rig(bool nativeHinge)
{
    BodyIkJoint J(string name, int parent, float x, float y, float z, float swing = 2.4f) =>
        new(new(name, 0, ActorBoneSlot.Character), parent, new(x,y,z), Quaternion.Identity, Vector3.One, swing,
            nativeHinge ? Quaternion.Identity : null);
    return new(
        [
            J("n_root", -1, 0, 0, 0, 0), J("n_hara", 0, 0, 1, 0, .5f), J("j_kosi", 1, 0, 0, 0, .5f),
            J("j_sebo_a", 1, 0, .33f, 0, .5f), J("j_sako_l", 3, .05f, .24f, 0, .65f),
            J("j_ude_a_l", 4, .18f, 0, 0), J("j_ude_b_l", 5, .29f, -.12f, .04f), J("j_te_l", 6, .23f, -.15f, -.01f, 0),
            J("j_sako_r", 3, -.05f, .24f, 0, .65f), J("j_ude_a_r", 8, -.18f, 0, 0),
            J("j_ude_b_r", 9, -.29f, -.11f, .04f), J("j_te_r", 10, -.23f, -.14f, -.01f, 0),
            J("j_asi_a_l", 2, .15f, 0, 0), J("j_asi_c_l", 12, 0, -.46f, .08f), J("j_asi_d_l", 13, 0, -.45f, -.08f, 0),
            J("j_asi_a_r", 2, -.15f, 0, 0), J("j_asi_c_r", 15, 0, -.46f, .08f), J("j_asi_d_r", 16, 0, -.45f, -.08f, 0),
        ],
        new Dictionary<BodyEffector, int> { [BodyEffector.LeftHand] = 7, [BodyEffector.RightHand] = 11,
            [BodyEffector.LeftFoot] = 14, [BodyEffector.RightFoot] = 17 }, 1, Matrix4x4.Identity);
}
