using System.Reflection;
using Dalamud.Plugin.Services;
using TimelineRecorder.Timeline;
using TimelineRecorder.Ui;

internal static class WorldModelPickerProbe
{
    internal static void Verify()
    {
        string directory = Directory.CreateTempSubdirectory("aaa-world-picker-").FullName;
        try
        {
            var log = DispatchProxy.Create<IPluginLog, RootSourceProbe.NullProxy>();
            SceneObjectPickerPreferences.Initialize(directory, log);
            Check(SceneObjectPickerPreferences.WorldKind == SceneObjectKind.Furniture &&
                SceneObjectPickerPreferences.WorldModelKind == SceneObjectKind.Model, "Initial picker types");
            SceneObjectPickerPreferences.Remember(SceneObjectKind.Furniture, confirmedModelChoice: true);
            SceneObjectPickerPreferences.Initialize(directory, log);
            Check(SceneObjectPickerPreferences.WorldKind == SceneObjectKind.Furniture &&
                SceneObjectPickerPreferences.WorldModelKind == SceneObjectKind.Furniture, "Furniture confirmation after reopen");
            SceneObjectPickerPreferences.Remember(SceneObjectKind.Model);
            Check(SceneObjectPickerPreferences.WorldKind == SceneObjectKind.Model &&
                SceneObjectPickerPreferences.WorldModelKind == SceneObjectKind.Model, "The world model browser defaults to loading a world model");
            SceneObjectPickerPreferences.Remember(SceneObjectKind.Model, confirmedModelChoice: true);
            SceneObjectPickerPreferences.Initialize(directory, log);
            Check(SceneObjectPickerPreferences.WorldKind == SceneObjectKind.Model &&
                SceneObjectPickerPreferences.WorldModelKind == SceneObjectKind.Model, "Model confirmation after reopen");
            Console.WriteLine("PASS the picker remembers world models and furniture across sessions, and the model browser defaults to loading a world model");
        }
        finally
        {
            File.Delete(Path.Combine(directory, "SceneObjectPicker.json"));
            Directory.Delete(directory);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
