#nullable enable
using System;
using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Graphics.Environment;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.InstanceContent;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using TimelineRecorder.Mirror.Aaa;

namespace TimelineRecorder.Game;

internal static unsafe class NativeDutyEffects
{
    internal static ContentDirector* ReadDirector(nint activeLayout)
    {
        if (ReadActiveLayout(activeLayout) == null || EventFramework.Addresses.Instance.Value == 0 ||
            EventFramework.MemberFunctionPointers.GetContentDirector == null) return null;
        var events = EventFramework.Instance();
        return events == null ? null : events->GetContentDirector();
    }

    internal static LayoutManager* ReadActiveLayout(nint activeLayout)
    {
        if (activeLayout == 0 || LayoutWorld.Addresses.Instance.Value == 0) return null;
        var world = LayoutWorld.Instance();
        var layout = world == null ? null : world->ActiveLayout;
        return layout != null && (nint)layout == activeLayout && layout != world->PrefetchLayout &&
            layout->InitState == 7 && !layout->InsideFestivalTransitionLayerUpdate ? layout : null;
    }

    internal static AaaDutyEffects? Capture(MirrorDutyScene scene, Guid visit)
    {
        var layout = ReadActiveLayout(scene.LayoutAddress);
        if (layout == null) return null;
        var director = ReadDirector(scene.LayoutAddress);
        var mechanisms = director == null ? null : Read(director->MapEffects, scene.Content, visit);
        var phase = EnvManager.Addresses.Instance.Value == 0 ? null : ReadPhase(layout, EnvManager.Instance(), ReadTerritoryMusic());
        return phase == null ? mechanisms : (mechanisms ?? new(visit, scene.Content, 0, [], [])) with { Phase = phase };
    }

    internal static AaaDutyPhase? ReadPhase(LayoutManager* layout, EnvManager* environment, ushort? music)
    {
        if (layout == null || environment == null || layout->InsideFestivalTransitionLayerUpdate ||
            layout->InitState != 7 || layout->FestivalStatus is not (0 or 5) || environment->ActiveWeather == 0) return null;
        var festivals = new List<AaaDutyFestival>(8);
        foreach (var festival in layout->ActiveFestivals)
            if (festival.Id != 0) festivals.Add(new(festival.Id, festival.Phase));
        festivals.Sort((left, right) => left.Id.CompareTo(right.Id));
        var phase = new AaaDutyPhase(environment->ActiveWeather, music is > 0 ? music : null, festivals.ToArray());
        return phase.IsValid ? phase : null;
    }

    internal static ushort? ReadTerritoryMusic()
    {
        if (BGMSystem.Addresses.Instance.Value == 0) return null;
        var sound = BGMSystem.Instance();
        if (sound == null) return null;
        foreach (var scene in sound->Scenes)
            if (scene.SceneId == 11) return scene.BgmId;
        return null;
    }

    internal static AaaDutyEffects? Read(ContentDirector.MapEffectList* list, ushort content, Guid visit)
    {
        if (list == null || list->ContentDirectorManagedSGRowId == 0 ||
            list->ItemCount is 0 or > AaaDutyEffects.Capacity) return null;
        int count = list->ItemCount;
        var layoutIds = new uint[count];
        var states = new ushort[count];
        bool identifiable = false;
        var items = list->Items;
        for (int i = 0; i < count; i++)
        {
            layoutIds[i] = items[i].LayoutId;
            states[i] = items[i].State;
            identifiable |= layoutIds[i] != 0;
        }
        return identifiable ? new(visit, content, list->ContentDirectorManagedSGRowId, layoutIds, states) : null;
    }
}
