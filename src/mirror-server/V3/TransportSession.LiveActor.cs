using System.Text.Json;
using System.Text.Json.Nodes;

namespace TimelineRecorder.Mirror.V3;

internal sealed partial class TransportSession
{
    private sealed class LiveRoot
    {
        internal JsonObject? LastSource;
        internal JsonObject? Effective;
        internal readonly Dictionary<string, long> Versions = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, Guid> Authors = new(StringComparer.Ordinal);
    }

    private static readonly string[] RootChannels = ["position", "yaw", "rotation"];
    private readonly Dictionary<string, LiveRoot> liveActorRoots = new(StringComparer.Ordinal);

    // The original actor publishes observations. Only fields changed at the source are proposals.
    // Other participants update individual fields using the version they last observed.
    private JsonElement ObserveActorRoot(string key, ActorStream actor, JsonElement payload, long sequence)
    {
        if (pairing?.NetworkRoom != true || !actor.Profile.Payload.TryGetProperty("editableRoot", out var editable) ||
            editable.ValueKind != JsonValueKind.True || !payload.TryGetProperty("root", out var root) ||
            root.ValueKind != JsonValueKind.Object) return payload;
        var next = JsonNode.Parse(root.GetRawText())!.AsObject();
        if (!liveActorRoots.TryGetValue(key, out var model)) liveActorRoots[key] = model = new();
        model.Effective ??= new();
        foreach (var channel in RootChannels)
        {
            var sample = next[channel];
            if (model.LastSource == null || !JsonNode.DeepEquals(sample, model.LastSource[channel]))
            {
                if (!model.Versions.ContainsKey(channel) || !JsonNode.DeepEquals(model.Effective[channel], sample))
                {
                    model.Effective[channel] = sample?.DeepClone();
                    model.Versions[channel] = sequence;
                    model.Authors[channel] = actor.Owner;
                }
            }
        }
        model.LastSource = next;
        return WithEffectiveRoot(payload, model);
    }

    private WriteReceipt PatchActorRoot(WriteMessage message, Publisher publisher)
    {
        var key = message.Key!;
        if (!actors.TryGetValue(key, out var actor) || actor.State is not { } last ||
            !liveActorRoots.TryGetValue(key, out var model) || model.Effective == null ||
            !actor.Profile.Payload.TryGetProperty("editableRoot", out var editable) || editable.ValueKind != JsonValueKind.True ||
            message.ProfileRevision != actor.Profile.Revision || message.LifetimeMs != null ||
            TransportSocket.PayloadBytes(message.Payload) > 1024 || message.Payload.ValueKind != JsonValueKind.Object ||
            !message.Payload.TryGetProperty("channel", out var name) || name.ValueKind != JsonValueKind.String ||
            name.GetString() is not ("position" or "yaw" or "rotation") || !message.Payload.TryGetProperty("value", out var value))
            return Reject(message, "Invalid actor property");
        string channel = name.GetString()!;
        long current = model.Versions.GetValueOrDefault(channel);
        if (message.ExpectedRevision != current) return Reject(message, "Actor property changed", current);
        if (!ValidActorRootValue(channel, value)) return Reject(message, "Invalid actor value", current);

        long version = ++deliverySequence;
        model.Effective[channel] = JsonNode.Parse(value.GetRawText());
        model.Versions[channel] = version;
        model.Authors[channel] = publisher.Owner;
        if (channel == "yaw")
        {
            model.Effective["rotation"] = null;
            model.Versions["rotation"] = version;
            model.Authors["rotation"] = publisher.Owner;
        }
        actors[key] = actor with { State = last with { Sequence = version, Payload = WithEffectiveRoot(last.Payload, model) } };
        publisher.LastWrite = message;
        publisher.LastReceipt = new("ack", message.Sequence, revision, ProjectRevision: version, DeliverySequence: version);
        Notify(key);
        return publisher.LastReceipt;
    }

    private static bool ValidActorRootValue(string channel, JsonElement value)
    {
        static bool Number(JsonElement number, double bound) => number.ValueKind == JsonValueKind.Number &&
            number.TryGetDouble(out var v) && double.IsFinite(v) && Math.Abs(v) <= bound;

        if (channel == "yaw") return Number(value, 7);
        if (channel == "rotation" && value.ValueKind == JsonValueKind.Null) return true;
        if (value.ValueKind != JsonValueKind.Object) return false;
        var bound = channel == "rotation" ? 1.1 : 100000;
        if (!value.TryGetProperty("x", out var x) || !value.TryGetProperty("y", out var y) ||
            !value.TryGetProperty("z", out var z) || !Number(x, bound) || !Number(y, bound) || !Number(z, bound)) return false;
        if (channel != "rotation") return true;
        if (!value.TryGetProperty("w", out var w) || !Number(w, bound)) return false;
        double squared = x.GetDouble() * x.GetDouble() + y.GetDouble() * y.GetDouble() +
            z.GetDouble() * z.GetDouble() + w.GetDouble() * w.GetDouble();
        return squared is >= .9 and <= 1.1;
    }

    private static JsonElement WithEffectiveRoot(JsonElement data, LiveRoot model)
    {
        var frame = JsonNode.Parse(data.GetRawText())!.AsObject();
        var root = model.Effective!.DeepClone().AsObject();
        root["versions"] = JsonSerializer.SerializeToNode(model.Versions);
        root["authors"] = JsonSerializer.SerializeToNode(model.Authors);
        frame["root"] = root;
        return JsonSerializer.SerializeToElement(frame);
    }
}
