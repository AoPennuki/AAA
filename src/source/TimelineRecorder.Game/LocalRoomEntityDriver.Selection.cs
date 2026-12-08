#nullable enable
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;

namespace TimelineRecorder.Game;

internal sealed unsafe partial class LocalRoomEntityDriver
{
    internal struct ModelOutline
    {
        internal const ObjectHighlightColor SelectionColor = ObjectHighlightColor.Blue;
        private nint model;
        private ObjectHighlightColor previous;
        internal readonly bool IsApplied => model != 0;

        // Called only for draw objects still attached to the owned character.
        // Never dereference a cached address after a redraw or a dismount.
        internal void Update(DrawObject* current, bool selected)
        {
            if (model != (nint)current) model = 0;
            if (current == null || current->LoadState != 3) return;

            if (selected && current->IsVisible)
            {
                if (model == 0 || current->OutlineColor != SelectionColor)
                {
                    previous = current->OutlineColor;
                    current->OutlineColor = SelectionColor;
                }
                model = (nint)current;
            }
            else if (model != 0)
            {
                if (current->OutlineColor == SelectionColor) current->OutlineColor = previous;
                model = 0;
            }
        }
    }

    private static void UpdateSelectionOutline(Entry entry, Character* actor, bool selected)
    {
        entry.BodyOutline.Update(actor->GameObject.DrawObject, selected);
        var mount = actor->Mount.MountId == 0 ? null : entry.RemotePresentation
            ? NativeMountTransition.ResolveRemoteMount(actor) : actor->Mount.MountObject;
        entry.MountOutline.Update(mount != null && mount != actor ? mount->GameObject.DrawObject : null, selected);
    }
}
