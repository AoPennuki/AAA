#nullable enable
using System;

namespace TimelineRecorder.Timeline;

internal enum ActorBoneGroup { MainJoints, Torso, Arms, Legs, Face, Fingers, Accessories, All }

internal static class ActorBoneGroups
{
    internal static bool IsSkirtPanel(ActorBoneId bone) =>
        bone.Slot == ActorBoneSlot.Character && Starts(bone.Name, "j_sk_");

    internal static bool Includes(ActorBoneGroup group, ActorBoneId bone, string search)
    {
        if (search.Length != 0 && !bone.Name.Contains(search, StringComparison.OrdinalIgnoreCase)) return false;
        if (group == ActorBoneGroup.All) return true;
        var name = bone.Name;
        bool torso = name is "n_root" or "n_hara" or "j_kosi" or "j_kubi" or "j_kao" ||
            Starts(name, "j_sebo_") || Starts(name, "j_mune_") || Starts(name, "j_sako_");
        bool arm = Starts(name, "j_ude_a_") || Starts(name, "j_ude_b_") || name is "j_te_l" or "j_te_r" or "j_hand_l" or "j_hand_r";
        bool leg = Starts(name, "j_asi_") && !Starts(name, "j_asi_oya");
        bool face = ActorBoneLanes.For(bone) == ActorBoneLanes.Face;
        bool finger = Starts(name, "j_oya_") || Starts(name, "j_hito_") || Starts(name, "j_naka_") ||
            Starts(name, "j_kusu_") || Starts(name, "j_ko_");
        return group switch
        {
            ActorBoneGroup.MainJoints => bone.Partial == 0 && (name == "n_root" || torso || arm || leg),
            ActorBoneGroup.Torso => torso,
            ActorBoneGroup.Arms => arm,
            ActorBoneGroup.Legs => leg,
            ActorBoneGroup.Face => face,
            ActorBoneGroup.Fingers => finger,
            ActorBoneGroup.Accessories => !torso && !arm && !leg && !face && !finger,
            _ => false,
        };
    }

    private static bool Starts(string name, string prefix) => name.StartsWith(prefix, StringComparison.Ordinal);
}

internal static class ActorBoneLanes
{
    internal const string All = "bones";
    internal const string Body = "body_bones";
    internal const string Face = "face_bones";
    internal const string Rendered = "render_bones";

    internal static string For(ActorBoneTrack track) => track.RenderedCapture ? Rendered : For(track.Bone);

    internal static string For(ActorBoneId bone) =>
        bone.Slot == ActorBoneSlot.Character && (bone.Name == "j_ago" ||
            bone.Name.StartsWith("j_f_", StringComparison.Ordinal)) ? Face : Body;

    internal static bool IsLane(string track) => track is All or Body or Face or Rendered;
    internal static bool Enabled(System.Collections.Generic.ISet<string> disabled, string track) =>
        !disabled.Contains(All) && !disabled.Contains(track);
}
