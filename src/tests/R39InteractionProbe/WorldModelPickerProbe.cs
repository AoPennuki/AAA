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
            Check(SceneObjectPickerPreferences.WorldKind == SceneObjectKind.Furniture, "Initial picker type");
            SceneObjectPickerPreferences.Remember(SceneObjectKind.Model);
            SceneObjectPickerPreferences.Initialize(directory, log);
            Check(SceneObjectPickerPreferences.WorldKind == SceneObjectKind.Model, "World models remain selected after reopen");
            SceneObjectPickerPreferences.Remember(SceneObjectKind.Furniture);
            SceneObjectPickerPreferences.Initialize(directory, log);
            Check(SceneObjectPickerPreferences.WorldKind == SceneObjectKind.Furniture, "Furniture remains selected after reopen");
            Console.WriteLine("PASS the picker remembers world model and furniture categories across sessions");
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
