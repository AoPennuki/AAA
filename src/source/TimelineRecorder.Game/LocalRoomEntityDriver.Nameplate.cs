#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Dalamud.Game.Gui.NamePlate;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Arrays;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using Character = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal sealed unsafe partial class LocalRoomEntityDriver
{
    internal readonly record struct RemoteNameplateSettings(string Alias, bool ShowLevel, bool ShowIcon, bool ShowHp);
    internal readonly record struct RemoteNameplateEdit(string? Alias = null, bool? ShowLevel = null,
        bool? ShowIcon = null, bool? ShowHp = null);
    private readonly record struct RemoteNameplateView(ulong ObjectId, ushort Slot, nint Address, RemoteNameplateSettings Settings);

    internal sealed class RemoteNameplatePreferences
    {
        internal RemoteNameplateEdit Overrides;
    }

    private sealed class RemoteNameplateState
    {
        internal RemoteNameplatePreferences Preferences = new();
        internal uint? StockNameColor;
        internal int? StockIcon;
        internal (long Revision, int Model)? StockIconModel;
    }

    private static readonly uint HostilePeerNameColor =
        new FFXIVClientStructs.FFXIV.Client.Graphics.ByteColor { R = 255, G = 70, B = 70, A = 255 }.RGBA;
    private readonly HashSet<long> roomPeerRedNames = [];

    internal void SetRoomPeerRedNames(IEnumerable<long> generations)
    {
        if (roomPeerRedNames.SetEquals(generations)) return;
        roomPeerRedNames.Clear();
        roomPeerRedNames.UnionWith(generations);
        namePlateGui?.RequestRedraw();
    }

    private INamePlateGui? namePlateGui;
    private readonly ConcurrentDictionary<long, RemoteNameplateView> remoteNameplateViews = new();

    internal void AttachRemoteNameplates(INamePlateGui? gui)
    {
        if (namePlateGui != null) namePlateGui.OnDataUpdate -= UpdateRemoteNameplates;
        namePlateGui = gui;
        if (gui != null) gui.OnDataUpdate += UpdateRemoteNameplates;
    }

    internal RemoteNameplateSettings? ReadRemoteNameplate(ActorBinding binding) =>
        remoteNameplateViews.TryGetValue(binding.LocalEntityGeneration, out var view) &&
        view.ObjectId == binding.GameObjectId && view.Slot == binding.ObjectIndex && view.Address == binding.NativeAddress
            ? view.Settings : null;

    private void PublishRemoteNameplate(Entry entry)
    {
        var view = new RemoteNameplateView(entry.Identity.ObjectId, entry.Lease.Slot, entry.Identity.Address, ReadSettings(entry));
        if (!remoteNameplateViews.TryGetValue(entry.Lease.Generation, out var prior) || prior != view)
            remoteNameplateViews[entry.Lease.Generation] = view;
    }

    internal string ReadRemoteName(ActorBinding binding, string receivedName) =>
        FindTracked(binding) is { RemotePresentation: true } entry ? DisplayName(entry) : receivedName;

    internal string? ReadRemoteSourceName(ActorBinding binding) => Find(binding)?.RemoteName;

    internal void BindRemoteNameplatePreferences(ActorBinding binding, RemoteNameplatePreferences preferences)
    {
        if (!Stable || Find(binding) is not { RemotePresentation: true } entry) return;
        entry.Nameplate.Preferences = preferences;
        WriteRemoteName((GameObject*)entry.Allocation.Address, DisplayName(entry));
        PublishRemoteNameplate(entry);
    }

    internal bool SetRemoteNameplate(ActorBinding binding, RemoteNameplateEdit edit)
    {
        if (!Stable || Find(binding) is not { RemotePresentation: true } entry) return false;
        var alias = edit.Alias?.Trim();
        if (alias != null && (alias.Length > 128 || alias.Any(char.IsControl))) return false;
        var actor = (GameObject*)entry.Allocation.Address;
        var prior = entry.Nameplate.Preferences.Overrides;
        entry.Nameplate.Preferences.Overrides = new(alias == null ? prior.Alias : FitRemoteName(alias, actor->Name.Length),
            edit.ShowLevel ?? prior.ShowLevel, edit.ShowIcon ?? prior.ShowIcon, edit.ShowHp ?? prior.ShowHp);
        WriteRemoteName(actor, DisplayName(entry));
        PublishRemoteNameplate(entry);
        return true;
    }

    private static string FitRemoteName(string name, int capacity)
    {
        if (Encoding.UTF8.GetByteCount(name) < capacity) return name;
        Span<byte> bytes = stackalloc byte[capacity - 1];
        Encoding.UTF8.GetEncoder().Convert(name.AsSpan(), bytes, true, out _, out int written, out _);
        return Encoding.UTF8.GetString(bytes[..written]);
    }

    private static string DisplayName(Entry entry) =>
        entry.Nameplate.Preferences.Overrides.Alias is { Length: > 0 } alias ? alias : entry.RemoteName ?? "AAA 镜像";

    private static RemoteNameplateSettings ReadSettings(Entry entry)
    {
        var settings = entry.Nameplate.Preferences.Overrides;
        return new(settings.Alias ?? "", settings.ShowLevel ?? false, settings.ShowIcon ?? false, settings.ShowHp ?? false);
    }

    private void UpdateRemoteNameplates(INamePlateUpdateContext context, IReadOnlyList<INamePlateUpdateHandler> handlers)
    {
        if (owned.Count == 0 || !Stable || context.NumberArrayDataEntryAddress == 0) return;
        var number = (NamePlateNumberArray*)context.NumberArrayDataEntryAddress;
        foreach (var plate in handlers)
        {
            int index = plate.ArrayIndex;
            if ((uint)index >= number->ObjectData.Length || index >= context.ActiveNamePlateCount) continue;
            ref var row = ref number->ObjectData[index];
            if ((uint)row.NamePlateObjectIndex >= number->ObjectData.Length || row.NamePlateObjectIndex != plate.NamePlateIndex ||
                plate.GameObject is not { } clientObject ||
                !owned.TryGetValue(clientObject.ObjectIndex, out var entry) || !entry.RemotePresentation ||
                !entry.Ready || !entry.RemoteVisible || clientObject.Address != entry.Identity.Address ||
                plate.GameObjectId != entry.Identity.ObjectId || clientObject.GameObjectId != entry.Identity.ObjectId ||
                !HasRemoteRegistration(entry)) continue;

            var actor = (Character*)entry.Allocation.Address;
            if (!HasPlacedModel(entry, &actor->GameObject) || IsRemoteAppearanceRedrawing?.Invoke(entry.Binding) == true) continue;

            bool changed = false;
            var settings = ReadSettings(entry);
            string name = DisplayName(entry);
            if (plate.GetFieldAsString(NamePlateStringField.Name) != name)
            {
                plate.SetField(NamePlateStringField.Name, name);
                changed = true;
            }
            bool hasLevel = plate.GetFieldAsString(NamePlateStringField.LevelPrefix).Length != 0;
            if (!settings.ShowLevel && hasLevel)
            {
                plate.RemoveLevelPrefix();
                changed = true;
            }
            else if (settings.ShowLevel && !hasLevel &&
                plate.InfoView.LevelText is { Payloads.Count: > 0 } stockLevel)
            {
                plate.SetField(NamePlateStringField.LevelPrefix, stockLevel);
                changed = true;
            }
            var model = (entry.ModelRevision, actor->ModelContainer.ModelCharaId);
            if (entry.Nameplate.StockIconModel != model)
            {
                entry.Nameplate.StockIcon = null;
                entry.Nameplate.StockIconModel = model;
            }
            if (plate.NameIconId >= 0) entry.Nameplate.StockIcon = plate.NameIconId;
            int icon = settings.ShowIcon ? entry.Nameplate.StockIcon ?? plate.NameIconId : -1;
            if (icon != plate.NameIconId) { plate.NameIconId = icon; changed = true; }

            const int enableGauge = 0x20, drawGauge = 0x2;
            int drawFlags = settings.ShowHp ? row.DrawFlags | enableGauge : row.DrawFlags & ~enableGauge;
            int visibility = settings.ShowHp ? row.VisibilityFlags | drawGauge : row.VisibilityFlags & ~drawGauge;
            if (row.DrawFlags != drawFlags || row.VisibilityFlags != visibility)
            {
                row.DrawFlags = drawFlags;
                row.VisibilityFlags = visibility;
                changed = true;
            }
            if (roomPeerRedNames.Contains(entry.Lease.Generation))
            {
                if (row.NameTextColor != HostilePeerNameColor)
                {
                    entry.Nameplate.StockNameColor = row.NameTextColor;
                    row.NameTextColor = HostilePeerNameColor;
                    row.UpdateFlags |= 2;
                }
            }
            else if (entry.Nameplate.StockNameColor is { } stock)
            {
                if (row.NameTextColor == HostilePeerNameColor)
                {
                    row.NameTextColor = stock;
                    row.UpdateFlags |= 2;
                }
                entry.Nameplate.StockNameColor = null;
            }
            if (changed) row.UpdateFlags |= 1;
        }
    }
}
