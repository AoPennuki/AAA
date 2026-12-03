#nullable enable
using System;

namespace TimelineRecorder.Game;

public enum SceneVfxStage { WaitingResource, WaitingStart, Running, Hidden, Paused, Ended, NoPlayback, Lost }

public readonly record struct SceneVfxNativeState(SceneVfxStage Stage, nint ObjectAddress,
    nint ResourceAddress, byte? LoadState, uint ResourceFlags, ulong Job, float Speed, float? Alpha,
    byte? SceneFlags, nint Caster, nint Target, int StartRequests)
{
    internal string Description => Stage switch
    {
        SceneVfxStage.WaitingResource => "等待原生特效资源",
        SceneVfxStage.WaitingStart => "原生资源已就绪，等待播放",
        SceneVfxStage.Running => "原生特效正在运行，画面显示需观察",
        SceneVfxStage.Hidden => "已请求隐藏特效",
        SceneVfxStage.Paused => "原生特效已暂停",
        SceneVfxStage.Ended => "特效已结束，可预览重播",
        SceneVfxStage.NoPlayback => "原生播放超时，请核对资源用途、绑定和可见性",
        _ => "原生实例在观察到播放前已失效",
    };
}

internal sealed class SceneVfxPlaybackState
{
    private long? startDeadline;
    private bool startedBeforeReady;
    private bool observedRunning;
    private int startRequests;

    internal int StartRequests => startRequests;
    internal bool ObservedRunning => observedRunning;

    internal bool RequestStart(bool sceneVfx, bool running, bool ready, bool playing)
    {
        if (!sceneVfx || !playing) return false;
        if (startRequests == 0)
        {
            // Allocation may already report active. VFXEditor still submits the first scheduler start.
            startedBeforeReady = !ready;
            startRequests++;
            return true;
        }
        if (running || observedRunning || startRequests != 1 || !startedBeforeReady || !ready) return false;
        startRequests++;
        return true;
    }

    internal SceneVfxStage Observe(bool running, bool ready, bool visible, bool paused, long now)
    {
        observedRunning |= running;
        if (!visible || paused)
        {
            startDeadline = null;
            return visible ? SceneVfxStage.Paused : SceneVfxStage.Hidden;
        }
        if (running) return SceneVfxStage.Running;
        if (observedRunning) return SceneVfxStage.Ended;
        startDeadline ??= now + 5000;
        if (now >= startDeadline.Value) return SceneVfxStage.NoPlayback;
        return ready ? SceneVfxStage.WaitingStart : SceneVfxStage.WaitingResource;
    }
}
