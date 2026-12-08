#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Lumina.Excel.Sheets;
using TimelineRecorder.Timeline;
using NativeCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using CharacterModes = FFXIVClientStructs.FFXIV.Client.Game.Character.CharacterModes;

namespace TimelineRecorder.Game.Hyperborea;

// Mount lookup from Hyperborea CompassWindow / Utils (1279c624, BSD-3-Clause).
// Model linkage follows CGF VehicleMountResources.
internal sealed record HyMountOption(ushort Id, string Name, uint ModelId, uint Icon);

internal sealed class HyMountCatalog(IDataManager data)
{
    private HyMountOption[]? entries;

    internal IEnumerable<HyMountOption> Search(string query)
    {
        query = query.Trim();
        return (entries ??= Index(data.GetExcelSheet<Mount>()))
            .Where(row => query.Length == 0 || row.Id.ToString() == query ||
                row.Name.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    internal static HyMountOption[] Index(IEnumerable<Mount> mounts) => mounts
        .Where(row => row.RowId is > 0 and <= (uint)short.MaxValue && row.ModelChara.RowId != 0 &&
            row.ModelChara.ValueNullable is { Model: > 0 })
        .Select(row => new HyMountOption((ushort)row.RowId, row.Singular.ExtractText(), row.ModelChara.RowId, row.Icon))
        .Where(row => !string.IsNullOrWhiteSpace(row.Name)).ToArray();
}

internal sealed unsafe class HyMounts(IFramework framework, HyLocalActorAccess access, IDataManager data,
    Func<bool> sceneChanging)
{
    private readonly HyMountCatalog catalog = new(data);
    private HyLocalActorAccess.Lease? lease;
    private NativeMountTransition transition = new();
    private ActorMountFrame? original;
    private ActorMountFrame? requested;
    private bool restoring;
    private long deadline;

    internal HyMountCatalog Catalog => catalog;
    internal string Status { get; private set; } = "";
    internal bool HasState => lease != null;

    internal void QueueMount(ushort id) => _ = framework.RunOnFrameworkThread(() => Set(id));
    internal void QueueRestore() => _ = framework.RunOnFrameworkThread(RequestRestore);

    private void Set(ushort id)
    {
        if (sceneChanging() || restoring) { Status = "等待当前场景或坐骑恢复。"; return; }
        if (id != 0 && catalog.Search(id.ToString()).All(row => row.Id != id))
        { Status = "坐骑缺少可用的本地模型。"; return; }
        if (!access.Activate(out var actor, out var snapshot) || actor == null || snapshot == null)
        { Status = access.Status; return; }
        var native = (NativeCharacter*)actor.Address;
        if (!IsCompatibleRider(native))
        { Status = "当前体型没有已接入的骑乘兼容路径。"; return; }
        if (lease != null && access.Resolve(lease) == null) Forget();
        if (lease == null)
        {
            original = NativeMountTransition.Read(native);
            if (original == null)
            { Status = "当前坐骑正在重绘，等待读取原始骑乘状态。"; return; }
            lease = snapshot;
        }
        requested = new(id, 0, 1);
        deadline = Environment.TickCount64 + 5000;
        Status = id == 0 ? "等待解除坐骑。" : "等待骑乘模型和原生坐骑对象。";
    }

    internal void RequestRestore()
    {
        if (lease == null || restoring) return;
        requested = original;
        restoring = true;
        deadline = Environment.TickCount64 + 5000;
        Status = "等待恢复原始骑乘状态。";
    }

    internal void Advance()
    {
        if (lease == null || requested is not { } desired) return;
        var player = access.Resolve(lease, restoring);
        if (player == null)
        {
            Status = access.Status;
            if (Environment.TickCount64 >= deadline) { requested = null; restoring = false; }
            return;
        }
        var actor = (NativeCharacter*)player.Address;
        if (!IsCompatibleRider(actor))
        {
            Status = "当前模型已更换，暂停骑乘写入。";
            if (Environment.TickCount64 >= deadline) { requested = null; restoring = false; }
            return;
        }
        if (transition.TryApply(actor, desired))
        {
            requested = null;
            bool wasRestoring = restoring;
            if (wasRestoring) Forget();
            Status = wasRestoring ? "已恢复原始骑乘状态。" : desired.Id == 0 ? "已读回下马状态。" : "已读回骑乘模型。";
            return;
        }
        if (Environment.TickCount64 < deadline) return;
        if (!restoring) { RequestRestore(); return; }
        requested = null;
        restoring = false;
        Status = "未能确认骑乘恢复。可重新选择「恢复进入前坐骑」。";
    }

    internal void Forget()
    {
        lease = null;
        requested = original = null;
        restoring = false;
        transition = new();
    }

    private static bool IsCompatibleRider(NativeCharacter* actor)
    {
        var draw = actor->GameObject.DrawObject;
        return actor->GameObject.ObjectKind == ObjectKind.Pc &&
            actor->Mode is CharacterModes.Normal or CharacterModes.Mounted &&
            draw != null && draw->Object.GetObjectType() == FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.CharacterBase &&
            ((CharacterBase*)draw)->GetModelType() == CharacterBase.ModelType.Human;
    }
}
