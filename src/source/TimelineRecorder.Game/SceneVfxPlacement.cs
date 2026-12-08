#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

// AVFX scheduler, timeline and binder fields as documented by VFXEditor (LICENSES/VFXEditor-MIT.txt).
internal static class SceneVfxPlacement
{
    private readonly record struct Chunk(uint Tag, ReadOnlyMemory<byte> Payload)
    {
        internal bool Is(string name)
        {
            uint expected = 0;
            foreach (char c in name) expected = (expected << 8) | c;
            return Tag == expected;
        }

        internal int? Number => Payload.Length == 4 ? BinaryPrimitives.ReadInt32LittleEndian(Payload.Span) : null;
        internal IEnumerable<Chunk> Children(string name) => ReadChunks(Payload).Where(chunk => chunk.Is(name));
    }

    internal static SceneObjectKind? Detect(ReadOnlyMemory<byte> file)
    {
        var root = ReadChunks(file).FirstOrDefault();
        if (!root.Is("AVFX")) return null;
        var sections = ReadChunks(root.Payload).ToArray();
        var timelines = sections.Where(node => node.Is("TmLn")).ToArray();
        var binders = sections.Where(node => node.Is("Bind")).ToArray();
        var scheduler = sections.FirstOrDefault(node => node.Is("Schd"));
        var items = scheduler.Children("Item").LastOrDefault();
        bool hasTimeline = false;
        foreach (int index in EnabledReferences(items, "TlNo"))
        {
            if ((uint)index >= timelines.Length) continue;
            hasTimeline = true;
            var timeline = timelines[index];
            var item = timeline.Children("Item").LastOrDefault();
            var direct = timeline.Children("BnNo").Select(field => field.Number ?? -1);
            foreach (int binder in direct.Concat(EnabledReferences(item, "BdNo")))
            {
                if ((uint)binder < binders.Length && UsesActor(binders[binder])) return SceneObjectKind.ActorVfx;
            }
        }
        return hasTimeline ? SceneObjectKind.StaticVfx : null;
    }

    private static bool UsesActor(Chunk binder)
    {
        foreach (var property in ReadChunks(binder.Payload))
        {
            if (!property.Is("PrpS") && !property.Is("Prp1") && !property.Is("Prp2") && !property.Is("PrpG")) continue;
            if (property.Children("BPT").Any(point => point.Number is 0 or 1)) return true; // Caster or target.
        }
        return false;
    }

    private static IEnumerable<int> EnabledReferences(Chunk container, string indexField)
    {
        bool enabled = true;
        foreach (var field in ReadChunks(container.Payload))
        {
            if (field.Is("bEna")) enabled = field.Number is not (null or 0);
            if (enabled && field.Is(indexField) && field.Number is >= 0 and int index) yield return index;
        }
    }

    private static IEnumerable<Chunk> ReadChunks(ReadOnlyMemory<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            if (bytes.Length < 8) throw new InvalidDataException("Incomplete AVFX chunk header.");
            uint tag = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Span);
            int length = BinaryPrimitives.ReadInt32LittleEndian(bytes.Span[4..]);
            bytes = bytes[8..];
            int padding = (-length) & 3;
            if (length < 0 || length > bytes.Length - padding) throw new InvalidDataException("Incomplete AVFX chunk.");
            yield return new(tag, bytes[..length]);
            bytes = bytes[(length + padding)..];
        }
    }
}
