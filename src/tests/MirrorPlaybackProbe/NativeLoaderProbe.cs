using System.Reflection;
using System.Runtime.Loader;

namespace AaaP2p;

internal static class NativeLoaderProbe
{
    internal static void Verify(string runtime)
    {
        var root = Directory.CreateTempSubdirectory("aaa-native-fixture-").FullName;
        string missing = Directory.CreateDirectory(Path.Combine(root, "missing")).FullName;
        string invalid = Directory.CreateDirectory(Path.Combine(root, "invalid")).FullName;
        string wrongExport = Directory.CreateDirectory(Path.Combine(root, "wrong-export")).FullName;
        File.WriteAllText(Path.Combine(invalid, "datachannel.dll"), "not a PE DLL");
        File.Copy(Path.Combine(Environment.SystemDirectory, "version.dll"), Path.Combine(wrongExport, "datachannel.dll"));

        VerifyContext(missing, "MissingFile");
        VerifyContext(invalid, "Architecture");
        VerifyContext(wrongExport, "Export");
        VerifyContext(runtime, null);

        void VerifyContext(string directory, string? expected)
        {
            var context = new AssemblyLoadContext("Pathless AAA plugin fixture", isCollectible: true);
            using var file = File.OpenRead(Path.Combine(runtime, "AaaMirror.Star.dll"));
            var star = context.LoadFromStream(file);
            var native = star.GetType("AaaP2p.NativeRtc", throwOnError: true)!;
            const BindingFlags method = BindingFlags.Static | BindingFlags.NonPublic;
            if (star.Location.Length != 0) throw new InvalidOperationException("Fixture should have no assembly directory.");
            native.GetMethod("ConfigurePluginDirectory", method)!.Invoke(null, [directory]);
            try
            {
                string result = (string)native.GetMethod("VerifyAvailable", method)!.Invoke(null, null)!;
                if (expected != null || !result.Contains(directory) || !result.Contains("exports=19; win32=0"))
                    throw new InvalidOperationException("Unexpected native verification result: " + result);
                using var peer = (IDisposable)Activator.CreateInstance(star.GetType("AaaP2p.PeerLink", throwOnError: true)!,
                    BindingFlags.NonPublic | BindingFlags.Instance, null, [null, false], null)!;
                Console.WriteLine("PASS pathless custom ALC invokes the native peer API with the explicitly supplied plugin directory");
            }
            catch (TargetInvocationException error) when (expected != null && error.InnerException is { } cause &&
                cause.Message.Contains("Mirror native loader: " + expected, StringComparison.Ordinal))
            {
                Console.WriteLine($"PASS pathless custom ALC reports {expected} without using an ambient DLL");
            }
            finally { context.Unload(); }
        }
    }
}
