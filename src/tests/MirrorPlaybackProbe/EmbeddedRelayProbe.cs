using System.Diagnostics;
using TimelineRecorder.Mirror;

internal static class EmbeddedRelayProbe
{
    internal static void VerifyTlsRejection(Uri expected)
    {
        using var stream = typeof(AaaMirrorRuntime).Assembly.GetManifestResourceStream("AAA.MirrorRelayEndpoint")
            ?? throw new InvalidOperationException("Missing embedded QA relay.");
        using var reader = new StreamReader(stream);
        if (!expected.IsLoopback || expected.Scheme != "wss" || reader.ReadToEnd() != expected.AbsoluteUri)
            throw new InvalidOperationException("The embedded QA relay does not match the isolated WSS fixture.");
        Console.WriteLine("PASS the built plugin embeds the expected QA WSS origin");

        Environment.SetEnvironmentVariable("AAA_MIRROR_LOOPBACK_TEST", "ws://127.0.0.1:1");
        using var editor = new TestGame().CreateEditor();
        var runtime = new AaaMirrorRuntime(editor, TestGame.CreateLog());
        try
        {
            runtime.Create();
            var watch = Stopwatch.StartNew();
            do
            {
                runtime.Advance("qa.remote-link.lvb", _ => false);
                if (runtime.Snapshot.HasRoom)
                    throw new InvalidOperationException("The client accepted the untrusted WSS certificate.");
                if (runtime.Snapshot.Status.Contains("TLS", StringComparison.Ordinal))
                {
                    Console.WriteLine("PASS room creation rejects the untrusted certificate through the embedded WSS endpoint");
                    return;
                }
                Thread.Sleep(20);
            }
            while (watch.Elapsed < TimeSpan.FromSeconds(15));
            throw new InvalidOperationException("Expected the embedded relay's TLS error. State: " + runtime.Snapshot.Status);
        }
        finally { runtime.ShutdownOnFramework(); }
    }
}
