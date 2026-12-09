using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using TimelineRecorder.Mirror.Aaa;

namespace TimelineRecorder.Ui;
public sealed class UiLayoutPreferences
{
    public bool ClickModelToGaze { get; set; }
    public int Version { get; set; } = 1;
    public string StartupMode { get; set; } = "mini";
    public int MiniLayoutRevision { get; set; }
    public float LeftFraction { get; set; } = .105f;
    public float RightFraction { get; set; } = .115f;
    public float BottomFraction { get; set; } = .17f;
    public float EntityFraction { get; set; } = .45f;
    public float StudioBackgroundOpacity { get; set; } = .96f;
    public bool HideStudioUiDuringPlayback { get; set; }
    public bool LockCharacterInFreeCamera { get; set; } = true;
    public bool ToolsFloating { get; set; }
    public float OwnMirrorSmoothing { get; set; } = 1f;
    public float OwnMirrorOffsetX { get; set; }
    public float OwnMirrorOffsetY { get; set; }
    public float OwnMirrorOffsetZ { get; set; }
    public bool ShowVirtualActorOutline { get; set; } = false;
    public string MultiplayerAlias { get; set; } = "";
    public bool AutoRemoveDespawnedRoomActors { get; set; } = true;
    public bool HideDutySpectators { get; set; }

    internal MirrorRootDisplay OwnMirrorDisplay
    {
        get => new(OwnMirrorSmoothing, new(OwnMirrorOffsetX, OwnMirrorOffsetY, OwnMirrorOffsetZ));
        set
        {
            var normalized = value.Normalize();
            OwnMirrorSmoothing = normalized.Smoothing;
            OwnMirrorOffsetX = normalized.Offset.X;
            OwnMirrorOffsetY = normalized.Offset.Y;
            OwnMirrorOffsetZ = normalized.Offset.Z;
        }
    }
    public bool CaptureCameraKey { get; set; } = true;
    public bool CaptureFocusKey { get; set; } = true;
    public bool CaptureDistanceKey { get; set; } = true;
    public bool AdditiveBonePose { get; set; } = true;
    public float BodyIkFollowThreshold { get; set; } = .60f;
    public int GridDefaultsRevision { get; set; } = 1;
    public int GridDivision { get; set; } = 60;
    public float TimelineZoom { get; set; } = 1;
    public float TimelineScale { get; set; } = 1;
    public float TimelineScrollSeconds { get; set; }
    public Dictionary<string,bool> Folds { get; set; } = new();
    public Dictionary<string,WindowFrame> Windows { get; set; } = new();
    public Dictionary<string,string[]> TrackOrders { get; set; } = new();
    public sealed class WindowFrame
    {
        public float X { get; set; }
        public float Y { get; set; }
        public float Width { get; set; }
        public float Height { get; set; }
        public bool IsValid=>float.IsFinite(X)&&float.IsFinite(Y)&&float.IsFinite(Width)&&float.IsFinite(Height)&&Width>=100&&Height>=50;
    }
    private static float Range(float value,float fallback,float low,float high)=>float.IsFinite(value)?Math.Clamp(value,low,high):fallback;
    public void Normalize()
    {
        if(Version!=1)throw new InvalidDataException("Unsupported UI layout version.");
        if(StartupMode is not ("mini" or "studio" or "main"))StartupMode="mini";
        LeftFraction=Range(LeftFraction,.105f,.05f,.4f);RightFraction=Range(RightFraction,.115f,.05f,.4f);
        BottomFraction=Range(BottomFraction,.17f,.05f,.7f);EntityFraction=Range(EntityFraction,.45f,.1f,.9f);
        StudioBackgroundOpacity=Range(StudioBackgroundOpacity,.96f,0,1);
        BodyIkFollowThreshold=Range(BodyIkFollowThreshold,.60f,.30f,.90f);
        OwnMirrorDisplay = OwnMirrorDisplay;
        TimelineZoom=Range(TimelineZoom,1,.2f,4);TimelineScale=Range(TimelineScale,1,.5f,2.5f);
        TimelineScrollSeconds=Range(TimelineScrollSeconds,0,0,999999);
        if(!Timeline.TimelineGrid.Choices.Any(g=>g.Division==GridDivision))GridDivision=60;
        Folds??=new();Windows??=new();TrackOrders??=new();
    }
    public static UiLayoutPreferences Load(string path)
    {
        string json=File.ReadAllText(path);
        var value=JsonSerializer.Deserialize<UiLayoutPreferences>(json)??throw new InvalidDataException("Empty UI layout.");
        using var document=JsonDocument.Parse(json);
        if(!document.RootElement.TryGetProperty(nameof(GridDefaultsRevision),out _)&&value.GridDivision==0)value.GridDivision=60;
        value.GridDefaultsRevision=1;value.Normalize();return value;
    }
    public void Save(string path)
    {
        Normalize();Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temporary=path+".tmp";
        try{File.WriteAllText(temporary,JsonSerializer.Serialize(this,new JsonSerializerOptions{WriteIndented=true}));File.Move(temporary,path,true);}
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }
}
