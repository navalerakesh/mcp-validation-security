using System.Runtime.InteropServices;
using System.Text;

// The runtime requires this global type name for an explicitly selected startup hook.
internal static class StartupHook
{
    private static PosixSignalRegistration? _signal;
    private static int _cancelled;
    private static int _delayed;

    public static void Initialize()
    {
        var marker = Environment.GetEnvironmentVariable("MCPVAL_TEST_CANCELLATION_OUTPUT_MARKER");
        if (marker == null || !Environment.GetCommandLineArgs().Contains("validate", StringComparer.Ordinal))
            return;

        if (Environment.GetEnvironmentVariable("MCPVAL_TEST_SLOW_STARTUP") == "true")
        {
            Thread.Sleep(11000);
            File.WriteAllText(marker + ".startup", "completed");
        }

        _signal = PosixSignalRegistration.Create(PosixSignal.SIGINT, context =>
        {
            context.Cancel = true;
            Volatile.Write(ref _cancelled, 1);
        });
        var block = Environment.GetEnvironmentVariable("MCPVAL_TEST_CANCELLATION_OUTPUT_BLOCK") == "true";
        Console.SetOut(new SlowOutput(Console.Out, marker, block));
    }

    private sealed class SlowOutput(TextWriter inner, string marker, bool block) : TextWriter
    {
        public override Encoding Encoding => inner.Encoding;

        public override void Write(char value)
        {
            if (Volatile.Read(ref _cancelled) != 0 && Interlocked.Exchange(ref _delayed, 1) == 0)
            {
                File.WriteAllText(marker, "started");
                Thread.Sleep(block ? Timeout.Infinite : 3000);
                File.WriteAllText(marker, "completed");
            }
            inner.Write(value);
        }
    }
}
