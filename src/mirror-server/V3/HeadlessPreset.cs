using System.Text.Json;

namespace ActorMirrorRelay.V3;

// Minimal view of an exported AAA world preset. The server never loads models; it only
// needs the room identity, show cycle and environment parameters. Both PascalCase (the
// canonical export) and camelCase (older exports) are accepted.
public sealed record HeadlessPreset(
    int Version, string Name, uint Territory, float ShowCycleSeconds, string CreatedUtc,
    JsonElement? Environment, string RawPath)
{
    public static HeadlessPreset? Load(string path)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            int version = ReadInt(root, "Version", "version") ?? 1;
            string name = ReadString(root, "Name", "name") ?? "";
            uint territory = (uint)(ReadInt(root, "TerritoryType", "territoryType") ?? 0);
            float cycle = ReadFloat(root, "ShowCycleSeconds", "showCycleSeconds") ?? 0;
            string created = ReadString(root, "CreatedUtc", "createdUtc") ?? "";
            JsonElement? environment = null;
            foreach (var projectName in new[] { "Project", "project" })
            {
                if (!root.TryGetProperty(projectName, out var project)) continue;
                foreach (var worldName in new[] { "World", "world" })
                    if (project.TryGetProperty(worldName, out var world))
                    {
                        environment = world.Clone();
                        break;
                    }
                break;
            }
            return new HeadlessPreset(version, name, territory, cycle, created, environment, path);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"[headless] preset load failed: {path}: {error.Message}");
            return null;
        }
    }

    private static int? ReadInt(JsonElement root, string pascal, string camel)
    {
        foreach (var name in new[] { pascal, camel })
            if (root.TryGetProperty(name, out var value) && value.TryGetInt32(out var parsed))
                return parsed;
        return null;
    }

    private static float? ReadFloat(JsonElement root, string pascal, string camel)
    {
        foreach (var name in new[] { pascal, camel })
            if (root.TryGetProperty(name, out var value) && value.TryGetSingle(out var parsed))
                return parsed;
        return null;
    }

    private static string? ReadString(JsonElement root, string pascal, string camel)
    {
        foreach (var name in new[] { pascal, camel })
            if (root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                return value.GetString();
        return null;
    }
}
