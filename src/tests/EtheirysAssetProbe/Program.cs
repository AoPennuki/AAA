using System.Numerics;
using System.Text;
using System.Buffers.Binary;
using Brio.Services.Timeline;
using Lumina;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;

if (args.Length == 0) throw new ArgumentException("Pass one or more installed game/sqpack directories.");
foreach (string root in args)
{
    using var game = new GameData(root, new LuminaOptions { CacheFileResources = false });
    var temp = Directory.CreateTempSubdirectory("aaa-etheirys-test-");
    try
    {
        Console.WriteLine(Path.GetFullPath(root));
        var material = game.GetFile<MtrlFile>(EtheirysAssets.Material)!;
        var model = game.GetFile<MdlFile>(EtheirysAssets.Model)!;
        var group = game.GetFile<SgbFile>(EtheirysAssets.Group)!;
        Check(typeof(BrioSceneObjectDriver).Assembly.GetType("TimelineRecorder.Game.EtheirysModelResources") == null,
            "the shipped plugin contains no private Etheirys file-loader detour");
        Check(material.Constants.Any(parameter => parameter.ConstantId == 0x9A696A17) &&
            model.ModelHeader.MeshCount > 0 &&
            Encoding.UTF8.GetString(model.Strings).TrimEnd('\0') == EtheirysAssets.Material,
            "the original mesh and material remain loadable");
        var rows = group.LayerGroups.SelectMany(g => g.Layers).SelectMany(l => l.InstanceObjects);
        Check(rows.Any(row => row.Object is LayerCommon.BGInstanceObject bg && bg.AssetPath == EtheirysAssets.Model),
            "the original group references the original model");
        var rawText = Encoding.Latin1.GetString(group.Data);
        Check(rawText.Contains("ce_esrth1f_o.avfx") && rawText.Contains("b2521eart1_o.avfx") &&
            rawText.Contains("TMLB") && EtheirysAssets.SourceModelPath(EtheirysAssets.StaticModel) == EtheirysAssets.Model,
            "native VFX, timelines and existing furniture-part track keys retained");
        var pausedModel = EtheirysAssets.ModelVariant(model);
        var pausedGroup = EtheirysAssets.GroupVariant(group.Data);
        var pausedMaterial = EtheirysAssets.MaterialVariant(material);
        int constantOffset = material.Constants.Single(parameter => parameter.ConstantId == 0x9A696A17).ValueOffset;
        int valueOffset = material.Data.Length - material.MaterialHeader.ShaderValueListSize + constantOffset;
        Check(Enumerable.Range(0, 4).Any(i => BinaryPrimitives.ReadSingleLittleEndian(material.Data.AsSpan(valueOffset + i * sizeof(float))) != 0) &&
            pausedMaterial.AsSpan(valueOffset, 16).ToArray().All(value => value == 0) &&
            material.Data.AsSpan(0, valueOffset).SequenceEqual(pausedMaterial.AsSpan(0, valueOffset)) &&
            material.Data.AsSpan(valueOffset + 16).SequenceEqual(pausedMaterial.AsSpan(valueOffset + 16)),
            "paused material zeros only the original nonzero surface/cloud UV velocities");
        Check(ContainsOnlyReferenceReplacement(model.Data, pausedModel, EtheirysAssets.Material, EtheirysAssets.PausedMaterial) &&
            ContainsOnlyReferenceReplacement(group.Data, pausedGroup, EtheirysAssets.Model, EtheirysAssets.PausedModel),
            "paused copies preserve geometry, native effects, timeline bytes and original references");
        Check(game.GetFile(EtheirysAssets.PausedModel) == null && game.GetFile(EtheirysAssets.PausedGroup) == null &&
            game.GetFile(EtheirysAssets.PausedMaterial) == null &&
            EtheirysAssets.SourceModelPath(EtheirysAssets.PausedModel) == EtheirysAssets.Model,
            "the paused aliases do not replace game assets and use the same furniture-part identity");
        // A substitute driver cannot verify rendering. This checks the real serializer and timeline used by both kinds.
        var from = new WorldObjectKeyframe { Position = new(1, 2, 3), Rotation = Quaternion.Identity, Scale = Vector3.One };
        var to = new WorldObjectKeyframe { Position = new(3, 4, 5), Rotation = Quaternion.CreateFromYawPitchRoll(.9f, .2f, -.3f), Scale = Vector3.One };
        var project = new SceneProjectFile();
        foreach (var (kind, source) in new[] { (SceneObjectKind.Model, EtheirysAssets.Model), (SceneObjectKind.Furniture, EtheirysAssets.Group) })
        {
            project.SceneObjects.Add(new SceneObjectEntry { Kind = kind, Path = source, Name = "Etheirys", Initial = new() { Value = from },
                Keys = [new() { Time = 0, Value = from }, new() { Time = 2, Value = to }] });
        }
        var projectPath = Path.Combine(temp.FullName, "rotation.gaaa");
        TimelineIo.SaveSceneProject(projectPath, project);
        var restored = TimelineIo.LoadSceneProject(projectPath);
        Check(restored.SceneObjects.Count == 2 && !File.ReadAllText(projectPath).Contains("aaaet01"), "project stores portable original resource paths");
        foreach (var entry in restored.SceneObjects)
        {
            Check(EtheirysAssets.CanPause(entry), $"the original {entry.Kind} offers the material pause");
            var sample = entry.Sample(1).Value;
            Check(Vector3.Distance(sample.Position, new(2, 3, 4)) < .0001f &&
                MathF.Abs(Quaternion.Dot(sample.Rotation, Quaternion.Slerp(from.Rotation, to.Rotation, .5f))) > .99999f &&
                entry.Sample(4).Value.Rotation == entry.Keys[^1].Value.Rotation, $"{entry.Kind} position and XYZ rotation keys interpolate and hold");
        }
    }
    finally { temp.Delete(recursive: true); }
}

static bool ContainsOnlyReferenceReplacement(byte[] original, byte[] revised, string previous, string replacement)
{
    var oldBytes = Encoding.UTF8.GetBytes(previous + '\0');
    var newBytes = Encoding.UTF8.GetBytes(replacement + '\0');
    var index = original.AsSpan().IndexOf(oldBytes);
    return index >= 0 && original.Length == revised.Length && oldBytes.Length == newBytes.Length &&
        revised.AsSpan(index, newBytes.Length).SequenceEqual(newBytes) &&
        original.AsSpan(0, index).SequenceEqual(revised.AsSpan(0, index)) &&
        original.AsSpan(index + oldBytes.Length).SequenceEqual(revised.AsSpan(index + newBytes.Length));
}
static void Check(bool condition, string description)
{
    if (!condition) throw new InvalidDataException(description);
    Console.WriteLine("PASS " + description);
}
