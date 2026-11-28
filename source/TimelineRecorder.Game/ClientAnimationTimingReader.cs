#nullable enable
// Metadata adaptation of VFXEditor Tmdh, TmbItemWithTime, C010 and PapFile
// (49012104303caae373ac4b37b385a3affedca472, MIT). Reads scheduler scalars only:
// no Havok deserialization, skeletons, bone transforms or native game calls.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace TimelineRecorder.Game;

public sealed record TmbMotionTiming(string Name, float Start, float Duration, bool TimeControlled, short? ActorId=null);
public sealed record TmbTiming(float HeaderDuration, IReadOnlyList<TmbMotionTiming> Motions, bool Conditional);
public static class ClientAnimationTimingReader
{
    public const float FramesPerSecond = 30f;
    public static TmbTiming? ReadTmb(ReadOnlySpan<byte> data)
    {
        if(data.Length<12||!data[..4].SequenceEqual("TMLB"u8))return null;
        int length=I32(data,4),count=I32(data,8),position=12;
        if(length<12||length>data.Length||count<0||count>100000)return null;
        float header=0;bool conditional=false;
        var motions=new List<TmbMotionTiming>();
        // TMAC and TMTR Time values are separate scheduler offsets. Resolve
        // their entry-ID relationships rather than assuming every track starts at 0.
        var parents=new Dictionary<short,(float Time,short[] Children)>();
        var actors=new HashSet<short>();short? firstActor=null;
        var motionIds=new List<short>();
        for(int i=0;i<count;i++)
        {
            if(position+8>length)return null;
            int size=I32(data,position+4);
            if(size<8||(long)position+size>length)return null;
            var tag=data.Slice(position,4);
            if(tag.SequenceEqual("TMDH"u8))
            {if(size!=16)return null;header=I16(data,position+12)/FramesPerSecond;}
            else if(tag.SequenceEqual("TMAC"u8)||tag.SequenceEqual("TMTR"u8))
            {
                bool actor=tag.SequenceEqual("TMAC"u8);
                if(size<(actor?28:24))return null;
                int list=position+8+(actor?12:4);
                long start=(long)position+8+I32(data,list);int n=I32(data,list+4);
                if(n<0||n>100000||start<0||start+n*2L>length)return null;
                var children=new short[n];for(int c=0;c<n;c++)children[c]=I16(data,(int)start+c*2);
                parents[I16(data,position+8)]=(I16(data,position+10)/FramesPerSecond,children);
                if(actor){short id=I16(data,position+8);actors.Add(id);firstActor??=id;}
                if(!actor&&I32(data,position+20)!=0)conditional=true;
            }
            else if(tag.SequenceEqual("C010"u8))
            {
                if(size!=40)return null;
                long start=(long)position+8+I32(data,position+32);
                if(start<0||start>=length)return null;
                var text=data.Slice((int)start,length-(int)start);int end=text.IndexOf((byte)0);
                if(end<=0||end>512)return null;
                string name=Encoding.UTF8.GetString(text[..end]);
                float duration=I32(data,position+12)/FramesPerSecond;
                if(duration<0||duration>3600)return null;
                motions.Add(new(name,I16(data,position+10)/FramesPerSecond,duration,(I32(data,position+20)&1)!=0));
                motionIds.Add(I16(data,position+8));
            }
            position+=size;
        }
        for(int i=0;i<motions.Count;i++)
        {
            short id=motionIds[i];float offset=0;short? actorId=null;var visited=new HashSet<short>();
            for(int depth=0;depth<3;depth++)
            {
                short found=0;bool has=false;
                foreach(var parent in parents)
                    if(Array.IndexOf(parent.Value.Children,id)>=0){if(has)return null;found=parent.Key;has=true;}
                if(!has)break;if(!visited.Add(found))return null;
                offset+=parents[found].Time;id=found;
                if(actors.Contains(found))actorId=found;
            }
            motions[i]=motions[i] with {Start=motions[i].Start+offset,ActorId=actorId};
        }
        // Later TMACs can describe victims/other attached actors. Their motion
        // must not extend the selected performer's endpoint.
        if(firstActor.HasValue)motions.RemoveAll(m=>m.ActorId!=firstActor);
        return new(header,motions,conditional);
    }

    public static Dictionary<string,float>? ReadPapDurations(ReadOnlySpan<byte> data)
    {
        var metadata=ClientAnimationResourceReader.ReadPap(data);if(metadata==null)return null;
        int count=I16(data,8),info=I32(data,14),position=I32(data,22);
        if(position<I32(data,18)||position>data.Length)return null;
        int paddingBase=position%4;var result=new Dictionary<string,float>(StringComparer.Ordinal);
        for(int i=0;i<count;i++)
        {
            if(position+12>data.Length)return null;
            int length=I32(data,position+4);if(length<12||(long)position+length>data.Length)return null;
            var timing=ReadTmb(data.Slice(position,length));if(timing==null)return null;
            var nameBytes=data.Slice(info+i*40,32);int end=nameBytes.IndexOf((byte)0);
            string name=Encoding.UTF8.GetString(end<0?nameBytes:nameBytes[..end]);
            if(timing.HeaderDuration>0)result[name]=timing.HeaderDuration;
            position+=length;
            if(i<count-1)position+=(4-(position-paddingBase)%4)%4;
        }
        return result;
    }
    private static int I32(ReadOnlySpan<byte> data,int offset)=>BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset,4));
    private static short I16(ReadOnlySpan<byte> data,int offset)=>BinaryPrimitives.ReadInt16LittleEndian(data.Slice(offset,2));
}
