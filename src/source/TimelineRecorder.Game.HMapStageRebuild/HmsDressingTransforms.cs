// SPDX-License-Identifier: AGPL-3.0-only
// Ported from HMapSync Features/CutsceneDressing/CutsceneDressingService.cs
// f62459344c41597ffbf7a7abc8124e595ad4bc84, ToQuaternion default mode.
// Modified 2026-11-27: keep the ClientStructs-compatible interpolation mode only.
using System.Numerics;
using Aaa.MapAdditionalContent;

namespace Aaa.MapStageRebuild;

internal static class HmsDressingTransforms
{
    internal static Quaternion ToQuaternion(Vector3 e) =>
        Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(
            Matrix4x4.CreateRotationX(e.X) * Matrix4x4.CreateRotationY(e.Y) * Matrix4x4.CreateRotationZ(e.Z)));

    internal static Matrix4x4 Compose(SceneAsset.Placement placement) =>
        Matrix4x4.CreateScale(placement.Scale) * Matrix4x4.CreateFromQuaternion(ToQuaternion(placement.Rotation)) *
        Matrix4x4.CreateTranslation(placement.Position);
}

