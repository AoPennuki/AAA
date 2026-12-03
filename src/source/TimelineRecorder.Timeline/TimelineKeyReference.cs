using System;
using System.Collections.Generic;
using System.Text;

namespace TimelineRecorder.Timeline;

public static class TimelineKeyReference
{
    private const string Prefix = "actor:";

    internal static string ActorPrefix(string actorId) =>
        Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(actorId)) + ":";

    public static string Actor(string actorId, string track, string keyId) =>
        ActorPrefix(actorId) + track + ":" + keyId;

    public static HashSet<string> ForActor(IEnumerable<string> tokens, string actorId, bool includeLegacy)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        string prefix = ActorPrefix(actorId);
        foreach (string token in tokens)
        {
            if (token.StartsWith(prefix, StringComparison.Ordinal)) result.Add(token.Substring(prefix.Length));
            else if (includeLegacy && !token.StartsWith(Prefix, StringComparison.Ordinal)) result.Add(token);
        }
        return result;
    }
}
