using System.Text.Json;

namespace TimelineRecorder.Mirror.V3;

public sealed class MirrorWorkspaceReader
{
    private IReadOnlyDictionary<string, JsonElement>? lastProject;

    public MirrorWorkspace? Current { get; private set; }

    public bool TryUpdate(MirrorReplicaView view)
    {
        if (ReferenceEquals(lastProject, view.Project)) return false;
        lastProject = view.Project;
        if (!view.Project.TryGetValue(WorkspaceCodec.ManifestKey, out var entry) || entry.ValueKind != JsonValueKind.Object)
            return false;

        WorkspaceManifest? manifest;
        try { manifest = entry.Deserialize<WorkspaceManifest>(); }
        catch (JsonException) { return false; }
        if (manifest is null || !WorkspaceCodec.IsValid(manifest) ||
            (Current is { } current && current.Hash == manifest.Hash && current.Kind == manifest.Kind))
            return false;

        byte[] compressed = new byte[manifest.CompressedLength];
        for (int i = 0; i < manifest.ChunkCount; i++)
        {
            int offset = i * WorkspaceCodec.ChunkBytes;
            int length = Math.Min(WorkspaceCodec.ChunkBytes, compressed.Length - offset);
            if (!view.Project.TryGetValue(WorkspaceCodec.ChunkKey(manifest, i), out var chunk) ||
                chunk.ValueKind != JsonValueKind.Object || !chunk.TryGetProperty("data", out var value) ||
                value.ValueKind != JsonValueKind.String ||
                !Convert.TryFromBase64String(value.GetString()!, compressed.AsSpan(offset, length), out int bytes) ||
                bytes != length)
                return false;
        }

        if (WorkspaceCodec.Decode(manifest, compressed) is not { } workspace) return false;
        Current = workspace;
        return true;
    }
}
