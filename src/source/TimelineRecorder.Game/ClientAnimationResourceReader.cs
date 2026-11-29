// Metadata-only adaptation of VFXEditor PapFile/PapAnimation, C010 and
// TmbReader.ReadOffsetString, commit 49012104303caae373ac4b37b385a3affedca472 (MIT).
// Does not deserialize Havok data, inspect bone transforms or create animations.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
namespace TimelineRecorder.Game;
public sealed record PapAnimationMetadata(ushort ModelId,byte ModelType,byte Variant,HashSet<string> Names);
public static class ClientAnimationResourceReader
{
    public static PapAnimationMetadata? ReadPap(ReadOnlySpan<byte> data)
    {
        if(data.Length<26||!data[..4].SequenceEqual("pap "u8))return null;
        int count=BinaryPrimitives.ReadInt16LittleEndian(data.Slice(8));
        int offset=BinaryPrimitives.ReadInt32LittleEndian(data.Slice(14));
        int havok=BinaryPrimitives.ReadInt32LittleEndian(data.Slice(18));
        if(count<0||offset<26||havok<offset||havok>data.Length||(long)offset+count*40>havok)return null;
        var names=new HashSet<string>(StringComparer.Ordinal);
        for(int i=0;i<count;i++)
        {
            var bytes=data.Slice(offset+i*40,32);int end=bytes.IndexOf((byte)0);
            string name=Encoding.UTF8.GetString(end<0?bytes:bytes[..end]);
            if(name.Length!=0)names.Add(name);
        }
        return new(BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(10)),data[12],data[13],names);
    }
    public static HashSet<string>? ReadTmbMotions(ReadOnlySpan<byte> data)
    {
        if(data.Length<12||!data[..4].SequenceEqual("TMLB"u8))return null;
        int length=BinaryPrimitives.ReadInt32LittleEndian(data.Slice(4)),count=BinaryPrimitives.ReadInt32LittleEndian(data.Slice(8)),position=12;
        if(length<12||length>data.Length||count<0||count>100000)return null;
        var names=new HashSet<string>(StringComparer.Ordinal);
        for(int i=0;i<count;i++)
        {
            if(position+8>length)return null;
            int size=BinaryPrimitives.ReadInt32LittleEndian(data.Slice(position+4));
            if(size<8||(long)position+size>length)return null;
            if(data.Slice(position,4).SequenceEqual("C010"u8))
            {
                if(size<40)return null;
                int relative=BinaryPrimitives.ReadInt32LittleEndian(data.Slice(position+32));
                long start=(long)position+8+relative;
                if(start<0||start>=length)return null;
                var text=data.Slice((int)start,length-(int)start);int end=text.IndexOf((byte)0);
                if(end<0||end>512)return null;
                string name=Encoding.UTF8.GetString(text[..end]);if(name.Length>0)names.Add(name);
            }
            position+=size;
        }
        return names;
    }
}
