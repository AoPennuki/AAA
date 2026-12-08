using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;

internal static class NativeQaLauncher
{
    private const string HttpOrigin = "http://127.0.0.1:5078";
    private const string WebSocketOrigin = "ws://127.0.0.1:5078/";
    private const string ClientHash = "52042B60631CF2C48851B3AAEE36E9EC4FEDD6D7F2C68F0E9A8C3BEFB0AF9F98";

    internal static async Task<int> RunAsync(string[] args)
    {
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, action) => { action.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += cancel;
        Process? relay = null;
        try
        {
            var (relayOnly, studio, launcher) = ReadOptions(args);
            if (!relayOnly) (studio, launcher) = GetAuthorizedLauncher(studio, launcher);

            using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2) };
            if (!await IsHealthy(client, stop.Token))
            {
                var start = new ProcessStartInfo("dotnet")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = AppContext.BaseDirectory
                };
                start.ArgumentList.Add(typeof(NativeQaLauncher).Assembly.Location);
                start.ArgumentList.Add("--urls");
                start.ArgumentList.Add(HttpOrigin);
                relay = Process.Start(start) ?? throw new InvalidOperationException("Could not start the AAA relay.");
                using var ready = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                ready.CancelAfter(TimeSpan.FromSeconds(12));
                while (!await IsHealthy(client, ready.Token))
                {
                    if (relay.HasExited) throw new InvalidOperationException("The AAA relay exited. Check port 5078.");
                    await Task.Delay(250, ready.Token);
                }
            }

            Console.WriteLine("AAA local relay ready on 127.0.0.1:5078.");
            if (relayOnly)
            {
                Console.WriteLine("Keep this window open for both clients. Press Enter when testing is finished.");
                await Task.Run(Console.ReadLine).WaitAsync(stop.Token);
            }
            else
            {
                Environment.SetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST", WebSocketOrigin);
                using Process process = Process.Start(new ProcessStartInfo(launcher!)
                {
                    UseShellExecute = true,
                    WorkingDirectory = studio!
                }) ?? throw new InvalidOperationException("The authorized client launcher could not start.");
                await process.WaitForExitAsync(stop.Token);
                return process.ExitCode;
            }
            return 0;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 0; }
        catch (Exception error)
        {
            Console.Error.WriteLine(error is OperationCanceledException ? "The AAA relay health check timed out." : error.Message);
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
            using (relay)
            {
                if (relay is { HasExited: false })
                {
                    try { relay.Kill(); }
                    catch (InvalidOperationException) when (relay.HasExited) { }
                }
            }
        }
    }

    private static async Task<bool> IsHealthy(HttpClient client, CancellationToken cancellation)
    {
        try { return (await client.GetStringAsync(HttpOrigin + "/healthz", cancellation)).Trim() == "AAA R39 v3"; }
        catch (HttpRequestException) { return false; }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return false; }
    }

    private static (bool RelayOnly, string? Studio, string? Launcher) ReadOptions(string[] args)
    {
        if (args is ["-RelayOnly"]) return (true, null, null);
        if (args is ["-StudioRoot", var studio, "-ClientLauncher", var launcher]) return (false, studio, launcher);
        if (args.Length == 0) return (false, null, Environment.GetEnvironmentVariable("AAA_NATIVE_QA_CLIENT_LAUNCHER"));
        throw new ArgumentException("Use -RelayOnly or -StudioRoot <research-cn758> -ClientLauncher <authorized launcher>.");
    }

    private static (string Studio, string Launcher) GetAuthorizedLauncher(string? studio, string? launcher)
    {
        if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("The test client launcher requires Windows.");
        for (var parent = new DirectoryInfo(AppContext.BaseDirectory); studio == null && parent != null; parent = parent.Parent)
        {
            string candidate = Path.Combine(parent.FullName, "research-cn758");
            if (File.Exists(Path.Combine(candidate, "phase2/client/game/ffxiv_dx11.exe"))) studio = candidate;
        }
        studio ??= ReadPath("Path to the authorized research-cn758 Studio:");
        studio = Path.GetFullPath(studio);
        var image = Path.Combine(studio, "phase2/client/game/ffxiv_dx11.exe");
        if (!File.Exists(image)) throw new InvalidOperationException("The independent CN 7.58 game image is missing.");
        using (var stream = File.OpenRead(image))
            if (Convert.ToHexString(SHA256.HashData(stream)) != ClientHash)
                throw new InvalidOperationException("The CN 7.58 test game image does not match the expected hash.");

        var network = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(adapter =>
            adapter.OperationalStatus == OperationalStatus.Up && adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
            adapter.GetIPProperties().UnicastAddresses.Any(address => !IPAddress.IsLoopback(address.Address)));
        if (network != null)
            throw new InvalidOperationException($"Interface '{network.Name}' still has a non-loopback address. Native test admission refused.");

        launcher ??= ReadPath("Path to the authorized launcher that loads the CN 7.58 test client and AAA:");
        launcher = Path.GetFullPath(launcher);
        if (!File.Exists(launcher)) throw new InvalidOperationException("The authorized client launcher is missing.");
        return (studio, launcher);
    }

    private static string ReadPath(string prompt)
    {
        Console.WriteLine(prompt);
        return Console.ReadLine() is { Length: > 0 } input
            ? input.Trim().Trim('"') : throw new InvalidOperationException("A path is required.");
    }
}
