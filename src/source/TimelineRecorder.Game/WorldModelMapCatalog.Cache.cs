#nullable enable
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace TimelineRecorder.Game;

internal sealed partial class WorldModelMapCatalog
{
    private const int DirectoryContentRevision = 5;
    private bool canSaveDirectory = true;
    internal bool LoadedFromDisk { get; private set; }
    private sealed record CachedDirectory(string Identity, Dictionary<string, int[]> Maps, Dictionary<string, string[]> Names);

    private (string Path, string Identity)? CacheIdentity()
    {
        if (data.CacheDirectory == null || !data.CanCacheGameFiles) return null;
        try
        {
            var game = data.GameData;
            var key = new StringBuilder().Append(DirectoryContentRevision).Append('|').Append(game.DataPath.FullName);
            foreach (var repo in game.Repositories.OrderBy(x => x.Key, StringComparer.Ordinal))
                key.Append('|').Append(repo.Key).Append('=').Append(repo.Value.Version);
            foreach (var index in game.DataPath.EnumerateFiles("*.index*", SearchOption.AllDirectories).OrderBy(f => f.FullName, StringComparer.Ordinal))
                key.Append('|').Append(index.Name).Append('=').Append(index.Length).Append('@').Append(index.LastWriteTimeUtc.Ticks);
            foreach (var map in Maps)
                key.Append('|').Append(map.Root).Append('=').Append(map.Name).Append(':').AppendJoin(',', map.Layouts);
            return (Path.Combine(data.CacheDirectory, "WorldModelMapIndex.v1.json.gz"),
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToString()))));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private bool ReadCachedDirectory((string Path, string Identity)? cache, CancellationToken token)
    {
        if (cache is not { } file || !File.Exists(file.Path)) return false;
        try
        {
            using var input = File.OpenRead(file.Path);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            if (JsonSerializer.Deserialize<CachedDirectory>(gzip) is not { } saved || saved.Identity != file.Identity ||
                saved.Maps == null || saved.Names == null ||
                saved.Maps.Values.Any(indices => indices is not { Length: > 0 } || indices.Any(i => (uint)i >= Maps.Count)) ||
                saved.Names.Any(pair => pair.Value == null || !saved.Maps.ContainsKey(pair.Key))) return false;
            token.ThrowIfCancellationRequested();
            assemblyDirectory = new(saved.Maps.ToFrozenDictionary(pair => pair.Key,
                pair => pair.Value.Select(i => Maps[i]).ToArray(), StringComparer.OrdinalIgnoreCase),
                saved.Names.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase));
            Volatile.Write(ref indexedMaps, Maps.Count);
            pendingAssemblySources = null;
            pendingAssemblyNames = null;
            LoadedFromDisk = true;
            return true;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or ArgumentException)
        { SceneObjectLog.Debug($"World model index cache: {e.Message}"); return false; }
    }

    private void WriteCachedDirectory((string Path, string Identity)? cache, CancellationToken token)
    {
        if (cache is not { } file || assemblyDirectory is not { } finished) return;
        string temporary = file.Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            token.ThrowIfCancellationRequested();
            var ordinals = Maps.Select((map, i) => (map, i)).ToDictionary(x => x.map.Root, x => x.i);
            var saved = new CachedDirectory(file.Identity, finished.MapsByModel.ToDictionary(x => x.Key,
                x => x.Value.Select(map => ordinals[map.Root]).ToArray()), finished.VerifiedNamesByModel.ToDictionary());
            Directory.CreateDirectory(Path.GetDirectoryName(file.Path)!);
            using (var output = File.Create(temporary))
            using (var gzip = new GZipStream(output, CompressionLevel.Fastest))
                JsonSerializer.Serialize(gzip, saved);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, file.Path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { SceneObjectLog.Debug($"Saving world model index: {e.Message}"); }
        finally
        {
            try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
