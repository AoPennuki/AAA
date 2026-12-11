using System;
using Dalamud.Game.Config;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

// GPose eye-opening parameters; no bone animation tracks are read or written.
public sealed class NativeEyeDriver : IDisposable
{
    private readonly IClientState client;
    private readonly IGameConfig config;
    private readonly ISigScanner? scanner;
    private readonly IPluginLog? log;
    private readonly IObjectTable? objects;
    private readonly ITargetManager? targets;
    private readonly bool synchronizeConfig;
    private readonly GposeNativeEyeBridge? nativeBridge;
    private string? nativeError;
    private bool captured, yielded, timelineOverride;
    private nint capturedActor;
    private string? bindingKey;
    private NativeEyeKeyframe? original, last;
    public string Status { get; private set; } = "原生眼开度尚未读取。";
    public bool HasNativeActorAccess => nativeBridge != null && objects != null;
    public NativeEyeDriver(IClientState client, IGameConfig config, ISigScanner? scanner = null, IPluginLog? log = null, IObjectTable? objects = null, ITargetManager? targets = null, bool synchronizeConfig = true)
    {
        this.client = client; this.config = config; this.scanner = scanner; this.log = log; this.objects = objects; this.targets = targets; this.synchronizeConfig = synchronizeConfig;
        if (scanner != null && log != null) { nativeBridge = new(scanner, log); if (objects != null && targets != null) nativeBridge.ConfigureResolver(objects, targets); }
    }
    internal NativeEyeDriver? CreatePlaybackSibling(Func<ActorBinding, ICharacter?>? remoteResolver = null)
    {
        if (nativeBridge == null || scanner == null || log == null || objects == null || targets == null) return null;
        var sibling = new NativeEyeDriver(client, config, scanner, log, objects, targets, synchronizeConfig: false);
        sibling.nativeBridge!.ResolveRemoteCarrier = remoteResolver;
        return sibling;
    }
    internal bool OwnsTrackingOverride(string key) =>
        bindingKey == key && captured && !yielded && last is { Tracking: true };

    internal static string PlaybackKey(ActorBinding binding) =>
        $"{binding.GameObjectId}:{binding.EntityId}:{binding.ObjectIndex}:{binding.DataId}:{binding.ObjectKind}:{binding.Name}";
    internal void ResetForBinding(ActorBinding binding, bool ownsConfig)
    {
        if (nativeBridge == null ? ownsConfig : bindingKey == PlaybackKey(binding)) Reset();
    }
    public void SetBinding(ActorBinding? binding)
    {
        if (nativeBridge == null) return;
        string? key = binding == null ? null : PlaybackKey(binding);
        if (key == bindingKey) return;
        Reset(); bindingKey = key;
        nativeBridge.SetBinding(binding == null ? null : new ActorBinding { Source=binding.Source, Name=binding.Name,
            ObjectKind=binding.ObjectKind, GameObjectId=binding.GameObjectId, EntityId=binding.EntityId,
            DataId=binding.DataId, ObjectIndex=binding.ObjectIndex, NativeAddress=binding.NativeAddress,
            LocalEntityGeneration=binding.LocalEntityGeneration });
    }
    public bool TryRead(out NativeEyeKeyframe frame)
    {
        frame = new();
        if (!client.IsGPosing && (!HasNativeActorAccess || bindingKey == null))
        { Status = "普通场景眼开度需要绑定角色及可用的原生参数入口。"; return false; }
        if (nativeBridge != null)
        {
            if (!nativeBridge.TryRead(out var live)) { Status = nativeError = nativeBridge.Status; return false; }
            frame = live;
            if (captured && capturedActor != nativeBridge.TargetActor)
            { captured = yielded = false; original = last = null; capturedActor = 0; }
        }
        else
        {
            if (!config.TryGet(UiConfigOption.GroupPoseEyelidTracking, out uint tracking)
                || !config.TryGet(UiConfigOption.GroupPoseEnableEyelidManulOpening, out uint manual)
                || !config.TryGet(UiConfigOption.GroupPoseEyelidOpeningL, out uint left)
                || !config.TryGet(UiConfigOption.GroupPoseEyelidOpeningR, out uint right))
            { Status = "当前无法读取 GPose 原生眼开度。"; return false; }
            frame.Tracking = tracking != 0; frame.TrackingIntensity = Math.Clamp(tracking, 0u, 100u); frame.ManualOpening = manual != 0;
            frame.LeftOpening = Math.Clamp(left, 0u, 100u); frame.RightOpening = Math.Clamp(right, 0u, 100u);
        }
        if (captured && !yielded && last != null && !Same(frame, last))
        { yielded = true; Status = "眼开度被外部修改，已让出控制。"; }
        else if (!yielded) Status = nativeError ?? (nativeBridge != null ? nativeBridge.Status : "已读取 GPose 原生眼开度配置。");
        return true;
    }
    internal bool TryApplyTimeline(NativeEyeKeyframe frame)
    {
        if (frame.CopyLiveOverride() is not { } control)
        {
            if (timelineOverride) Reset();
            return true;
        }
        bool wasOverriding = timelineOverride;
        bool applied = TryApply(control);
        timelineOverride = applied || (wasOverriding && captured);
        return applied;
    }

    public bool TryApply(NativeEyeKeyframe frame)
    {
        if (!float.IsFinite(frame.LeftOpening) || !float.IsFinite(frame.RightOpening)
            || (frame.TrackingIntensity.HasValue && !float.IsFinite(frame.TrackingIntensity.Value)) || !TryRead(out var current)) return false;
        timelineOverride = false;
        // A new edit or playback sample explicitly takes control again. Preserve
        // the external state as the new baseline rather than locking out writes.
        if (yielded) { captured = yielded = false; original = last = null; }
        bool initiallyCaptured = !captured;
        if (!captured) { original = current; capturedActor = nativeBridge?.TargetActor ?? 0; captured = true; }
        float tracking = Math.Clamp(frame.TrackingIntensity ?? (frame.Tracking ? 1f : 0f), 0f, 100f);
        float left = Math.Clamp(frame.LeftOpening, 0f, 100f), right = Math.Clamp(frame.RightOpening, 0f, 100f);
        // Client setters accept floats. Only the config-only fallback is integer-valued.
        if (nativeBridge == null) { tracking = (uint)tracking; left = (uint)left; right = (uint)right; }
        var next = new NativeEyeKeyframe { Tracking = frame.Tracking, TrackingIntensity = tracking, ManualOpening = frame.ManualOpening,
            LeftOpening = left, RightOpening = right };
        bool applied = nativeBridge?.TryApply(next, current) ?? true;
        if (!applied) { nativeError = nativeBridge!.Status; Status = "角色眼开度未更新：" + nativeError; return false; }
        bool configWritten = !synchronizeConfig || !client.IsGPosing ||
            (!initiallyCaptured && Same(next, current)) || TryWriteConfig(next);
        if (!configWritten && nativeBridge == null) { Status = "无法写入 GPose 眼开度配置。"; return false; }
        last = next; nativeError = null;
        Status = configWritten ? "已应用绑定角色的原生眼开度参数。" : "已更新角色眼开度；GPose 配置同步失败。";
        return true;
    }
    public void Reset()
    {
        if (captured && !yielded && original != null && TryRead(out var current) && captured && !yielded && last != null && Same(current, last))
        { nativeBridge?.TryApply(original, current); if (synchronizeConfig && client.IsGPosing) TryWriteConfig(original); }
        captured = yielded = timelineOverride = false; capturedActor = 0; original = last = null;
    }
    private bool TryWriteConfig(NativeEyeKeyframe f)
    {
        try
        {
            config.Set(UiConfigOption.GroupPoseEyelidTracking, (uint)Math.Clamp(f.TrackingIntensity ?? (f.Tracking ? 1f : 0f), 0, 100));
            config.Set(UiConfigOption.GroupPoseEnableEyelidManulOpening, f.ManualOpening ? 1u : 0u);
            config.Set(UiConfigOption.GroupPoseEyelidOpeningL, (uint)f.LeftOpening);
            config.Set(UiConfigOption.GroupPoseEyelidOpeningR, (uint)f.RightOpening);
            return true;
        }
        catch (Exception) { return false; }
    }
    private static bool Same(NativeEyeKeyframe a, NativeEyeKeyframe b) => a.SameLiveControls(b);
    public void Dispose() => Reset();
}
