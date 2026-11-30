#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Collections.Generic;
using TimelineRecorder.Game;
using TimelineRecorder.Entities;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Recording;
public sealed partial class TimelineController
{
    private ISceneObjectDriver? sceneObjectDriver;
    private List<SceneObjectEntry> sceneObjects=new();
    private readonly Dictionary<string, (SceneObjectEntry Entry, bool Ready)> sharedSceneObjects = new(StringComparer.Ordinal);
    private sealed record ActiveSceneCue(string Id, int Attempts = 0, double LastAttemptAt = 0,
        SceneObjectCreateResult? Result = null, string? Detail = null, bool ManualPreview = false);
    private double sceneClock;
    private readonly Dictionary<string, ActiveSceneCue> sceneActiveCues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SceneObjectKind?> vfxPlacementByPath = new(StringComparer.Ordinal);
    private const int MaxSceneCreateAttempts = 12;
    private const double SceneCreateRetryInterval = .2;
    private const double StaticVfxMinimumLoopInterval = 1;
    private string? selectedSceneTransformKeyId;
    private SceneObjectFrame? sceneFrameDraft;
    private float? editingSceneInitialAt;
    // Pausing on a draft must hold the authored value that was actually playing.
    private float? heldScenePlaybackFrame;
    private long sceneSelectionVersion;
    private sealed record SceneFrameEditorHistory(string Owner, long SelectionVersion, float Time, string? Key,
        string? Cue, float? InitialAt, float? PlaybackHold, SceneObjectFrame? Draft, SceneObjectEntry? Authored = null) : EditorUndoSnapshot;

    private sealed record SceneTransferHistory(SceneObjectEntry[] Entries, bool Remove) : EditorUndoSnapshot;

    private SceneFrameEditorHistory CaptureSceneEditor(string owner, float time) =>
        new(owner, sceneSelectionVersion, time, selectedSceneTransformKeyId, SelectedSceneCueId,
            editingSceneInitialAt, heldScenePlaybackFrame, sceneFrameDraft?.Clone());

    private bool IsCurrentSceneEditor(SceneFrameEditorHistory editor) =>
        editor.Owner == SelectedSceneObjectId && editor.SelectionVersion == sceneSelectionVersion;

    private SceneFrameEditorHistory CaptureSceneEditorCounterpart(SceneFrameEditorHistory editor)
    {
        var counterpart = IsCurrentSceneEditor(editor) ? CaptureSceneEditor(editor.Owner, editor.Time) : editor;
        return editor.Authored == null ? counterpart : counterpart with
        {
            Authored = sceneObjects.Find(entry => entry.Id == editor.Owner)?.Clone()
        };
    }

    private SceneFrameEditorHistory CaptureSceneFrameEdit(SceneObjectEntry entry, bool draftOnly)
    {
        var editor = entry.Id == SelectedSceneObjectId
            ? CaptureSceneEditor(entry.Id, DirectorCurrentTime)
            : new SceneFrameEditorHistory(entry.Id, sceneSelectionVersion, DirectorCurrentTime, null, null, null, null, null);
        return draftOnly ? editor : editor with { Authored = entry.Clone() };
    }

    private void BeginSceneFrameEdit(SceneObjectEntry entry, bool draftOnly) =>
        PushEditorUndoSnapshot(CaptureSceneFrameEdit(entry, draftOnly), clearRedo: true);

    private void RestoreSceneEditorHistory(SceneFrameEditorHistory editor)
    {
        int index = sceneObjects.FindIndex(entry => entry.Id == editor.Owner);
        if (index < 0) return;
        var entry = sceneObjects[index];
        bool changed = false;
        if (editor.Authored is { } saved)
        {
            var restored = saved.Clone();
            changed = PrepareSceneRestore(entry, restored);
            sceneObjects[index] = entry = restored;
        }

        bool editorPreviewChanged = false;
        if (IsCurrentSceneEditor(editor))
        {
            var previousDraft = sceneFrameDraft;
            sceneFrameDraft = editor.Draft?.Clone();
            if (AtScenePlayhead(editor.Time))
            {
                selectedSceneTransformKeyId = entry.Keys.Any(k => k.Id == editor.Key) ? editor.Key : null;
                SelectedSceneCueId = entry.Cues.Any(k => k.Id == editor.Cue) ? editor.Cue : null;
                editingSceneInitialAt = editor.InitialAt;
                heldScenePlaybackFrame = editor.PlaybackHold;
            }
            editorPreviewChanged = AtScenePlayhead(editor.Time) || previousDraft?.Time == DirectorCurrentTime ||
                sceneFrameDraft?.Time == DirectorCurrentTime;
        }
        if (changed)
            EvaluateSceneObject(entry, SceneOutputTime, useEditorPreview: true);
        else if (editorPreviewChanged && !IsDirectorPlaying)
            ApplySceneEditorPreview(entry, SceneObjectEditorFrame(entry));
    }

    // Selecting a key can move the editor cursor without seeking the playing or paused director.
    private float SceneOutputTime => IsDirectorPlaying || pausedPlayback?.Director == true
        ? directorPlaybackTime : DirectorCurrentTime;

    private bool CanApplySceneEditorFrame(SceneObjectEntry entry) =>
        SceneOutputTime == DirectorCurrentTime && !entry.DisabledTracks.Contains("scene-transform");

    private void ApplySceneEditorPreview(SceneObjectEntry entry, SceneObjectFrame frame)
    {
        if (CanApplySceneEditorFrame(entry) && sceneObjectDriver?.Contains(entry.Id) == true &&
            GetSceneCueId(entry, DirectorCurrentTime) != null)
            sceneObjectDriver.TryApply(entry.Id, VisibleSceneFrame(entry, frame));
    }
    public string? SelectedSceneTransformKeyId => SelectedSceneObject is { } entry ? SceneKeyAtPlayhead(entry)?.Id : null;
    public string? SelectedSceneCueId { get; private set; }
    public IReadOnlyList<SceneObjectEntry> SceneObjects=>sceneObjects;
    public string? SelectedSceneObjectId {get;private set;}
    public SceneObjectEntry? SelectedSceneObject=>sceneObjects.FirstOrDefault(x=>x.Id==SelectedSceneObjectId);
    public string SceneObjectStatus=>sceneObjectDriver?.Status??"世界物体后端未连接。";
    private float SceneObjectsDuration => sceneObjects.Where(entry => entry.Enabled &&
        (!entry.IsVfx || !entry.DisabledTracks.Contains("scene-cue"))).Select(entry => Math.Max(
            entry.DisabledTracks.Contains("scene-transform") ? 0 : entry.Keys.Select(key => key.Time).DefaultIfEmpty().Max(),
            entry.Cues.Select(cue => cue.Time).DefaultIfEmpty().Max())).DefaultIfEmpty().Max();

    public void AttachSceneObjectDriver(ISceneObjectDriver driver)
    {
        sceneObjectDriver?.Dispose();
        sceneActiveCues.Clear();
        sceneObjectDriver = driver;
    }
    public void SelectSceneObject(string id)
    {
        if (SelectedSceneObjectId == id || !sceneObjects.Any(x => x.Id == id)) return;
        LeaveSceneFrameEditor();
        SelectedSceneObjectId = id;
    }
    internal void ClearSceneObjectSelection()
    {
        if (SelectedSceneObjectId == null) return;
        LeaveSceneFrameEditor();
        SelectedSceneObjectId = null;
    }

    private bool HasSceneEditorPreviewAtCursor =>
        sceneFrameDraft?.Time == DirectorCurrentTime || editingSceneInitialAt == DirectorCurrentTime;

    private void LeaveSceneFrameEditor()
    {
        if (!IsDirectorPlaying && HasSceneEditorPreviewAtCursor && SelectedSceneObject is { } entry)
            ApplySceneEditorPreview(entry, entry.Sample(DirectorCurrentTime));
        sceneSelectionVersion++;
        ResetSceneFrameEditor();
    }

    internal void SelectSceneObjectInitial()
    {
        ResetSceneFrameEditor();
        editingSceneInitialAt = DirectorCurrentTime;
        if (!IsDirectorPlaying && SelectedSceneObject is { } entry) ApplySceneEditorPreview(entry, entry.Initial);
    }

    private void ResetSceneFrameEditor()
    {
        selectedSceneTransformKeyId = SelectedSceneCueId = null;
        sceneFrameDraft = null;
        editingSceneInitialAt = heldScenePlaybackFrame = null;
    }

    private bool AtScenePlayhead(float time) => time == DirectorCurrentTime;

    private SceneObjectFrame? SceneKeyAtPlayhead(SceneObjectEntry entry) => entry.Id == SelectedSceneObjectId
        ? entry.Keys.Find(k => k.Id == selectedSceneTransformKeyId && AtScenePlayhead(k.Time))
        : null;

    private bool EditingSceneInitial(SceneObjectEntry entry) => entry.Keys.Count == 0 ||
        (entry.Id == SelectedSceneObjectId && editingSceneInitialAt is { } time && AtScenePlayhead(time));

    private SceneObjectFrame ReadAuthoredFrameNearPlayhead(SceneObjectEntry entry) =>
        SceneKeyAtPlayhead(entry) ?? (EditingSceneInitial(entry) ? entry.Initial :
            entry.Id == SelectedSceneObjectId && sceneFrameDraft?.Time == DirectorCurrentTime ? sceneFrameDraft : entry.Sample(DirectorCurrentTime));

    internal SceneObjectFrame SceneObjectEditorFrame(SceneObjectEntry entry)
    {
        if (roomSceneFrames.TryGetValue(entry.Id, out var live)) return live;
        if (IsLiveSceneMirror(entry)) return entry.Initial;
        if (IsDirectorPlaying || heldScenePlaybackFrame == DirectorCurrentTime) return entry.Sample(DirectorCurrentTime);
        if (SceneKeyAtPlayhead(entry) is { } key) return key;
        if (EditingSceneInitial(entry)) return entry.Initial;
        if (entry.Id == SelectedSceneObjectId && sceneFrameDraft is { } draft && AtScenePlayhead(draft.Time)) return draft;
        return entry.Sample(DirectorCurrentTime);
    }

    internal void UpdateSceneObjectFrame(SceneObjectEntry entry, SceneObjectFrame frame, bool beginEdit, bool applyPreview = true)
    {
        if (!frame.Normalize()) return;
        if (EditRoomSceneFrame is { } editRoom)
        {
            bool saveLightSettings = entry.IsLight && !IsRoomSceneReplica(entry) &&
                SceneObjectEditorFrame(entry).LightSettings != frame.LightSettings;
            if (editRoom(entry, frame))
            {
                if (!saveLightSettings) return;
                // Keep unrelated live properties out of the owner's authored project.
                var authored = ReadAuthoredFrameNearPlayhead(entry).Clone();
                authored.LightSettings = frame.LightSettings;
                frame = authored;
                applyPreview = false;
            }
        }

        if (beginEdit)
            BeginSceneFrameEdit(entry, draftOnly: SceneKeyAtPlayhead(entry) == null && !EditingSceneInitial(entry));
        heldScenePlaybackFrame = null;
        if (SceneKeyAtPlayhead(entry) is { } key)
            entry.Keys[entry.Keys.IndexOf(key)] = frame;
        else if (EditingSceneInitial(entry))
            entry.Initial = frame;
        else if (entry.Id == SelectedSceneObjectId)
        {
            // Edits away from a selected key belong to the new playhead.
            frame.Time = DirectorCurrentTime;
            sceneFrameDraft = frame;
        }
        if (applyPreview && CanApplySceneEditorFrame(entry))
            sceneObjectDriver?.TryApply(entry.Id, VisibleSceneFrame(entry, frame));
    }

    internal bool ResetSceneObjectParameters(string id, string group)
    {
        var entry = sceneObjects.Find(candidate => candidate.Id == id);
        if (entry == null || group is not ("all" or "transform" or "vfx" or "light")) return false;
        var editorFrame = SceneObjectEditorFrame(entry);
        var frame = editorFrame.Clone();
        var initial = entry.Initial;
        var value = frame.Value;
        var initialValue = initial.Value;
        switch (group)
        {
            case "all":
                frame = initial.Clone();
                frame.Id = editorFrame.Id;
                frame.Time = editorFrame.Time;
                frame.Interpolation = editorFrame.Interpolation;
                break;
            case "transform":
                value.Position = initialValue.Position;
                value.Rotation = initialValue.Rotation;
                value.Scale = initialValue.Scale;
                frame.Visible = initial.Visible;
                frame.Value = value;
                break;
            case "vfx":
                value.Color = initialValue.Color;
                frame.Value = value;
                frame.Intensity = initial.Intensity;
                frame.Speed = initial.Speed;
                break;
            case "light":
                value.Color = initialValue.Color;
                frame.Value = value;
                frame.LightRange = initial.LightRange;
                frame.LightIntensity = initial.LightIntensity;
                frame.LightAngle = initial.LightAngle;
                frame.LightSettings = initial.LightSettings;
                break;
        }
        UpdateSceneObjectFrame(entry, frame, beginEdit: true);
        return true;
    }

    public void SetSceneObjectEnabled(string id, bool enabled)
    {
        var entry = sceneObjects.Find(x => x.Id == id);
        if (entry == null || entry.Enabled == enabled) return;
        BeginSceneFrameEdit(entry, draftOnly: false);
        entry.Enabled = enabled;
        EvaluateSceneObject(entry, SceneOutputTime, useEditorPreview: true);
    }
    public SceneObjectEntry? AddSceneObject(SceneObjectKind kind, string path, ushort propModel = 0, ushort propType = 0, ushort propVariant = 1, string? displayName = null)
    {
        if (sceneObjectDriver == null || (kind == SceneObjectKind.Prop ? propModel == 0 : !SceneObjectEntry.IsLightKind(kind) && string.IsNullOrWhiteSpace(path))) return null;
        var entry = new SceneObjectEntry
        {
            Kind = kind, Path = Brio.Resources.Extra.PathData.Normalize(path), Name = string.IsNullOrWhiteSpace(displayName) ? System.IO.Path.GetFileNameWithoutExtension(path) : displayName.Trim(),
            PropModel = propModel, PropType = propType, PropVariant = propVariant
        };
        if(string.IsNullOrEmpty(entry.Name))entry.Name=kind==SceneObjectKind.Prop?"道具":"物体";
        var value=entry.Initial.Value;value.Position=sceneObjectDriver.Anchor??Vector3.Zero;
        if (entry.IsLight) value.Position += new Vector3(0, 1.5f, 1);
        entry.Initial.Value=value;
        entry.CasterActorId=SelectedActorWorkspaceEntry?.Id;entry.TargetActorId=entry.CasterActorId;
        BeginTimelineEdit();sceneObjects.Add(entry);SelectSceneObject(entry.Id);
        PreviewSceneObject(entry.Id);return entry;
    }
    internal SceneObjectKind? SuggestedVfxPlacement(string path)
    {
        path = Brio.Resources.Extra.PathData.Normalize(path);
        if (!path.EndsWith(".avfx", StringComparison.Ordinal)) return null;
        if (vfxPlacementByPath.TryGetValue(path, out var cached)) return cached;
        SceneObjectKind? placement = null;
        try
        {
            var data = Brio.Resources.GameDataProvider.Instance;
            if (data != null && data.FileExists(path)) placement = SceneVfxPlacement.Detect(data.GetFileBytes(path));
        }
        catch (Exception error)
        {
            log.Debug(error, "Could not inspect AVFX placement for {Path}", path);
        }
        if (vfxPlacementByPath.Count >= 128) vfxPlacementByPath.Clear();
        vfxPlacementByPath[path] = placement;
        return placement;
    }

    internal void PreviewSceneVfxOnActor(SceneObjectEntry entry)
    {
        if (entry.Kind != SceneObjectKind.StaticVfx || !sceneObjects.Contains(entry) || sceneObjectDriver == null) return;
        BeginTimelineEdit();
        sceneObjectDriver.Remove(entry.Id);
        sceneActiveCues.Remove(entry.Id);
        entry.Kind = SceneObjectKind.ActorVfx;
        PreviewSceneObject(entry.Id);
    }

    internal void SetSceneVfxActor(SceneObjectEntry entry, string? actorId, bool caster)
    {
        string? current = caster ? entry.CasterActorId : entry.TargetActorId;
        int savedSlot = caster ? entry.CasterActorSlot : entry.TargetActorSlot;
        if (current == actorId && (actorId != null || savedSlot == 0)) return;
        BeginSceneFrameEdit(entry, draftOnly: false);
        if (caster)
        {
            entry.CasterActorId = actorId;
            entry.CasterActorSlot = 0;
        }
        else
        {
            entry.TargetActorId = actorId;
            entry.TargetActorSlot = 0;
        }
        RefreshSceneEffectBinding(entry);
    }

    private bool InvalidateSceneEffectBinding(string id)
    {
        if (sceneObjectDriver == null) return false;
        // Keep the current cue recorded even after its instance ends naturally.
        bool alive = sceneObjectDriver.Contains(id);
        if (!alive && (!sceneActiveCues.TryGetValue(id, out var state) || state.Result != SceneObjectCreateResult.Waiting))
            return false;
        if (alive) sceneObjectDriver.Remove(id);
        sceneActiveCues.Remove(id);
        return true;
    }

    private void RefreshSceneEffectBinding(SceneObjectEntry entry)
    {
        if (!InvalidateSceneEffectBinding(entry.Id)) return;
        EvaluateSceneObject(entry, SceneOutputTime, useEditorPreview: true);
    }

    private ActorBinding? SceneActorBinding(string? id)=>ActorWorkspaceEntries.FirstOrDefault(x=>x.Id==id)?.Binding;
    private readonly Dictionary<string, (string? TimelineCue, string PreviewCue)> sharedVfxPreviews = new(StringComparer.Ordinal);
    public bool PreviewSceneObject(string id,bool restart=false)
    {
        var entry=sceneObjects.FirstOrDefault(x=>x.Id==id);if(entry==null||sceneObjectDriver==null)return false;
        if (!entry.Enabled) return false;
        bool waitingForResource = entry.IsVfx && sceneObjectDriver.Contains(id) &&
            sceneObjectDriver.ReadVfxState(id)?.Stage is SceneVfxStage.WaitingResource or SceneVfxStage.WaitingStart;
        if (restart && !waitingForResource)
        {
            sceneObjectDriver.Remove(id);
            sceneActiveCues.Remove(id);
        }
        var frame = VisibleSceneFrame(entry, SceneObjectEditorFrame(entry));
        var result = CreateSceneInstance(entry, out var detail, entry.IsVfx ? frame : null);
        if (entry.IsVfx && !IsRoomSceneReplica(entry) && !waitingForResource && result == SceneObjectCreateResult.Started)
            sharedVfxPreviews[id] = (GetSceneCueId(entry, SceneOutputTime), "room-preview-" + Guid.NewGuid().ToString("N"));
        if (GetSceneCueId(entry, DirectorCurrentTime) is { } cueId)
            sceneActiveCues[id] = AfterSceneCreate(cueId, 1, result, detail, manualPreview: entry.IsVfx);
        else if (result != SceneObjectCreateResult.Started)
            sceneActiveCues[id] = AfterSceneCreate("preview", MaxSceneCreateAttempts, result, detail);
        return result == SceneObjectCreateResult.Started &&
            sceneObjectDriver.TryApply(id, frame);
    }

    internal string? SceneVfxStatus(SceneObjectEntry entry)
    {
        if (!entry.IsVfx || !entry.Enabled) return null;
        sceneActiveCues.TryGetValue(entry.Id, out var state);
        if (state?.Result == SceneObjectCreateResult.Rejected ||
            state?.Result == SceneObjectCreateResult.Waiting && state.Attempts >= MaxSceneCreateAttempts)
            return string.IsNullOrWhiteSpace(state.Detail) ? "特效创建失败" : $"特效创建失败 · {state.Detail}";
        if (state?.Result == SceneObjectCreateResult.Waiting) return state.Detail ?? "正在等待特效资源或绑定目标";
        if (ReadSceneVfxState(entry.Id) is { } native) return native.Description;
        return state?.Result == SceneObjectCreateResult.Started
            ? sceneObjectDriver?.Contains(entry.Id) == false ? "特效已结束，可预览重播" : "已分配特效实例，等待原生播放状态"
            : null;
    }

    internal SceneVfxNativeState? ReadSceneVfxState(string id)
    {
        if (sceneActiveCues.TryGetValue(id, out var state) &&
            state.Result is SceneObjectCreateResult.Waiting or SceneObjectCreateResult.Rejected) return null;
        return sceneObjectDriver?.ReadVfxState(id);
    }

    internal void SetStaticVfxLoop(SceneObjectEntry entry, bool enabled)
    {
        if (entry.Kind != SceneObjectKind.StaticVfx || entry.LoopStaticVfx == enabled || !sceneObjects.Contains(entry)) return;
        BeginTimelineEdit();
        entry.LoopStaticVfx = enabled;
    }
    private static SceneObjectFrame VisibleSceneFrame(SceneObjectEntry entry,SceneObjectFrame sample){sample=sample.Clone();sample.Visible&=entry.Enabled;return sample;}
    public bool ReadSceneObject(string id)
    {
        var entry=sceneObjects.FirstOrDefault(x=>x.Id==id);if(entry==null||sceneObjectDriver?.TryRead(id,out var frame)!=true)return false;
        SelectSceneObject(id);
        var current = SceneObjectEditorFrame(entry);
        frame.Time = current.Time;
        frame.Id = current.Id;
        frame.Interpolation = current.Interpolation;
        UpdateSceneObjectFrame(entry, frame, beginEdit: true);
        return true;
    }
    public void RemoveSceneObject(string id)
    {
        var entry = sceneObjects.Find(item => item.Id == id);
        if (entry == null) return;
        BeginTimelineEdit();
        DropSceneObjects([entry]);
    }

    internal Func<SceneObjectEntry, SceneObjectFrame, bool>? EditRoomSceneFrame { get; set; }
    private readonly Dictionary<string, SceneObjectFrame> roomSceneFrames = new(StringComparer.Ordinal);

    internal void ApplyRoomSceneFrame(SceneObjectEntry entry, SceneObjectFrame? frame)
    {
        if (frame != null) roomSceneFrames[entry.Id] = frame;
        else roomSceneFrames.Remove(entry.Id);
        EvaluateSceneObject(entry, SceneOutputTime);
    }

    private readonly HashSet<string> liveSceneMirrorIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SceneObjectEntry> retainedRoomSceneObjects = new(StringComparer.Ordinal);
    internal bool IsLiveSceneMirror(SceneObjectEntry entry) => liveSceneMirrorIds.Contains(entry.Id);
    internal bool IsRetainedRoomSceneObject(SceneObjectEntry entry) =>
        ReferenceEquals(retainedRoomSceneObjects.GetValueOrDefault(entry.Id), entry);
    internal bool IsRoomSceneReplica(SceneObjectEntry entry) =>
        sharedSceneObjects.TryGetValue(entry.Id, out var shared) && ReferenceEquals(entry, shared.Entry);

    internal SceneObjectEntry CaptureLiveSceneObject(SceneObjectEntry entry)
    {
        var live = entry.Clone();
        var frame = entry.Id == SelectedSceneObjectId && !IsDirectorPlaying && SceneOutputTime == DirectorCurrentTime
            ? ReadAuthoredFrameNearPlayhead(entry) : entry.Sample(SceneOutputTime);
        live.Initial = frame.Clone();
        live.Initial.Id = entry.Initial.Id;
        live.Initial.Time = 0;
        live.Keys.Clear();
        var cue = GetSceneCueId(entry, SceneOutputTime);
        if (entry.IsVfx && sharedVfxPreviews.TryGetValue(entry.Id, out var preview))
        {
            if (entry.Enabled && !entry.DisabledTracks.Contains("scene-cue") && cue == preview.TimelineCue)
                cue = preview.PreviewCue;
            else
                sharedVfxPreviews.Remove(entry.Id);
        }
        live.Cues = entry.IsVfx && cue != null ? [new() { Id = cue }] : [];
        live.Enabled &= cue != null;
        live.DisabledTracks.Clear();
        return live;
    }

    public SceneObjectEntry ApplySharedSceneObject(SceneObjectEntry entry, SceneObjectEntry? previous, bool ready,
        bool live = false)
    {
        int index = sceneObjects.FindIndex(item => item.Id == entry.Id);
        var current = index >= 0 ? sceneObjects[index] : null;
        if (current != null && !ReferenceEquals(current, previous))
            throw new InvalidOperationException("A local scene object already uses the shared ID.");
        bool known = sharedSceneObjects.TryGetValue(entry.Id, out var shared) && ReferenceEquals(shared.Entry, current);
        bool unchanged = current != null && current.Name == entry.Name && SameSceneResource(current, entry) &&
            SameSceneTimeline(current, entry);
        if (live)
        {
            liveSceneMirrorIds.Add(entry.Id);
            retainedRoomSceneObjects.Remove(entry.Id);
        }
        if (!known)
            foreach (var snapshot in timelineUndoStack.Concat(timelineRedoStack).OfType<TimelineEditSnapshot>())
                snapshot.SceneObjects.RemoveAll(item => item.Id == entry.Id);
        if (current == null) sceneObjects.Add(entry);
        else if (unchanged) entry = current;
        else if (live && current.Name == entry.Name && SameSceneResource(current, entry))
        {
            current.Initial = entry.Initial;
            current.Cues = entry.Cues;
            current.Enabled = entry.Enabled;
            entry = current;
        }
        else
        {
            var removed = SceneObjectKeyTokens(current).Except(SceneObjectKeyTokens(entry), StringComparer.Ordinal).ToHashSet();
            foreach (var group in timelineKeyGroups) group.Members.RemoveAll(removed.Contains);
            timelineKeyGroups.RemoveAll(group => group.Members.Count < 2);
            PrepareSceneRestore(current, entry);
            sceneObjects[index] = entry;
            if (SelectedSceneObjectId == entry.Id) ResetSceneFrameEditor();
        }
        sharedSceneObjects[entry.Id] = (entry, ready);
        if (!known || !unchanged || shared.Ready != ready) EvaluateSceneObject(entry, SceneOutputTime);
        return entry;
    }

    public void RemoveSharedSceneObject(SceneObjectEntry entry, bool preserveLocal = false)
    {
        if (!sharedSceneObjects.TryGetValue(entry.Id, out var shared) || !ReferenceEquals(shared.Entry, entry)) return;
        sharedSceneObjects.Remove(entry.Id);
        liveSceneMirrorIds.Remove(entry.Id);
        if (preserveLocal) EvaluateSceneObject(entry, SceneOutputTime);
        else if (sceneObjects.Contains(entry)) DropSceneObjects([entry]);
    }

    internal bool TryRetainLiveSceneObject(SceneObjectEntry entry)
    {
        if (!IsLiveSceneMirror(entry) || !sharedSceneObjects.TryGetValue(entry.Id, out var shared) ||
            !ReferenceEquals(shared.Entry, entry) || !shared.Ready || !sceneObjects.Contains(entry)) return false;
        if (entry.Kind == SceneObjectKind.ActorVfx &&
            (!ActorWorkspaceEntries.Any(actor => actor.Id == entry.CasterActorId) ||
             !string.IsNullOrEmpty(entry.TargetActorId) && !ActorWorkspaceEntries.Any(actor => actor.Id == entry.TargetActorId)))
            return false;
        RetainRoomSceneFrame(entry);
        retainedRoomSceneObjects[entry.Id] = entry;
        RemoveSharedSceneObject(entry, preserveLocal: true);
        return true;
    }

    internal void RetainRoomSceneFrame(SceneObjectEntry entry)
    {
        if (roomSceneFrames.Remove(entry.Id, out var last) && entry.Keys.Count == 0)
        {
            last = last.Clone();
            last.Id = entry.Initial.Id;
            last.Time = entry.Initial.Time;
            entry.Initial = last;
        }
    }
    public void ClearSceneObjects(bool vfx) => ClearSceneObjects(entry => !entry.IsLight && entry.IsVfx == vfx);
    public void ClearSceneLights() => ClearSceneObjects(static entry => entry.IsLight);

    private void ClearSceneObjects(Predicate<SceneObjectEntry> matches)
    {
        var removed = sceneObjects.FindAll(matches);
        if (removed.Count == 0) return;
        BeginTimelineEdit();
        DropSceneObjects(removed);
    }

    private void DropSceneObjects(IReadOnlyCollection<SceneObjectEntry> removed)
    {
        var ids = removed.Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal);
        ForgetSceneGroupMembers(removed);
        foreach (string id in ids)
        {
            sharedSceneObjects.Remove(id);
            liveSceneMirrorIds.Remove(id);
            retainedRoomSceneObjects.Remove(id);
            roomSceneFrames.Remove(id);
            sharedVfxPreviews.Remove(id);
            sceneObjectDriver?.Remove(id);
            sceneActiveCues.Remove(id);
        }
        sceneObjects.RemoveAll(entry => ids.Contains(entry.Id));
        if (SelectedSceneObjectId != null && ids.Contains(SelectedSceneObjectId))
        {
            sceneSelectionVersion++;
            SelectedSceneObjectId = sceneObjects.FirstOrDefault()?.Id;
            ResetSceneFrameEditor();
        }
    }

    public SceneObjectEntry? CloneSceneObject(string id)
    {
        var source=sceneObjects.FirstOrDefault(x=>x.Id==id);if(source==null)return null;
        var copy = source.Clone();
        copy.Id = NewKeyframeId();
        copy.Name += " 副本";
        foreach(var key in copy.Keys)key.Id=NewKeyframeId();foreach(var cue in copy.Cues)cue.Id=NewKeyframeId();
        PushSceneTransferHistory([copy]);
        sceneObjects.Add(copy);
        SelectSceneObject(copy.Id);
        EvaluateSceneObject(copy, SceneOutputTime);
        return copy;
    }

    internal int ImportSceneObjects(IEnumerable<SceneObjectEntry> entries)
    {
        var imported = entries.Where(entry => entry != null && !entry.IsLight).Select(entry => entry.Clone()).ToArray();
        if (imported.Length == 0) return 0;

        var slots = ActorWorkspaceEntries.Select((actor, index) => (actor, slot: index + 1))
            .ToDictionary(pair => pair.slot, pair => pair.actor);
        foreach (var entry in imported)
        {
            RestoreSceneActorBindings(entry, slots);
            entry.Id = NewKeyframeId();
            foreach (var key in entry.Keys) key.Id = NewKeyframeId();
            foreach (var cue in entry.Cues) cue.Id = NewKeyframeId();
            entry.Normalize();
        }
        PushSceneTransferHistory(imported);
        sceneObjects.AddRange(imported);
        SelectSceneObject(imported[0].Id);
        foreach (var entry in imported) EvaluateSceneObject(entry, SceneOutputTime);
        return imported.Length;
    }

    private void PushSceneTransferHistory(SceneObjectEntry[] entries) =>
        PushEditorUndoSnapshot(new SceneTransferHistory(entries.Select(entry => entry.Clone()).ToArray(), Remove: true), clearRedo: true);

    private SceneTransferHistory CaptureSceneTransferCounterpart(SceneTransferHistory history)
    {
        if (!history.Remove) return history with { Remove = true };
        var ids = history.Entries.Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal);
        return new SceneTransferHistory(sceneObjects.Where(entry => ids.Contains(entry.Id))
            .Select(entry => entry.Clone()).ToArray(), Remove: false);
    }

    private void RestoreSceneTransferHistory(SceneTransferHistory history)
    {
        if (history.Remove)
        {
            var ids = history.Entries.Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal);
            DropSceneObjects(sceneObjects.FindAll(entry => ids.Contains(entry.Id)));
            return;
        }

        foreach (var saved in history.Entries)
        {
            var entry = saved.Clone();
            sceneObjects.Add(entry);
            EvaluateSceneObject(entry, SceneOutputTime);
        }
    }

    internal void SaveSceneObjectTrack(string id, string path)
    {
        var entry = sceneObjects.FirstOrDefault(candidate => candidate.Id == id)
            ?? throw new InvalidOperationException("世界物体或 VFX 目标已删除。");
        TimelineIo.SaveSceneProject(path, new SceneProjectFile
        {
            ProjectName = entry.Name,
            SceneObjects = [entry.Clone()],
        });
    }

    internal void ImportSceneObjectTrack(string id, string path)
    {
        var project = TimelineIo.LoadSceneProject(path);
        if (project.SceneObjects.Count != 1)
            throw new InvalidDataException("物体轨道存档必须且只能包含一个对象。");
        var source = project.SceneObjects[0];
        var target = sceneObjects.FirstOrDefault(candidate => candidate.Id == id)
            ?? throw new InvalidOperationException("世界物体或 VFX 目标已删除。");
        if (source.Kind != target.Kind && (source.IsVfx || target.IsVfx || source.IsLight || target.IsLight))
            throw new InvalidDataException("物体轨道存档类型与当前目标不兼容。");

        var initial = source.Initial.Clone();
        var keys = source.Keys.Select(key =>
        {
            var copy = key.Clone();
            copy.Id = NewKeyframeId();
            return copy;
        }).ToList();
        var cues = source.Cues.Select(cue =>
        {
            var copy = cue.Clone();
            copy.Id = NewKeyframeId();
            return copy;
        }).ToList();

        BeginTimelineEdit();
        ForgetSceneGroupMembers([target]);
        target.Initial = initial;
        target.Keys = keys;
        target.Cues = cues;
        SelectSceneObject(id);
        ResetSceneFrameEditor();
        EvaluateSceneObject(target, SceneOutputTime, restart: true);
    }

    public void AddSceneObjectKey(string id,bool cue=false,bool start=true)
    {
        var entry = sceneObjects.Find(x => x.Id == id);
        if (entry == null || (cue && !entry.IsVfx)) return;
        SelectSceneObject(id);
        BeginSceneFrameEdit(entry, draftOnly: false);
        if (cue)
        {
            var key = entry.Cues.LastOrDefault(cue => AtScenePlayhead(cue.Time));
            if (key == null)
            {
                key = new SceneObjectCue { Time = DirectorCurrentTime };
                entry.Cues.Add(key);
            }
            key.Start = start;
            ResetSceneFrameEditor();
            SelectedSceneCueId = key.Id;
        }
        else
        {
            var key = SceneObjectEditorFrame(entry).Clone();
            key.Time = DirectorCurrentTime;
            var existing = entry.Keys.Find(k => AtScenePlayhead(k.Time));
            key.Id = existing?.Id ?? NewKeyframeId();
            if (existing != null) entry.Keys.Remove(existing);
            entry.Keys.Add(key);
            ResetSceneFrameEditor();
            selectedSceneTransformKeyId = key.Id;
        }
        entry.Normalize();
        if (cue) EvaluateSceneObject(entry, SceneOutputTime);
    }
    public void SelectSceneObjectKey(string id,string keyId,bool cue)
    {
        SelectSceneObject(id);var entry=SelectedSceneObject;if(entry==null)return;
        ResetSceneFrameEditor();
        if (cue) SelectedSceneCueId = keyId;
        else selectedSceneTransformKeyId = keyId;
    }
    public void ClearSceneObjectTrack(string id, string track)
    {
        var entry = sceneObjects.Find(x => x.Id == id);
        if (entry == null || (track != "scene-transform" && (track != "scene-cue" || !entry.IsVfx))) return;
        BeginTimelineEdit();
        ForgetSceneGroupMembers([entry], track);
        if (track == "scene-cue") entry.Cues.Clear();
        else entry.Keys.Clear();
        if (SelectedSceneObjectId == id) ResetSceneFrameEditor();
        EvaluateSceneObject(entry, SceneOutputTime);
    }

    public void SetSceneObjectTrackEnabled(string id, string track, bool enabled)
    {
        var entry = sceneObjects.Find(x => x.Id == id);
        if (entry == null || (track != "scene-transform" && (track != "scene-cue" || !entry.IsVfx)) ||
            enabled == !entry.DisabledTracks.Contains(track)) return;
        BeginSceneFrameEdit(entry, draftOnly: false);
        if (enabled) entry.DisabledTracks.Remove(track);
        else entry.DisabledTracks.Add(track);
        if (track == "scene-cue" || enabled)
            EvaluateSceneObject(entry, SceneOutputTime, useEditorPreview: true);
    }
    private SceneObjectCreateResult CreateSceneInstance(SceneObjectEntry entry, out string? detail, SceneObjectFrame? previewFrame = null)
    {
        detail = null;
        var caster = SceneActorBinding(entry.CasterActorId);
        var target = SceneActorBinding(entry.TargetActorId);
        if (entry.Kind == SceneObjectKind.ActorVfx &&
            ((entry.CasterActorId != null || entry.CasterActorSlot > 0) && (caster == null || caster.ObjectIndex == ushort.MaxValue) ||
             (entry.TargetActorId != null || entry.TargetActorSlot > 0) && (target == null || target.ObjectIndex == ushort.MaxValue)))
        {
            detail = "等待角色 VFX 的施放者或目标绑定";
            return SceneObjectCreateResult.Waiting;
        }
        var result = previewFrame != null
            ? sceneObjectDriver!.PreviewVfx(entry, previewFrame, caster, target)
            : sceneObjectDriver!.Create(entry, caster, target);
        if (result != SceneObjectCreateResult.Started) detail = sceneObjectDriver.Status;
        return result;
    }

    private static string? GetSceneCueId(SceneObjectEntry entry, float time)
    {
        if (!entry.Enabled || (entry.IsVfx && entry.DisabledTracks.Contains("scene-cue"))) return null;
        if (!entry.IsVfx || entry.Cues.Count == 0) return "always";
        var cue = entry.Cues.LastOrDefault(key => key.Time <= time);
        return cue?.Start == true ? cue.Id : null;
    }

    private bool CanRetrySceneObject(ActiveSceneCue state) =>
        state.Result == SceneObjectCreateResult.Waiting && state.Attempts < MaxSceneCreateAttempts &&
        sceneClock - state.LastAttemptAt >= SceneCreateRetryInterval;

    private ActiveSceneCue AfterSceneCreate(string cueId, int attempts, SceneObjectCreateResult result, string? detail, bool manualPreview = false) =>
        new(cueId, attempts, sceneClock, result, detail, manualPreview && result == SceneObjectCreateResult.Waiting);

    private bool StaticVfxNeedsRestart(SceneObjectEntry entry, ActiveSceneCue state, float time) =>
        entry.Kind == SceneObjectKind.StaticVfx && entry.LoopStaticVfx && state.Result == SceneObjectCreateResult.Started &&
        sceneClock - state.LastAttemptAt >= StaticVfxMinimumLoopInterval &&
        sceneObjectDriver is { IsPaused: false } driver &&
        (driver.CanRefreshStaticVfx(entry.Id) || !driver.Contains(entry.Id) && driver.CanLoopEndedVfx(entry.Id) &&
            entry.Sample(time) is { Visible: true, Speed: > 0f, Value.Color.W: > 0f });

    private void UpdateSceneObjects(float deltaSeconds)
    {
        if (sceneObjectDriver == null) return;
        sceneClock += deltaSeconds;
        sceneObjectDriver.Update();
        if (IsDirectorPlaying || !sceneObjectDriver.IsAvailable) return;
        foreach (var entry in sceneObjects)
        {
            if (sceneActiveCues.TryGetValue(entry.Id, out var state) &&
                (CanRetrySceneObject(state) ||
                 StaticVfxNeedsRestart(entry, state, SceneOutputTime) ||
                 (!entry.IsVfx && state.Result == SceneObjectCreateResult.Started && !sceneObjectDriver.Contains(entry.Id))))
                EvaluateSceneObject(entry, SceneOutputTime, useEditorPreview: true);
        }
    }

    private void EvaluateSceneObjects(float time, bool restart = false, bool recoverEndedVfx = false)
    {
        if (sceneObjectDriver == null) return;
        foreach (var entry in sceneObjects) EvaluateSceneObject(entry, time, restart, recoverEndedVfx: recoverEndedVfx);
    }

    private void EvaluateSceneObject(SceneObjectEntry entry, float time, bool restart = false,
        bool useEditorPreview = false, bool recoverEndedVfx = false)
    {
        if (sceneObjectDriver == null) return;
        bool ready = !sharedSceneObjects.TryGetValue(entry.Id, out var shared) ||
            !ReferenceEquals(shared.Entry, entry) || shared.Ready;
        string? cueId = ready ? GetSceneCueId(entry, time) : null;
        if (cueId == null)
        {
            sceneActiveCues.Remove(entry.Id);
            if (sceneObjectDriver.Contains(entry.Id)) sceneObjectDriver.Remove(entry.Id);
            return;
        }

        if (restart || !sceneActiveCues.TryGetValue(entry.Id, out var state) || state.Id != cueId ||
            StaticVfxNeedsRestart(entry, state, time))
        {
            if (entry.IsVfx && sceneObjectDriver.Contains(entry.Id)) sceneObjectDriver.Remove(entry.Id);
            state = new(cueId);
        }
        else if ((!entry.IsVfx || recoverEndedVfx) && state.Result == SceneObjectCreateResult.Started && !sceneObjectDriver.Contains(entry.Id))
        {
            // A lost world instance needs recovery. Finite effects replay only on explicit seeking.
            state = new(cueId);
        }

        if (state.Result == null || CanRetrySceneObject(state))
        {
            bool roomPreview = entry.IsVfx && IsLiveSceneMirror(entry) && cueId.StartsWith("room-preview-", StringComparison.Ordinal);
            var preview = roomPreview ? VisibleSceneFrame(entry, entry.Initial) : state.ManualPreview && !IsDirectorPlaying
                ? VisibleSceneFrame(entry, entry.Id == SelectedSceneObjectId ? SceneObjectEditorFrame(entry) : entry.Sample(time)) : null;
            var result = CreateSceneInstance(entry, out var detail, preview);
            state = AfterSceneCreate(cueId, state.Attempts + 1, result, detail, manualPreview: preview != null);
        }
        sceneActiveCues[entry.Id] = state;
        if (sceneObjectDriver.Contains(entry.Id) && !entry.DisabledTracks.Contains("scene-transform"))
        {
            var frame = roomSceneFrames.GetValueOrDefault(entry.Id) ?? (useEditorPreview && !IsDirectorPlaying && time == DirectorCurrentTime &&
                entry.Id == SelectedSceneObjectId && HasSceneEditorPreviewAtCursor
                ? SceneObjectEditorFrame(entry) : entry.Sample(time));
            sceneObjectDriver.TryApply(entry.Id, VisibleSceneFrame(entry, frame));
        }
    }

    private void RetargetSceneEffects(HashSet<string> reboundActorIds)
    {
        if (sceneObjectDriver == null || reboundActorIds.Count == 0) return;
        foreach (var entry in sceneObjects.Where(entry => entry.Kind == SceneObjectKind.ActorVfx &&
            ((entry.CasterActorId != null && reboundActorIds.Contains(entry.CasterActorId)) ||
             (entry.TargetActorId != null && reboundActorIds.Contains(entry.TargetActorId)))))
            RefreshSceneEffectBinding(entry);
    }

    internal List<SceneObjectEntry> SceneObjectsArchive()
    {
        var slots = ActorWorkspaceEntries.Select((actor, index) => (actor.Id, Slot: index + 1))
            .ToDictionary(pair => pair.Id, pair => pair.Slot, StringComparer.Ordinal);
        (string? ActorId, int Slot) SavedBinding(string? actorId, int previousSlot)
        {
            if (actorId == null && previousSlot == 0) return (null, 0);
            if (actorId != null && slots.TryGetValue(actorId, out int slot)) return (actorId, slot);
            // An explicit empty ID stays unbound in both current and older readers.
            // A null ID with slot zero means the user selected the default actor.
            return (string.Empty, 0);
        }
        return sceneObjects.Where(entry => !IsLiveSceneMirror(entry)).Select(entry =>
        {
            var copy = entry.Clone();
            (copy.CasterActorId, copy.CasterActorSlot) = SavedBinding(entry.CasterActorId, entry.CasterActorSlot);
            (copy.TargetActorId, copy.TargetActorSlot) = SavedBinding(entry.TargetActorId, entry.TargetActorSlot);
            return copy;
        }).ToList();
    }

    private static void RestoreSceneActorBindings(SceneObjectEntry entry, IReadOnlyDictionary<int, TimelineActorEntity> actors)
    {
        if (entry.CasterActorSlot > 0) entry.CasterActorId = actors.GetValueOrDefault(entry.CasterActorSlot)?.Id;
        if (entry.TargetActorSlot > 0) entry.TargetActorId = actors.GetValueOrDefault(entry.TargetActorSlot)?.Id;
    }

    private static SceneProjectSections SceneObjectProjectSection(SceneObjectEntry entry) => entry.IsLight ? SceneProjectSections.Lights :
        entry.IsVfx ? SceneProjectSections.Effects : SceneProjectSections.Objects;

    private void ImportSceneProjectObjects(SceneProjectFile project, SceneProjectSections sections,
        Dictionary<int, TimelineActorEntity> actors)
    {
        const SceneProjectSections objectSections = SceneProjectSections.Objects | SceneProjectSections.Effects | SceneProjectSections.Lights;
        if ((sections & objectSections) == 0) return;
        if (sections == SceneProjectSections.All)
        {
            RestoreSceneObjects(project.SceneObjects, actors, importing: true);
            return;
        }

        bool IsSelected(SceneObjectEntry entry) => sections.HasFlag(SceneObjectProjectSection(entry));
        var kept = sceneObjects.Where(entry => !IsSelected(entry)).ToArray();
        var ids = kept.Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal);
        // An earlier undo can restore an unchecked object that is currently absent.
        foreach (var snapshot in timelineUndoStack.Concat(timelineRedoStack))
        {
            var historicalObjects = snapshot switch
            {
                TimelineEditSnapshot timeline => (IEnumerable<SceneObjectEntry>)timeline.SceneObjects,
                SceneTransferHistory transfer => transfer.Entries,
                _ => []
            };
            ids.UnionWith(historicalObjects.Where(entry => !IsSelected(entry)).Select(entry => entry.Id));
        }
        var imported = project.SceneObjects.Where(IsSelected).Select(entry =>
        {
            var copy = entry.Clone();
            if (!ids.Add(copy.Id)) copy.Id = NewKeyframeId();
            RestoreSceneActorBindings(copy, actors);
            return copy;
        });
        RestoreSceneObjects(kept.Concat(imported));
    }
    private void RestoreSceneObjects(IEnumerable<SceneObjectEntry> entries, Dictionary<int, TimelineActorEntity>? actors = null, bool importing = false)
    {
        var previous = sceneObjects.ToDictionary(entry => entry.Id, StringComparer.Ordinal);
        var changed = new HashSet<string>(StringComparer.Ordinal);
        var restored = new List<SceneObjectEntry>();
        foreach (var snapshot in entries)
        {
            var entry = snapshot.Clone();
            if (actors != null) RestoreSceneActorBindings(entry, actors);
            if (!previous.Remove(entry.Id, out var old) || importing || PrepareSceneRestore(old, entry))
                changed.Add(entry.Id);
            restored.Add(entry);
        }
        foreach (string id in previous.Keys)
        {
            sceneObjectDriver?.Remove(id);
            sceneActiveCues.Remove(id);
        }

        sceneObjects = restored;
        if (importing || SelectedSceneObject == null)
        {
            sceneSelectionVersion++;
            SelectedSceneObjectId = sceneObjects.FirstOrDefault()?.Id;
            ResetSceneFrameEditor();
        }
        else if (changed.Contains(SelectedSceneObjectId!))
            ResetSceneFrameEditor();
        foreach (var entry in sceneObjects)
            if (changed.Contains(entry.Id)) EvaluateSceneObject(entry, SceneOutputTime);
    }

    private bool PrepareSceneRestore(SceneObjectEntry before, SceneObjectEntry after)
    {
        if (SameSceneResource(before, after)) return !SameSceneTimeline(before, after);
        if (after.Kind == SceneObjectKind.ActorVfx && SameSceneAsset(before, after))
            return InvalidateSceneEffectBinding(after.Id) || !SameSceneTimeline(before, after);
        sceneObjectDriver?.Remove(after.Id);
        sceneActiveCues.Remove(after.Id);
        return true;
    }

    private static bool SameSceneAsset(SceneObjectEntry first, SceneObjectEntry second) =>
        first.Kind == second.Kind && first.Path == second.Path &&
        first.PropModel == second.PropModel && first.PropType == second.PropType && first.PropVariant == second.PropVariant;

    private static bool SameSceneResource(SceneObjectEntry first, SceneObjectEntry second) =>
        SameSceneAsset(first, second) && first.CasterActorId == second.CasterActorId && first.TargetActorId == second.TargetActorId &&
        first.CasterActorSlot == second.CasterActorSlot && first.TargetActorSlot == second.TargetActorSlot;

    private static bool SameSceneTimeline(SceneObjectEntry first, SceneObjectEntry second) =>
        first.Enabled == second.Enabled && first.DisabledTracks.SetEquals(second.DisabledTracks) &&
        SameSceneFrame(first.Initial, second.Initial) &&
        first.Keys.Count == second.Keys.Count && first.Keys.Zip(second.Keys).All(pair => SameSceneFrame(pair.First, pair.Second)) &&
        first.Cues.Select(cue => (cue.Id, cue.Time, cue.Start)).SequenceEqual(second.Cues.Select(cue => (cue.Id, cue.Time, cue.Start)));

    private static bool SameSceneFrame(SceneObjectFrame first, SceneObjectFrame second) =>
        first.Id == second.Id && first.Time == second.Time && first.Interpolation == second.Interpolation &&
        first.Visible == second.Visible && first.Speed == second.Speed && first.Intensity == second.Intensity &&
        first.LightRange == second.LightRange && first.LightIntensity == second.LightIntensity &&
        first.LightAngle == second.LightAngle && first.LightSettings == second.LightSettings &&
        first.Value.Equals(second.Value);
    public static string SceneKeyToken(string objectId,string track,string keyId)=>track+":"+objectId+":"+keyId;
    public static IEnumerable<string> SceneObjectKeyTokens(SceneObjectEntry entry, string? lane = null)
    {
        if (lane is null or "scene-transform")
            foreach (var key in entry.Keys) yield return SceneKeyToken(entry.Id, "scene-transform", key.Id);
        if (lane is null or "scene-cue")
            foreach (var cue in entry.Cues) yield return SceneKeyToken(entry.Id, "scene-cue", cue.Id);
    }
    private void ForgetSceneGroupMembers(IEnumerable<SceneObjectEntry> removed, string? lane = null)
    {
        if (timelineKeyGroups.Count == 0) return;
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in removed)
        {
            if (lane is null or "scene-transform")
                foreach (var key in entry.Keys) tokens.Add(SceneKeyToken(entry.Id, "scene-transform", key.Id));
            if (lane is null or "scene-cue")
                foreach (var cue in entry.Cues) tokens.Add(SceneKeyToken(entry.Id, "scene-cue", cue.Id));
        }
        foreach (var group in timelineKeyGroups) group.Members.RemoveAll(tokens.Contains);
        timelineKeyGroups.RemoveAll(group => group.Members.Count < 2);
    }

    private void DeleteSceneKeys(HashSet<string> ids)
    {
        foreach (var entry in sceneObjects)
        {
            int removedKeys = entry.Keys.RemoveAll(key => ids.Contains(SceneKeyToken(entry.Id, "scene-transform", key.Id)));
            int removedCues = entry.Cues.RemoveAll(cue => ids.Contains(SceneKeyToken(entry.Id, "scene-cue", cue.Id)));
            if (removedKeys + removedCues > 0) EvaluateSceneObject(entry, SceneOutputTime);
        }
    }
    private List<SceneObjectEntry> EditSceneKeyTimes(Func<string, float, float?> editTime)
    {
        var changed = new List<SceneObjectEntry>();
        foreach (var entry in sceneObjects)
        {
            bool edited = false;
            foreach (var key in entry.Keys)
            {
                if (editTime(SceneKeyToken(entry.Id, "scene-transform", key.Id), key.Time) is not { } time || time == key.Time) continue;
                key.Time = time;
                edited = true;
            }
            foreach (var cue in entry.Cues)
            {
                if (editTime(SceneKeyToken(entry.Id, "scene-cue", cue.Id), cue.Time) is not { } time || time == cue.Time) continue;
                cue.Time = time;
                edited = true;
            }
            if (!edited) continue;
            entry.Normalize();
            changed.Add(entry);
        }
        return changed;
    }

    private void RefreshRetimedSceneObjects(IEnumerable<SceneObjectEntry> changed, float? evaluatedTime = null)
    {
        float time = evaluatedTime ?? SceneOutputTime;
        foreach (var entry in changed) EvaluateSceneObject(entry, time, useEditorPreview: true);
    }

    private static bool IsSceneTimingKey(string token) =>
        token.StartsWith("scene-transform:", StringComparison.Ordinal) || token.StartsWith("scene-cue:", StringComparison.Ordinal);
    private IEnumerable<(string Id,float Time)> SceneKeyTimes()=>sceneObjects.SelectMany(entry=>entry.Keys.Select(k=>(SceneKeyToken(entry.Id,"scene-transform",k.Id),k.Time)).Concat(entry.Cues.Select(k=>(SceneKeyToken(entry.Id,"scene-cue",k.Id),k.Time))));
}
