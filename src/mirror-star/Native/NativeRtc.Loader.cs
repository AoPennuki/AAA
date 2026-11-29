using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;

namespace AaaP2p;

internal static partial class NativeRtc
{
    private static readonly object LoaderLock = new();
    private static string? runtimeDirectory;
    private static nint loadedModule;
    private static string? loadedReport;

    static NativeRtc() => NativeLibrary.SetDllImportResolver(typeof(NativeRtc).Assembly, ResolveImport);

    internal static void ConfigurePluginDirectory(string directory)
    {
        if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException("Expected an absolute plugin directory.", nameof(directory));
        lock (LoaderLock)
        {
            if (loadedModule != 0) throw new InvalidOperationException("The mirror native module was already loaded.");
            runtimeDirectory = Path.GetFullPath(directory);
        }
    }

    internal static string VerifyAvailable()
    {
        lock (LoaderLock)
        {
            if (loadedReport != null) return loadedReport;
            var assembly = typeof(NativeRtc).Assembly;
            var context = AssemblyLoadContext.GetLoadContext(assembly);
            var directory = runtimeDirectory ?? Path.GetDirectoryName(assembly.Location);
            string? target = string.IsNullOrEmpty(directory) ? null : Path.Combine(directory, "datachannel.dll");
            bool present = target != null && File.Exists(target);
            string report = $"ALC={context?.Name ?? "(unnamed)"}; star={assembly.Location}; runtime={directory}; file={target}; exists={present}; arch={RuntimeInformation.ProcessArchitecture}";
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                throw new NativeRtcLoadException(NativeRtcFailure.Architecture, report);
            if (!present)
                throw new NativeRtcLoadException(NativeRtcFailure.MissingFile, report);
            try
            {
                using var file = File.OpenRead(target!);
                report += $"; SHA256={Convert.ToHexString(SHA256.HashData(file))}";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new NativeRtcLoadException(NativeRtcFailure.Unreadable, report, error);
            }

            // Restrict imports to the installed plugin directory and Windows System32.
            const uint searchDllDirectoryAndSystem32 = 0x00000100 | 0x00000800;
            var module = LoadPluginLibrary(target!, 0, searchDllDirectoryAndSystem32);
            if (module == 0)
            {
                int code = Marshal.GetLastPInvokeError();
                throw new NativeRtcLoadException(code switch
                {
                    126 => NativeRtcFailure.Dependency,
                    127 => NativeRtcFailure.Export,
                    193 or 216 => NativeRtcFailure.Architecture,
                    _ => NativeRtcFailure.Loader
                }, report, win32: code);
            }

            try
            {
                int count = 0;
                foreach (var method in typeof(NativeRtc).GetMethods(BindingFlags.Static | BindingFlags.NonPublic))
                {
                    if (method.GetCustomAttribute<DllImportAttribute>() is not { Value: Library } import) continue;
                    if (!NativeLibrary.TryGetExport(module, import.EntryPoint ?? method.Name, out _))
                        throw new NativeRtcLoadException(NativeRtcFailure.Export, report + $"; export={import.EntryPoint ?? method.Name}", win32: 127);
                    count++;
                }
                loadedReport = report + $"; exports={count}; win32=0";
                loadedModule = module;
                return loadedReport;
            }
            catch
            {
                NativeLibrary.Free(module);
                throw;
            }
        }
    }

    private static nint ResolveImport(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (name != Library) return 0;
        VerifyAvailable();
        return loadedModule;
    }

    [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint LoadPluginLibrary(string path, nint file, uint flags);
}

internal enum NativeRtcFailure { MissingFile, Unreadable, Architecture, Dependency, Export, Loader }

internal sealed class NativeRtcLoadException(NativeRtcFailure failure, string report, Exception? inner = null, int win32 = 0)
    : IOException($"Mirror native loader: {failure}; Win32={win32}; {report}", inner)
{
    internal NativeRtcFailure Failure { get; } = failure;
    internal int Win32 { get; } = win32;
}
