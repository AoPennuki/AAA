using System;
using System.Linq;
using TimelineRecorder.Timeline;
namespace TimelineRecorder.Recording;
public sealed partial class TimelineController
{
    public bool CaptureCameraKey { get; set; } = true;
    public bool CaptureCameraFocusKey { get; set; } = true;
    public bool CaptureCameraDistanceKey { get; set; } = true;
    public string CameraKeyCaptureStatus { get; private set; } = "";
    public bool AddCameraKeyframeGroup()
    {
        if(!CaptureCameraKey&&!CaptureCameraFocusKey&&!CaptureCameraDistanceKey)return false;
        float time=Math.Max(0,CameraState.CurrentTime);
        bool cameraReady=(!CaptureCameraKey&&!CaptureCameraDistanceKey)||!LiveCameraMonitor||ReadCurrentCameraToManual();
        CameraDofKeyframe focus=new();
        bool focusReady=CaptureCameraFocusKey&&cameraDofDriver.TryRead(out focus);
        if(!(((CaptureCameraKey||CaptureCameraDistanceKey)&&cameraReady)||focusReady)){CameraKeyCaptureStatus="所选通道当前不可读取，未添加默认数据。";return false;}
        BeginTimelineEdit();
        int added=0;
        if(CaptureCameraKey&&cameraReady)
        {
            var key=CloneCameraFrame(manualCameraFrame);key.Time=time;key.TrimmedIncomingCurve=null;key.IncomingTangents=null;key.IncomingOrbit=null;
            var existing=CameraTimeline.Keyframes.FirstOrDefault(k=>Math.Abs(k.Time-time)<.0005f);
            key.Id=existing?.Id??NewKeyframeId();if(existing!=null)CameraTimeline.Keyframes.Remove(existing);
            CameraTimeline.Keyframes.Add(key);CameraState.SelectedKeyframeId=key.Id;added++;
        }
        if(focusReady)
        {
            var key=CloneCameraDofFrame(focus);key.Time=time;key.Interpolation=manualCameraDofFrame.Interpolation;
            var existing=CameraTimeline.DofKeyframes.FirstOrDefault(k=>Math.Abs(k.Time-time)<.0005f);
            key.Id=existing?.Id??NewKeyframeId();if(existing!=null)CameraTimeline.DofKeyframes.Remove(existing);
            CameraTimeline.DofKeyframes.Add(key);CameraDofState.SelectedKeyframeId=key.Id;manualCameraDofFrame=CloneCameraDofFrame(key);added++;
        }
        if(CaptureCameraDistanceKey&&cameraReady)
        {
            var key=CreateManualCameraLensKeyframe(time);
            var existing=CameraTimeline.DistanceKeyframes.FirstOrDefault(k=>Math.Abs(k.Time-time)<.0005f);
            key.Id=existing?.Id??NewKeyframeId();if(existing!=null)CameraTimeline.DistanceKeyframes.Remove(existing);
            CameraTimeline.DistanceKeyframes.Add(key);CameraDistanceState.SelectedKeyframeId=key.Id;added++;
        }
        TimelineIo.NormalizeCamera(CameraTimeline);SyncCameraStateDuration();
        CameraLensState.CurrentTime=CameraFovState.CurrentTime=CameraDistanceState.CurrentTime=CameraDofState.CurrentTime=time;ManualCameraKeyTime=time;
        CameraKeyCaptureStatus=CaptureCameraFocusKey&&!focusReady?$"已添加 {added} 组；未读到对焦参数，因此没有添加对焦帧。":"";
        return added>0;
    }
}
