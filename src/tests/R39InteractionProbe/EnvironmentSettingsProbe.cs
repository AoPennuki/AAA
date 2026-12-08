#nullable enable
using System.Numerics;
using System.Text.Json;
using TimelineRecorder.Game;
using TimelineRecorder.Timeline;

internal static class EnvironmentSettingsProbe
{
    internal static void Verify()
    {
        var lighting = new AmbientLightSettings(new(.5f, .7f, .9f), new(.1f, .2f, .3f), new(.2f), 1.1f, -.1f);
        var environment = new WorldEnvironment(7, lighting)
        {
            Clouds = new(1, 2, new(.6f), new(.2f), 1, .5f),
            Fog = new(new(.4f, .3f, .5f, .9f), 390, 3, .5f, .8f),
            Rain = new(new(.1f, .2f, .3f, .9f), .7f, .6f, 1, 3, .2f),
            Stars = new(10, 2, 4, 1, 8, Vector4.One, .65f),
            Particles = new(1, new(.2f, .4f, .5f, 1), .6f, 3, 2, .5f, 1, .8f, 0.5f),
            Wind = new(280, 25, .8f),
            Water = new(1, 2, 3, 4),
            IndoorBrightness = .4f
        };
        var lightSettings = new SceneLightSettings(SceneLightFalloff.Cubic, 1.25f, 10,
            DynamicShadows: true, CharacterShadows: true, CharacterShadowRange: 24, ShadowNear: .1f, ShadowFar: 36);
        var project = new SceneProjectFile
        {
            ProjectName = "Environment QA",
            World = new()
            {
                Keyframes =
                [
                    new() { Time = 0, ApplyWeather = false, ApplyTime = true, PlayTime = true, MinuteOfDay = 180, TimeSpeed = 10 },
                    new() { Time = 1, ApplyWeather = false, ApplyTime = false, Environment = environment },
                    new() { Time = 2, ApplyWeather = true, ApplyTime = false, WeatherId = 2 },
                    new() { Time = 4, ApplyWeather = false, ApplyTime = false, Environment = new() }
                ]
            },
            SceneObjects = [new() { Kind = SceneObjectKind.SpotLight, Keys =
                [new() { Time = 0, LightSettings = lightSettings }, new() { Time = 2 }] }]
        };

        var serializer = TimelineJsonContext.Default.SceneProjectFile;
        var saved = JsonSerializer.Serialize(project, serializer);
        var reopened = JsonSerializer.Deserialize(saved, serializer)!;
        reopened.World.Normalize();
        var sample = reopened.World.Sample(3)!;
        Check(sample.Environment == environment && sample.ApplyTime && sample.MinuteOfDay == 210 &&
            sample.ApplyWeather && sample.WeatherId == 2, "Weather, time and environment must keep independent timeline channels.");
        Check(reopened.World.Sample(4)!.Environment is { HasOverrides: false },
            "An explicit original environment must clear the earlier override.");
        Check(reopened.SceneObjects[0].Sample(1).LightSettings == lightSettings &&
            reopened.SceneObjects[0].Sample(2).LightSettings == null &&
            !new SceneObjectFrame { LightSettings = lightSettings with { ShadowFar = 0 } }.Normalize(),
            "Advanced light keyframes must round-trip, hold through sampling and reject invalid shadow bounds.");
        Console.WriteLine("PASS sky and ambient edits round-trip and release independently of weather/time; light settings survive project save and playback.");

        CheckReadiness();
        CheckWrites(environment);
        CheckWeatherEffects(environment);
        CheckTransport();
        CheckPreciseClockAndKeys();
        CheckCustomSkyMode(environment);
        CheckWeatherSequenceMode();
        CheckOriginalWeatherControls();
        CheckNativeWeatherWithoutSky();
    }

    private static void CheckReadiness()
    {
        var client = System.Reflection.DispatchProxy.Create<Dalamud.Plugin.Services.IClientState, LoginFixture>();
        using var driver = new KtisisEnvironmentDriver(client, null!, DispatchLog());
        Check(driver.Read(out var loggedOut) == null && loggedOut == EnvironmentReadStatus.NotLoggedIn,
            "Logging out should not be reported as an unsupported client.");
        ((LoginFixture)(object)client).LoggedIn = true;
        Check(driver.Read(out var unsupported) == null &&
            unsupported is EnvironmentReadStatus.UnsupportedClient or EnvironmentReadStatus.UnsupportedSdk,
            "An unverified process must stop before dereferencing any game pointers.");
        Console.WriteLine("PASS environment readiness separates logged out from unsupported native client or SDK");

        static Dalamud.Plugin.Services.IPluginLog DispatchLog() =>
            System.Reflection.DispatchProxy.Create<Dalamud.Plugin.Services.IPluginLog, RootSourceProbe.NullProxy>();
    }

    public class LoginFixture : System.Reflection.DispatchProxy
    {
        public bool LoggedIn { get; set; }
        public uint Territory { get; set; } = 857;
        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args) => method?.Name switch
        {
            "get_IsLoggedIn" => LoggedIn,
            "get_IsGPosing" => false,
            "get_TerritoryType" => Territory,
            _ => throw new InvalidOperationException(method?.Name)
        };
    }

    private static unsafe void CheckNativeWeatherWithoutSky()
    {
        var client = System.Reflection.DispatchProxy.Create<Dalamud.Plugin.Services.IClientState, LoginFixture>();
        ((LoginFixture)(object)client).LoggedIn = true;
        var log = System.Reflection.DispatchProxy.Create<Dalamud.Plugin.Services.IPluginLog, RootSourceProbe.NullProxy>();
        var interop = System.Reflection.DispatchProxy.Create<Dalamud.Plugin.Services.IGameInteropProvider, RootSourceProbe.NullProxy>();
        FFXIVClientStructs.FFXIV.Client.System.Framework.Framework clock = default;
        FFXIVClientStructs.FFXIV.Client.Game.WeatherManager weather = default;
        FFXIVClientStructs.FFXIV.Client.Graphics.Environment.EnvManager environment = default;
        nint clockAddress = (nint)(&clock), environmentAddress = (nint)(&environment), weatherAddress = (nint)(&weather);
        environment.ActiveWeather = 4;
        weather.Weathers[2].NextWeatherId = 11;
        using var driver = new AnamnesisWorldDriver(client, log, interop: interop, getFramework: () => clockAddress,
            getEnvironment: () => environmentAddress, getWeather: () => weatherAddress);
        var sample = new WorldKeyframe { ApplyTime = false, ApplyWeather = true, WeatherId = 57, Environment = new(273) };
        Check(!driver.TryApply(sample) && environment.ActiveWeather == 57 && weather.Weathers[2].NextWeatherId == 57,
            "In ordinary gameplay, an unavailable sky must still allow a requested native weather to take effect.");
        sample.Environment = null;
        Check(driver.TryApply(sample), "Base weather must run on its own.");
        driver.Reset();
        Check(environment.ActiveWeather == 4 && weather.Weathers[2].NextWeatherId == 11,
            "Releasing manual weather must restore both original native weather values.");
        driver.TryApply(sample);
        ((LoginFixture)(object)client).Territory++;
        driver.Update();
        environment.ActiveWeather = 3;
        sample.WeatherId = 25;
        Check(driver.TryApply(sample) && environment.ActiveWeather == 25, "A new territory must allow a fresh weather preview.");
        driver.Reset();
        Check(environment.ActiveWeather == 3, "The new territory must keep its own original weather.");
        Console.WriteLine("PASS real AAA weather driver over SDK field fixtures applies outside GPose with an unavailable sky and restores the active and pending weather.");
    }

    private static void CheckTransport()
    {
        var world = new RecordingWorld();
        using var editor = CameraHandoffProbe.Create(new(), world: world);
        editor.ManualWorld.ApplyWeather = true;
        editor.ManualWorld.WeatherId = 2;
        editor.PreviewWeather();
        editor.ManualWorld.Environment = new(29);
        editor.PreviewWorldEnvironment();
        editor.WorldTimeline.Keyframes.Add(new() { Time = 1, ApplyWeather = false, ApplyTime = false });
        editor.PlayDirector();
        Check(world.Output?.Environment?.SkyTextureId == 29, "A scene without environment keys must retain its manual sky.");
        editor.StopDirectorPlayback();

        editor.WorldTimeline.Keyframes[0].Environment = new(7);
        editor.WorldTimeline.Keyframes.Add(new() { Time = 2, ApplyWeather = false, ApplyTime = false, Environment = new(9) });
        editor.SetDirectorCurrentTime(0, evaluate: false);
        editor.PlayDirector();
        Check(world.Output is { Environment: null, WeatherId: 2 }, "Starting before the first sky key must release only the preview sky.");
        for (int frame = 0; frame < 11; frame++) editor.Update(.1f);
        Check(world.Output?.Environment?.SkyTextureId == 7, "Playback must use the first authored sky.");
        editor.SetDirectorCurrentTime(2, evaluate: true);
        Check(world.Output?.Environment?.SkyTextureId == 9, "Seeking must show the authored sky at the new cursor.");

        editor.ManualWorld.Environment = new(29);
        editor.PreviewWorldEnvironment();
        Check(world.Output?.Environment?.SkyTextureId == 29, "A paused director must still support an explicit editing preview.");
        editor.PlayDirector();
        Check(world.Output is { Environment.SkyTextureId: 9, WeatherId: 2 },
            "Resuming must return to the environment timeline and preserve the independent manual weather.");
        Console.WriteLine("PASS director play and seek acquire authored environment keys while preserving unrelated manual world controls.");
    }

    private static void CheckPreciseClockAndKeys()
    {
        var world = new RecordingWorld();
        using var editor = CameraHandoffProbe.Create(new(), world: world);
        var clock = new WorldKeyframe { ApplyWeather = true, WeatherId = 137, PlayTime = true, TimeSpeed = .5, DayOfMonth = 31 };
        clock.SetSecondOfDay(40842);
        editor.WorldTimeline.Keyframes.Add(clock);
        editor.SetDirectorCurrentTime(1, evaluate: false);
        editor.ManualWorld.Environment = new(273);
        editor.AddEnvironmentKeyAtCursor();
        editor.ManualWorld.Environment = new(0);
        editor.AddEnvironmentKeyAtCursor();
        Check(editor.WorldTimeline.Keyframes.Count == 2 && editor.WorldTimeline.Sample(1)!.Environment?.SkyTextureId == 0,
            "Rewriting an environment key at the same cursor must not add another key.");
        editor.UndoTimelineEdit();
        var result = editor.WorldTimeline.Sample(1)!;
        Check(result.Environment?.SkyTextureId == 273 && result.WeatherId == 137 &&
            result.DayOfMonth == 31 && result.SecondOfDay == 40872,
            "An independent environment key must preserve earlier weather and the advancing second-precision clock.");
        editor.ManualWorld.ApplyTime = true;
        editor.ManualWorld.SetSecondOfDay(40842);
        editor.PreviewWorldTime();
        Check(world.Output?.SecondOfDay == 40842, "Manual clock preview must preserve seconds.");
        Check(Anamnesis.TimePlayback.ToEorzeaSeconds(680, 31, 42) == 30 * 86400L + 40842,
            "The native clock timestamp must include the date and seconds.");
        var saved = JsonSerializer.Serialize(clock, TimelineJsonContext.Default.WorldKeyframe);
        Check(JsonSerializer.Deserialize(saved, TimelineJsonContext.Default.WorldKeyframe)?.SecondOfDay == 40842 &&
            JsonSerializer.Deserialize("{\"MinuteOfDay\":680}", TimelineJsonContext.Default.WorldKeyframe)?.SecondOfDay == 40800,
            "Second-precision keys and earlier projects must both load correctly.");
        Console.WriteLine("PASS environment keys preserve independently advancing precise time and special weather, with undo and old project compatibility.");
    }

    private static void CheckCustomSkyMode(WorldEnvironment environment)
    {
        var world = new RecordingWorld();
        var scene = new SkySceneDriver();
        using var editor = CameraHandoffProbe.Create(new(), world: world);
        editor.AttachSceneObjectDriver(scene);
        Check(!editor.CustomSkyActive && !editor.ManualWorld.ApplyWeather &&
            editor.PreviewWorld() && world.Output is { ApplyWeather: false },
            "New projects and default time previews must follow the game's weather.");
        editor.ManualWorld.ApplyWeather = true;
        editor.ManualWorld.WeatherId = 137;
        editor.ManualWorld.SetSecondOfDay(40842);
        editor.ManualWorld.Environment = environment;
        editor.PreviewWorld();
        Check(editor.CustomSkyActive && world.Output?.Environment == environment,
            "Existing sky overrides must still work with the old project format.");

        editor.SetCustomSky(true);
        var moon = editor.AddSceneObject(SceneObjectKind.Model, "moon.mdl")!;
        var effect = editor.AddSceneObject(SceneObjectKind.StaticVfx, "sky.avfx")!;
        var other = editor.AddSceneObject(SceneObjectKind.Furniture, "ordinary.sgb")!;
        var hidden = editor.AddSceneObject(SceneObjectKind.Model, "disabled.mdl")!;
        editor.SetSceneObjectEnabled(hidden.Id, false);
        editor.SetSceneSkyLayer(moon, true);
        editor.SetSceneSkyLayer(effect, true);
        editor.SetSceneSkyLayer(hidden, true);
        scene.SetPaused(true);
        int originalPreviews = scene.PreviewCount;
        editor.SetCustomSky(false);
        Check(world.Output is { ApplyWeather: false, SecondOfDay: 40842 } &&
            world.Output.Environment == environment.WithoutWeatherOverrides() &&
            !scene.Contains(moon.Id) && !scene.Contains(effect.Id) && scene.Contains(other.Id) &&
            !scene.Contains(hidden.Id) && !editor.PreviewSceneObject(effect.Id),
            "Game mode must release all weather channels, remove tagged assets, and preserve time and lighting.");
        Check(editor.ManualWorld.Environment == environment && moon.Enabled && effect.Enabled,
            "Changing modes must leave the authored settings and visibility intact.");
        Check(!editor.CaptureLiveSceneObject(effect).Enabled && !editor.CaptureLiveSceneObject(moon).Enabled &&
            editor.CaptureLiveSceneObject(other).Enabled, "Live scene output must not show assets suppressed by the weather mode.");
        editor.ReadCurrentWorld();
        Check(editor.ManualWorld is { ApplyWeather: true, WeatherId: 137 } && editor.ManualWorld.Environment == environment,
            "Reading the weather panel in original mode must retain the authored weather and sky.");

        editor.UndoTimelineEdit();
        Check(world.Output is { ApplyWeather: true, WeatherId: 137 } && world.Output.Environment == environment &&
            scene.Contains(moon.Id) && scene.Contains(effect.Id) &&
            scene.Contains(other.Id) && !scene.Contains(hidden.Id) && scene.PreviewCount == originalPreviews + 1,
            "Undo must restore the same weather and start active sky VFX while the director is paused.");
        editor.RedoTimelineEdit();
        Check(!editor.CustomSkyActive && !scene.Contains(effect.Id), "Redo must restore original game weather.");
        var key = new WorldKeyframe { Time = 0, ApplyTime = false, ApplyWeather = true, WeatherId = 8, Environment = environment };
        editor.WorldTimeline.Keyframes.Add(key);
        editor.SetDirectorCurrentTime(0, evaluate: true);
        Check(world.Output is { ApplyWeather: true, WeatherId: 8 } && world.Output.Environment == environment.WithoutWeatherOverrides(),
            "A normal weather key must still play when the custom sky layer is off.");
        var project = new SceneProjectFile { World = editor.WorldTimeline.Clone(), SceneObjects = editor.SceneObjectsArchive() };
        var serializer = TimelineJsonContext.Default.SceneProjectFile;
        var restored = JsonSerializer.Deserialize(JsonSerializer.Serialize(project, serializer), serializer)!;
        Check(restored.World.CustomSkyEnabled == false && restored.World.Keyframes[0].Environment == environment &&
            restored.SceneObjects.Count(entry => entry.UseAsSkyLayer) == 3 && restored.SceneObjects.Any(entry => !entry.Enabled),
            "The scene project must retain custom assets and keys while in original game mode.");
        string path = Path.Combine(Path.GetTempPath(), $"aaa-sky-{Guid.NewGuid():N}.gaaa");
        try
        {
            // Both projects select game weather. Their held skies and weather drafts still differ.
            restored.World.Keyframes[0].Environment = environment with { SkyTextureId = 9 };
            File.WriteAllText(path, JsonSerializer.Serialize(restored, serializer));
            world.Readable = false;
            editor.LoadSceneProject(path, SceneProjectSections.All);
            var loadedEffect = editor.SceneObjects.Single(entry => entry.Id == effect.Id);
            Check(!editor.CustomSkyActive && !scene.Contains(loadedEffect.Id) &&
                world.Output is { ApplyWeather: true, WeatherId: 8 } && editor.ManualWorld.Environment?.SkyTextureId == 9,
                "Opening another project in the same mode must replace its saved sky and keep it inactive.");
            editor.SetCustomSky(true);
            Check(world.Output is { ApplyWeather: true, WeatherId: 8, Environment.SkyTextureId: 9 } &&
                scene.Contains(loadedEffect.Id), "Reactivating custom mode must use the imported weather, sky and layers.");
        }
        finally { File.Delete(path); }
        Console.WriteLine("PASS original and custom weather switch reversibly through undo and project changes, including paused VFX and outgoing layer visibility.");
    }

    private static void CheckWeatherSequenceMode()
    {
        var world = new RecordingWorld();
        using var editor = CameraHandoffProbe.Create(new(), world: world);
        editor.SetCustomSky(true);
        editor.SetWeatherSequenceEntry(0, weatherId: 7, seconds: .2f);
        editor.SetWeatherSequenceEntry(1, weatherId: 9, seconds: .2f);
        editor.StartDirectWeatherSequence();
        Check(editor.IsDirectWeatherPlaying && world.Output is { ApplyWeather: true, WeatherId: 7 },
            "The sequence must start in custom weather mode.");
        editor.SetCustomSky(false);
        for (int i = 0; i < 3; i++) editor.Update(.1f);
        Check(!editor.IsDirectWeatherPlaying && world.Output is { ApplyWeather: false },
            "Original game weather must suspend the sequence.");
        editor.SetCustomSky(true);
        Check(editor.IsDirectWeatherPlaying && world.Output is { ApplyWeather: true, WeatherId: 7 },
            "Restoring custom weather must resume the sequence at the same place.");
        for (int i = 0; i < 3; i++) editor.Update(.1f);
        Check(world.Output is { ApplyWeather: true, WeatherId: 9 }, "The restored sequence must advance again.");
        Console.WriteLine("PASS weather sequences suspend in game weather mode and resume in custom weather mode.");
    }

    private static void CheckOriginalWeatherControls()
    {
        var world = new RecordingWorld();
        using var editor = CameraHandoffProbe.Create(new(), world: world);
        editor.SetCustomSky(false);
        editor.ManualWorld.ApplyWeather = true;
        editor.ManualWorld.WeatherId = 34;
        Check(editor.PreviewWeather() && !editor.CustomSkyActive && editor.ManualWeatherChecked &&
            world.Output is { ApplyWeather: true, WeatherId: 34 }, "An ordinary weather selection must apply directly in game mode.");
        editor.ManualWorld.ApplyWeather = false;
        editor.PreviewWeather();
        Check(!editor.ManualWeatherChecked && world.Output is not { ApplyWeather: true },
            "Turning off manual control must give weather back to the game.");
        editor.SetWeatherSequenceEntry(0, weatherId: 7, seconds: .2f);
        editor.SetWeatherSequenceEntry(1, weatherId: 9, seconds: .2f);
        editor.StartDirectWeatherSequence();
        for (int i = 0; i < 3; i++) editor.Update(.1f);
        Check(!editor.CustomSkyActive && editor.IsDirectWeatherPlaying && world.Output is { ApplyWeather: true, WeatherId: 9 },
            "The original weather sequence must start and advance without enabling Ktisis.");
        editor.SetCustomSky(true);
        editor.ManualWorld.ApplyWeather = true;
        editor.ManualWorld.WeatherId = 57;
        editor.PreviewWeather();
        editor.SetCustomSky(false);
        Check(!editor.ManualWeatherChecked && world.Output is not { ApplyWeather: true },
            "Returning to the original sky must release a custom weather preview.");
        editor.AddWorldKeyframe();
        Check(!editor.WorldTimeline.Keyframes.Single().ApplyWeather,
            "A visibly unchecked weather channel must stay out of newly authored keys.");
        editor.ManualWorld.WeatherId = 22;
        editor.PreviewWeather();
        Check(editor.ManualWeatherChecked && world.Output is { ApplyWeather: true, WeatherId: 22 },
            "The next ordinary weather selection must work immediately.");
        editor.SetCustomSky(true);
        editor.SetCustomSky(false);
        Check(!editor.ManualWeatherChecked && world.Output is not { ApplyWeather: true },
            "Returning from custom sky must also release an earlier manual selection.");
        Console.WriteLine("PASS original weather selection, release, sequence and resume after a custom preview.");
    }

    private sealed class SkySceneDriver : ISceneObjectDriver
    {
        private readonly Dictionary<string, SceneObjectFrame> frames = new();
        internal int PreviewCount { get; private set; }
        public bool IsAvailable => true;
        public bool IsPaused { get; private set; }
        public string Status => "";
        public Vector3? Anchor => Vector3.Zero;
        public bool Contains(string id) => frames.ContainsKey(id);
        public SceneObjectCreateResult Create(SceneObjectEntry entry, ActorBinding? caster = null, ActorBinding? target = null)
        {
            if (entry.IsVfx && IsPaused) return SceneObjectCreateResult.Waiting;
            frames[entry.Id] = entry.Initial.Clone();
            return SceneObjectCreateResult.Started;
        }
        public SceneObjectCreateResult PreviewVfx(SceneObjectEntry entry, SceneObjectFrame frame, ActorBinding? caster = null, ActorBinding? target = null)
        {
            PreviewCount++;
            frames[entry.Id] = frame.Clone();
            return SceneObjectCreateResult.Started;
        }
        public bool TryApply(string id, SceneObjectFrame frame)
        {
            if (!frames.ContainsKey(id)) return false;
            frames[id] = frame.Clone();
            return true;
        }
        public bool TryRead(string id, out SceneObjectFrame frame)
        {
            frame = frames.GetValueOrDefault(id)?.Clone() ?? new();
            return Contains(id);
        }
        public void Remove(string id) => frames.Remove(id);
        public void Clear() => frames.Clear();
        public void SetPaused(bool paused) => IsPaused = paused;
        public void Update() { }
        public void Dispose() => Clear();
    }

    private sealed class RecordingWorld : IWorldDriver
    {
        internal WorldKeyframe? Output { get; private set; }
        internal bool Readable { get; set; } = true;
        public string Status => "";
        public bool TryRead(out WorldKeyframe frame) { frame = new(); return Readable; }
        public bool TryApply(WorldKeyframe frame) { Output = WorldTimeline.CloneKey(frame); return true; }
        public void Reset() => Output = null;
        public void Update() { }
        public void Dispose() { }
    }

    private static unsafe void CheckWrites(WorldEnvironment environment)
    {
        Span<byte> state = stackalloc byte[0x2F8];
        state.Fill(0x55);
        fixed (byte* address = state)
        {
            var fields = (KtisisEnvironmentDriver.EnvironmentFields*)address;
            fields->Apply(new WorldEnvironment(environment.SkyTextureId));
            Check(fields->Sky == 7 && state[0x20] == 0x55, "Sky edits cannot replace ambient parameters.");
            fields->Apply(new WorldEnvironment(Lighting: environment.Lighting));
            Check(fields->Sky == 7 && fields->Sunlight == environment.Lighting!.Sunlight &&
                fields->Saturation == environment.Lighting.Saturation &&
                fields->Temperature == environment.Lighting.Temperature, "The native environment fields were not written.");
        }
        for (int offset = 0; offset < state.Length; offset++)
            if (offset is not (>= 0x08 and <= 0x0B or >= 0x20 and <= 0x43 or >= 0x48 and <= 0x4F))
                Check(state[offset] == 0x55, $"An unowned environment byte changed at offset {offset:X}.");
        Console.WriteLine("PASS native environment write fixture touches only the sky ID and named lighting fields.");
    }

    private static unsafe void CheckWeatherEffects(WorldEnvironment environment)
    {
        Span<byte> state = stackalloc byte[0x2F8];
        state.Fill(0x55);
        fixed (byte* address = state)
        {
            var fields = (KtisisEnvironmentDriver.EnvironmentFields*)address;
            fields->Apply(environment with { SkyTextureId = null, Lighting = null });
            var read = fields->Read();
            Check(read.Clouds == environment.Clouds && read.Fog == environment.Fog && read.Rain == environment.Rain &&
                read.Stars == environment.Stars && read.Particles == environment.Particles && read.Wind == environment.Wind,
                "The weather controls must round-trip through their own native fields.");
        }
        for (int offset = 0; offset < state.Length; offset++)
            if (offset is not (>= 0x98 and <= 0xD7 or >= 0xE0 and <= 0xE7 or
                >= 0x148 and <= 0x17F or >= 0x184 and <= 0x197 or >= 0x1A8 and <= 0x1E3))
                Check(state[offset] == 0x55, $"An unowned weather byte changed at offset {offset:X}.");
        Check(!(environment with { Wind = new(0, 0, float.NaN) }).IsValid &&
            !(environment with { Particles = environment.Particles! with { Texture = 0 } }).IsValid &&
            !(environment with { IndoorBrightness = 2 }).IsValid,
            "Invalid effects must be rejected before requesting native writes.");

        KtisisEnvironmentDriver.WaterClockFields clocks = default;
        clocks.Apply(environment.Water!);
        Check(clocks.Read() == environment.Water && sizeof(KtisisEnvironmentDriver.WaterClockFields) == 16,
            "The four water counters must remain isolated from the other renderer fields.");
        Console.WriteLine("PASS cloud, fog, rain, stars, particles, wind and water fixtures keep named fields and untouched bytes separate.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
