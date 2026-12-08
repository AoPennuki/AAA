using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Brio.Core;
using Brio.Game.WorldObjects.Interop;
using Brio.Game.WorldObjects.Objects;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Lumina.Data.Files;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;

internal static unsafe class ScenePlacementReadinessProbe
{
    private static int transforms, culls;

    [UnmanagedCallersOnly]
    private static void TransformDraw(BgObject* draw, byte unused) => transforms++;
    [UnmanagedCallersOnly]
    private static void CullDraw(BgObject* draw) => culls++;

    internal static void Verify(string sqpack)
    {
        nint* vtable = stackalloc nint[25];
        vtable[6] = (nint)(delegate* unmanaged<BgObject*, void>)&CullDraw;
        vtable[7] = (nint)(delegate* unmanaged<BgObject*, byte, void>)&TransformDraw;
        ModelResourceHandle resource = default;
        resource.LoadState = 5;
        BgObjectEx draw = default;
        draw.VirtualTable = (BgObject.BgObjectVirtualTable*)vtable;
        draw.BaseObject.ModelResourceHandle = &resource;
        var model = (BGOObject)RuntimeHelpers.GetUninitializedObject(typeof(BGOObject));
        model.BgObject = &draw;
        var origin = new Transform { Position = new(10, 20, 30), Rotation = Quaternion.Identity, Scale = Vector3.One };
        var edited = new Transform { Position = new(14, 18, 33), Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, .6f), Scale = new(1.5f) };
        model.IsVisible = true;
        model.SetTransform(origin);
        model.SetTransform(edited);
        model.FinishPendingPlacement();
        Verify(transforms == 0 && culls == 0, "A loading resource must not receive unsafe renderer calls.");
        draw.BaseObject.Position = Vector3.Zero;
        draw.BaseObject.IsVisible = false;
        draw.Transparency = 255;
        resource.LoadState = 7;
        model.FinishPendingPlacement();
        model.FinishPendingPlacement();
        Verify(transforms == 1 && culls == 1 && (Vector3)draw.BaseObject.Position == edited.Position &&
            (Vector3)draw.BaseObject.Scale == edited.Scale && (Quaternion)draw.BaseObject.Rotation == edited.Rotation &&
            draw.BaseObject.IsVisible && draw.Transparency == 0, "Readiness must commit the latest transform, culling and visibility exactly once.");

        resource.LoadState = 3;
        using var group = new WorldModelAssembly("model.mdl", [new("model.mdl", Vector3.Zero, Quaternion.Identity, Vector3.One)], origin);
        group.IsVisible = false;
        int budget = 1;
        long ticks = long.MaxValue;
        group.CreateBatch(ref budget, ref ticks, (_, _) => model, _ => { });
        group.IsVisible = true;
        group.Update();
        Verify(group.IsComplete && group.ReadyParts == 0 && draw.Transparency == 255 && group.GetPartPlacements(null).Count == 0,
            "A visible assembly must stay hidden while any part is loading.");
        resource.LoadState = 7;
        group.Update();
        Verify(group.ReadyParts == 1 && draw.BaseObject.IsVisible && (Vector3)draw.BaseObject.Position == origin.Position,
            "A ready assembly must show its committed placement.");
        model.ForgetNative();
        Console.WriteLine("PASS slow native model allocation, edits before readiness, culling, visibility and assembly readiness over SDK fields and renderer callbacks.");

        using var game = new Lumina.GameData(sqpack, new() { CacheFileResources = false });
        string[] paths = [
            "bg/ex3/01_nvt_n4/fld/n4fd/bgparts/n4fd_b2_msk11.mdl",
            "bg/ex1/03_abr_a2/fld/a2f2/bgparts/a2f2_b0_box01.mdl",
            "bgcommon/nature/earth/bgparts/earth01.mdl"
        ];
        foreach (string path in paths)
        {
            var file = game.GetFile<MdlFile>(path) ?? throw new InvalidOperationException(path);
            var materials = file.MaterialNameOffsets.Select(offset =>
            {
                int index = checked((int)offset);
                int end = Array.IndexOf(file.Strings, (byte)0, index);
                return Encoding.UTF8.GetString(file.Strings, index, end - index);
            });
            Verify(file.Lods.Length != 0 && file.ModelHeader.MeshCount > 0, "The specified model is missing its geometry: " + path);
            Console.WriteLine($"SqPack {path}: meshes={file.ModelHeader.MeshCount}, bounds=[{string.Join(',', file.ModelBoundingBoxes.Min.Take(3))}] .. [{string.Join(',', file.ModelBoundingBoxes.Max.Take(3))}], materials={string.Join(',', materials)}");
        }
        Verify(game.FileExists("bgcommon/nature/earth/shared/for_bg/earth01.sgb"), "Missing sample shared group.");
        Console.WriteLine("PASS three installed model files and one shared group. Game viewport NOT RUN.");
    }

    private static void Verify(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
