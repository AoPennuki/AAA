using System;
using System.Collections.Generic;
using System.Text;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using TimelineRecorder.Entities;

namespace TimelineRecorder.Recording;

// Capacity harness for the 240-native-actor target. It uses the same
// ClientObjectManager.CreateBattleCharacter path as the real spawn flow.
public sealed partial class TimelineController
{
    public string RunSpawnStress(int total, int step)
    {
        total = Math.Clamp(total, 1, 240);
        step = Math.Clamp(step, 1, total);
        var created = new List<TimelineRecorder.Entities.TimelineActorEntity>();
        var report = new StringBuilder();
        report.AppendLine($"[AAA spawn stress] target={total} step={step} native={NativeSlots()}");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (int index = 0; index < total; index++)
        {
            var actor = SpawnVirtualActor(false);
            if (actor == null)
            {
                report.AppendLine($"[AAA spawn stress] FAIL at {index + 1}: {ActorSpawnStatus}");
                break;
            }
            created.Add(actor);
            if (created.Count % step == 0)
                report.AppendLine($"[AAA spawn stress] spawned={created.Count} native={NativeSlots()} " +
                    $"elapsed={watch.ElapsedMilliseconds}ms");
        }
        foreach (var actor in created)
        {
            DeleteOwnedVirtualActor(actor);
            entityManager.RemoveActor(actor, selectFallback: false);
        }
        report.AppendLine($"[AAA spawn stress] deleted={created.Count} native={NativeSlots()} " +
            $"total={watch.ElapsedMilliseconds}ms");
        var text = report.ToString();
        log?.Info(text);
        return text;
    }

    private static unsafe string NativeSlots()
    {
        var manager = ClientObjectManager.Instance();
        if (manager == null) return "manager=null";
        int used = 0;
        for (ushort index = 0; index < 249; index++)
            if (manager->GetObjectByIndex(index) != null) used++;
        return $"native={used}/249";
    }
}
