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
        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args) =>
            method?.Name == "get_IsLoggedIn" ? LoggedIn : throw new InvalidOperationException(method?.Name);
    }

    private static void CheckTransport()
    {
        var world = new RecordingWorld();
        using var editor = CameraHandoffProbe.Create(new(), world: world);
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

    private sealed class RecordingWorld : IWorldDriver
    {
        internal WorldKeyframe? Output { get; private set; }
        public string Status => "";
        public bool TryRead(out WorldKeyframe frame) { frame = new(); return true; }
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
