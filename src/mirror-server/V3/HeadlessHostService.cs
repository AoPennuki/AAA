using System.Text.Json;
using TimelineRecorder.Mirror.V3;

namespace ActorMirrorRelay.V3;

// Server-side permanent room host. It connects to the relay through the normal V3
// publisher path (loopback), so guests see the same protocol a real AAA host would use;
// no game client, Dalamud or rendering is involved.
public sealed class HeadlessHostService(ILogger<HeadlessHostService> logger, Uri relay, string presetDirectory)
{
    private readonly Dictionary<string, Hosted> hosted = new(StringComparer.OrdinalIgnoreCase);

    public sealed record Hosted(string Key, string Code, string PresetPath, MirrorPublisher Publisher, HeadlessPreset Preset)
    {
        public int Members { get; set; }
    }

    public IReadOnlyCollection<Hosted> Rooms
    {
        get
        {
            lock (hosted) return hosted.Values.ToArray();
        }
    }

    public async Task StartAsync(CancellationToken cancellation)
    {
        foreach (var room in HeadlessRooms.All)
        {
            var path = Path.Combine(presetDirectory, room.Key + ".json");
            if (!File.Exists(path))
            {
                logger.LogInformation("[headless] {Key}: preset not found at {Path}", room.Key, path);
                continue;
            }
            var preset = HeadlessPreset.Load(path);
            if (preset is null) continue;

            try
            {
                var publisher = await MirrorPublisher.ConnectRoomAsync(relay, cancellation);
                var scene = SceneBytes(preset);
                if (scene is { } bytes)
                    await publisher.PublishWorkspaceAsync(bytes, MirrorWorkspaceKind.Scene, cancellation);
                lock (hosted)
                    hosted[room.Key] = new Hosted(room.Key, publisher.PairCode, path, publisher, preset);
                logger.LogInformation("[headless] {Key} room open, code {Code}, territory {Territory}, cycle {Cycle}s",
                    room.Key, publisher.PairCode, preset.Territory, preset.ShowCycleSeconds);
            }
            catch (Exception error)
            {
                logger.LogWarning(error, "[headless] {Key} failed to open", room.Key);
            }
        }
    }

    private static byte[]? SceneBytes(HeadlessPreset preset)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(preset.RawPath));
            if (!document.RootElement.TryGetProperty("Project", out var project)) return null;
            return JsonSerializer.SerializeToUtf8Bytes(project);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
