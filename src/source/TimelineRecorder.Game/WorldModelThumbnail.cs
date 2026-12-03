#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Brio.Resources;
using Brio.Resources.Extra;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using Lumina.Models.Models;
using TimelineRecorder.Timeline;

namespace TimelineRecorder.Game;

internal static class WorldModelThumbnail
{
    internal const int Width = 168, Height = 112;
    internal readonly record struct Run(int X, int Y, int Width, uint Color);
    private sealed record PlacedModel(string Path, Matrix4x4 Transform, int Index);
    private sealed record PreviewMesh(ushort[] Indices, Vector3[] Points);
    private readonly record struct PlacedMesh(PreviewMesh Mesh, Matrix4x4 Transform, bool Focused);

    internal static async Task<Run[]?> ReadAsync(GameDataProvider data, string path, CancellationToken cancellation = default)
    {
        var file = await data.GetFileAsync<MdlFile>(path, cancellation).ConfigureAwait(false);
        if (file == null) return null;
        return Render(new Model(file), cancellation);
    }

    internal static Run[]? Render(Model model, CancellationToken cancellation = default)
    {
        var view = View();
        return Draw(VisibleMeshes(model).Select(mesh => new PlacedMesh(ReadGeometry(mesh), view, false)).ToArray(), cancellation);
    }

    internal static async Task<Run[]?> ReadAssemblyAsync(GameDataProvider data, IReadOnlyList<SceneModelPart> parts,
        int? focusIndex = null, string? focusPath = null, CancellationToken cancellation = default)
    {
        var placed = new List<PlacedModel>();
        var authored = new Dictionary<string, SgbFile>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            if (!await AddPart(part.Path, Transform(part.Position, part.Rotation, part.Scale), i, 0).ConfigureAwait(false))
                return null;
        }

        // Native children may share a model path. Highlight by placement for map layouts,
        // and by asset inside its parent group only when that identifies exactly one child.
        bool uniqueChild = focusPath == null || placed.Count(item => IsFocus(item)) == 1;
        var meshes = new List<PlacedMesh>();
        var sources = new Dictionary<string, PreviewMesh[]>(StringComparer.OrdinalIgnoreCase);
        var view = View();
        foreach (var item in placed)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!sources.TryGetValue(item.Path, out var source))
            {
                if (await data.GetFileAsync<MdlFile>(item.Path, cancellation).ConfigureAwait(false) is not { } model) return null;
                sources[item.Path] = source = VisibleMeshes(new Model(model)).Select(ReadGeometry).ToArray();
            }
            var transform = item.Transform * view;
            bool focused = uniqueChild && IsFocus(item);
            foreach (var mesh in source) meshes.Add(new(mesh, transform, focused));
        }
        return Draw(meshes, cancellation);

        bool IsFocus(PlacedModel item) => (focusIndex != null || focusPath != null) &&
            (focusIndex == null || item.Index == focusIndex) &&
            (focusPath == null || string.Equals(item.Path, focusPath, StringComparison.OrdinalIgnoreCase));

        async Task<bool> AddPart(string path, Matrix4x4 transform, int index, int depth)
        {
            cancellation.ThrowIfCancellationRequested();
            if (path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
            {
                placed.Add(new(path, transform, index));
                return true;
            }
            if (!path.EndsWith(".sgb", StringComparison.OrdinalIgnoreCase) || depth > 4 || !seen.Add(path)) return false;
            if (!authored.TryGetValue(path, out var file))
            {
                if (await data.GetFileAsync<SgbFile>(path, cancellation).ConfigureAwait(false) is not { } group) return false;
                authored.Add(path, file = group);
            }
            foreach (var scene in file.LayerGroups)
            foreach (var layer in scene.Layers)
            foreach (var child in layer.InstanceObjects)
            {
                string? childPath = child.Object switch
                {
                    LayerCommon.BGInstanceObject bg => bg.AssetPath,
                    LayerCommon.SharedGroupInstanceObject group => group.AssetPath,
                    _ => null,
                };
                if (string.IsNullOrWhiteSpace(childPath)) continue;
                var local = child.Transform;
                var matrix = Transform(new(local.Translation.X, local.Translation.Y, local.Translation.Z),
                    Quaternion.CreateFromYawPitchRoll(local.Rotation.Y, local.Rotation.X, local.Rotation.Z),
                    new(local.Scale.X, local.Scale.Y, local.Scale.Z));
                if (!await AddPart(PathData.Normalize(childPath), matrix * transform, index, depth + 1).ConfigureAwait(false))
                    return false;
            }
            seen.Remove(path);
            return true;
        }
    }

    private static IEnumerable<Mesh> VisibleMeshes(Model model) => model.Meshes.Where(mesh =>
        mesh.Types.Any(type => type is Mesh.MeshType.Main or Mesh.MeshType.Glass or Mesh.MeshType.Water));

    internal static async Task<ScenePartPlacement?> PickPartAsync(GameDataProvider data, IReadOnlyList<ScenePartPlacement> placements,
        Vector3 origin, Vector3 direction, CancellationToken cancellation)
    {
        float nearest = float.PositiveInfinity;
        ScenePartPlacement? hit = null;
        bool ambiguous = false;
        foreach (var instances in placements.Where(p => p.Part.Path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
            .GroupBy(p => p.Part.Path, StringComparer.OrdinalIgnoreCase))
        {
            cancellation.ThrowIfCancellationRequested();
            var file = await data.GetFileAsync<MdlFile>(instances.Key, cancellation).ConfigureAwait(false);
            if (file == null) continue;
            PreviewMesh[]? meshes = null;
            foreach (var placed in instances)
            {
                var world = placed.World;
                if (!Matrix4x4.Invert(Transform(world.Position, world.Rotation, world.Scale), out var inverse)) continue;
                var ray = Vector3.Transform(origin, inverse);
                // Keep the world's ray parameter even for scaled instances.
                var axis = Vector3.TransformNormal(direction, inverse);
                var box = file.ModelBoundingBoxes;
                if (box.Min is { Length: >= 3 } min && box.Max is { Length: >= 3 } max &&
                    !MayHitBox(ray, axis, new(min[0], min[1], min[2]), new(max[0], max[1], max[2]))) continue;
                meshes ??= VisibleMeshes(new Model(file)).Select(ReadGeometry).ToArray();
                float distance = float.PositiveInfinity;
                foreach (var mesh in meshes)
                    distance = Math.Min(distance, MeshDistance(mesh.Points, mesh.Indices, ray, axis, cancellation));
                if (!float.IsFinite(distance)) continue;
                if (distance < nearest - .0001f)
                {
                    nearest = distance;
                    hit = placed;
                    ambiguous = false;
                }
                else if (Math.Abs(distance - nearest) <= .0001f && hit?.Part.Id != placed.Part.Id) ambiguous = true;
            }
        }
        return ambiguous ? null : hit;
    }

    private static bool MayHitBox(Vector3 origin, Vector3 axis, Vector3 min, Vector3 max)
    {
        if (!Finite(min) || !Finite(max) || min.X >= max.X || min.Y >= max.Y || min.Z >= max.Z) return true;
        float near = 0, far = float.PositiveInfinity;
        for (int i = 0; i < 3; i++)
        {
            if (Math.Abs(axis[i]) < 1e-12f)
            {
                if (origin[i] < min[i] || origin[i] > max[i]) return false;
                continue;
            }
            float a = (min[i] - origin[i]) / axis[i], b = (max[i] - origin[i]) / axis[i];
            near = Math.Max(near, Math.Min(a, b));
            far = Math.Min(far, Math.Max(a, b));
            if (far < near) return false;
        }
        return true;
    }

    internal static float MeshDistance(Vector3[] vertices, ushort[] indices, Vector3 origin, Vector3 direction,
        CancellationToken cancellation = default)
    {
        float nearest = float.PositiveInfinity;
        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            if (i % 12288 == 0) cancellation.ThrowIfCancellationRequested();
            int a = indices[i], b = indices[i + 1], c = indices[i + 2];
            if (a >= vertices.Length || b >= vertices.Length || c >= vertices.Length) continue;
            var edge1 = vertices[b] - vertices[a];
            var edge2 = vertices[c] - vertices[a];
            var p = Vector3.Cross(direction, edge2);
            float det = Vector3.Dot(edge1, p);
            if (Math.Abs(det) <= 1e-9f) continue;
            var start = origin - vertices[a];
            float u = Vector3.Dot(start, p) / det;
            if (u < 0 || u > 1) continue;
            var q = Vector3.Cross(start, edge1);
            float v = Vector3.Dot(direction, q) / det;
            if (v < 0 || u + v > 1) continue;
            float t = Vector3.Dot(edge2, q) / det;
            if (t >= 0 && t < nearest) nearest = t;
        }
        return nearest;
    }

    private static Matrix4x4 View() => Matrix4x4.CreateRotationY(.63f) * Matrix4x4.CreateRotationX(.34f);

    private static Matrix4x4 Transform(Vector3 position, Quaternion rotation, Vector3 scale) =>
        Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(position);

    private static PreviewMesh ReadGeometry(Mesh mesh) =>
        new(mesh.Indices, mesh.Vertices.Select(vertex => vertex.Position is { } point
            ? new Vector3(point.X, point.Y, point.Z) : new Vector3(float.NaN)).ToArray());

    private static Run[]? Draw(IReadOnlyList<PlacedMesh> meshes, CancellationToken cancellation)
    {
        Vector2 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        Vector2 focusedMin = min, focusedMax = max;
        int largestMesh = 0;
        foreach (var (mesh, transform, focused) in meshes)
        {
            cancellation.ThrowIfCancellationRequested();
            largestMesh = Math.Max(largestMesh, mesh.Points.Length);
            foreach (var vertex in mesh.Points)
            {
                var point = Vector3.Transform(vertex, transform);
                if (!Finite(point)) continue;
                var xy = new Vector2(point.X, -point.Y);
                min = Vector2.Min(min, xy);
                max = Vector2.Max(max, xy);
                if (focused)
                {
                    focusedMin = Vector2.Min(focusedMin, xy);
                    focusedMax = Vector2.Max(focusedMax, xy);
                }
            }
        }
        var extent = max - min;
        if (!float.IsFinite(extent.LengthSquared()) || extent.LengthSquared() < .000001f) return null;
        var center = (min + max) * .5f;
        float scale = MathF.Min((Width - 12) / MathF.Max(extent.X, .0001f), (Height - 12) / MathF.Max(extent.Y, .0001f));
        var pixels = new byte[Width * Height];
        var depth = new float[pixels.Length];
        Array.Fill(depth, float.PositiveInfinity);
        var light = Vector3.Normalize(new Vector3(-.45f, .7f, -1f));

        // Repeated assets share their source vertices. Rasterize one placement at a time.
        var scratch = ArrayPool<Vector3>.Shared.Rent(largestMesh);
        try
        {
            foreach (var (mesh, transform, focused) in meshes)
            {
                cancellation.ThrowIfCancellationRequested();
                var points = scratch.AsSpan(0, mesh.Points.Length);
                for (int i = 0; i < points.Length; i++) points[i] = Vector3.Transform(mesh.Points[i], transform);
                var indices = mesh.Indices;
                for (int i = 0; i + 2 < indices.Length; i += 3)
                {
                    if (i % 12288 == 0) cancellation.ThrowIfCancellationRequested();
                    int ia = indices[i], ib = indices[i + 1], ic = indices[i + 2];
                    if (ia >= points.Length || ib >= points.Length || ic >= points.Length) continue;
                    Vector3 a = points[ia], b = points[ib], c = points[ic];
                    if (Finite(a) && Finite(b) && Finite(c)) Fill(a, b, c, focused);
                }
            }
        }
        finally { ArrayPool<Vector3>.Shared.Return(scratch); }

        var runs = new List<Run>();
        for (int y = 0; y < Height; y++)
        {
            int row = y * Width;
            for (int x = 0; x < Width;)
            {
                byte shade = pixels[row + x];
                int end = x + 1;
                while (end < Width && pixels[row + end] == shade) end++;
                if (shade != 0)
                {
                    uint color = (uint)(75 + 22 * (shade & 7));
                    uint rgba = shade > 8 ? 0xfff0a000u + (color / 3 << 8) + color / 3 :
                        0xff000000u | (color + 13u) << 16 | (color + 6u) << 8 | color;
                    runs.Add(new(x, y, end - x, rgba));
                }
                x = end;
            }
        }
        if (float.IsFinite(focusedMin.X) && pixels.Count(shade => shade > 8) < 9)
        {
            var focus = ((focusedMin + focusedMax) * .5f - center) * scale + new Vector2(Width, Height) * .5f;
            int x = Math.Clamp((int)focus.X, 3, Width - 4), y = Math.Clamp((int)focus.Y, 3, Height - 4);
            const uint marker = 0xffffbb43;
            for (int dy = -3; dy <= 3; dy++)
                runs.Add(new(x - (dy == 0 ? 3 : 0), y + dy, dy == 0 ? 7 : 1, marker));
        }
        return runs.Count == 0 ? null : runs.ToArray();

        Vector2 Screen(Vector3 p) => (new Vector2(p.X, -p.Y) - center) * scale + new Vector2(Width, Height) * .5f;
        void Fill(Vector3 a, Vector3 b, Vector3 c, bool focused)
        {
            Vector2 pa = Screen(a), pb = Screen(b), pc = Screen(c);
            // The rasterizer samples pixel centers. Triangles without any candidate samples need no shading.
            int x0 = Math.Max((int)MathF.Ceiling(MathF.Min(pa.X, MathF.Min(pb.X, pc.X)) - .5f), 0);
            int x1 = Math.Min((int)MathF.Floor(MathF.Max(pa.X, MathF.Max(pb.X, pc.X)) - .5f), Width - 1);
            int y0 = Math.Max((int)MathF.Ceiling(MathF.Min(pa.Y, MathF.Min(pb.Y, pc.Y)) - .5f), 0);
            int y1 = Math.Min((int)MathF.Floor(MathF.Max(pa.Y, MathF.Max(pb.Y, pc.Y)) - .5f), Height - 1);
            if (x0 > x1 || y0 > y1) return;
            float area = Edge(pa, pb, pc);
            if (MathF.Abs(area) < .0001f) return;
            var normal = Vector3.Cross(b - a, c - a);
            if (normal.LengthSquared() < 1e-14f) return;
            if (normal.Z > 0) normal = -normal;
            byte shade = (byte)((focused ? 8 : 0) + 1 +
                Math.Clamp((int)MathF.Round(6 * MathF.Max(0, Vector3.Dot(Vector3.Normalize(normal), light))), 0, 6));
            for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                Vector2 p = new(x + .5f, y + .5f);
                float wa = Edge(pb, pc, p) / area, wb = Edge(pc, pa, p) / area;
                float wc = 1f - wa - wb;
                if (wa < 0 || wb < 0 || wc < 0) continue;
                float z = wa * a.Z + wb * b.Z + wc * c.Z;
                int index = y * Width + x;
                if (z >= depth[index]) continue;
                depth[index] = z;
                pixels[index] = shade;
            }
        }
    }

    private static bool Finite(Vector3 value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
    private static float Edge(Vector2 a, Vector2 b, Vector2 p) => (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);
}
