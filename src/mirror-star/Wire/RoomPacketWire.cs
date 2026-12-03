using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AaaP2p;

internal static class RoomPacketWire
{
    internal const string ChannelLabel = "aaa-room-v4";
    internal const int DataChannelBytes = 32_000;
    internal const int ActorStateBytes = 128 * 1024;
    internal const int GuestPacketBytes = ActorStateBytes + 4096;
    internal const int RoomSnapshotBytes = 32 * (ActorStateBytes + 1024) + 4096;
    private const int Header = 8;
    private const int Fragment = DataChannelBytes - Header;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        MaxDepth = 32,
    };

    internal static bool TrySend(RoomPacket packet, long buffered, int limit, Func<byte[], bool> send)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(packet, Json);
        if (json.Length > limit || buffered < 0) return false;
        int framing = Header * ((json.Length + Fragment - 1) / Fragment);
        if (buffered > (long)RoomSnapshotBytes + 256_000 - json.Length - framing) return false;
        for (int offset = 0; offset < json.Length; offset += Fragment)
        {
            int size = Math.Min(Fragment, json.Length - offset);
            var chunk = new byte[Header + size];
            BinaryPrimitives.WriteInt32LittleEndian(chunk, json.Length);
            BinaryPrimitives.WriteInt32LittleEndian(chunk.AsSpan(4), offset);
            json.AsSpan(offset, size).CopyTo(chunk.AsSpan(Header));
            if (!send(chunk)) return false;
        }
        return true;
    }

    internal sealed class Reader(int limit)
    {
        private byte[]? message;
        private int received;

        internal RoomPacket? Add(ReadOnlySpan<byte> chunk)
        {
            if (chunk.Length is <= Header or > DataChannelBytes) throw InvalidChunk();
            int size = BinaryPrimitives.ReadInt32LittleEndian(chunk);
            int offset = BinaryPrimitives.ReadInt32LittleEndian(chunk[4..]);
            if (size <= 0 || size > limit || offset != received || offset >= size ||
                chunk.Length - Header != Math.Min(Fragment, size - offset) ||
                message != null && size != message.Length) throw InvalidChunk();

            message ??= GC.AllocateUninitializedArray<byte>(size);
            chunk[Header..].CopyTo(message.AsSpan(received));
            received += chunk.Length - Header;
            if (received != size) return null;

            var data = message;
            message = null;
            received = 0;
            return JsonSerializer.Deserialize<RoomPacket>(data, Json) ?? throw InvalidChunk();
        }

        private static JsonException InvalidChunk() => new("Invalid actor room message fragment.");
    }
}
