param([Parameter(Mandatory)][string]$LaunchFile, [switch]$IgnoreInheritedCtrlC)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# The shipping supervisor cancels by terminating its job. That is not cooperative
# Ctrl+C. This fixture isolates a real console so the test never signals its runner.
Add-Type -TypeDefinition @'
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

public static class AssessmentConsoleFixture
{
    private delegate bool ControlHandler(uint control);
    private static readonly ControlHandler IgnoreForFixture = _ => true;
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool FreeConsole();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AllocConsole();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetConsoleCtrlHandler(ControlHandler handler, bool add);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GenerateConsoleCtrlEvent(uint control, uint group);

    public static int Run(string executable, string[] arguments, string workingDirectory, string cancelFile, string outputFile, bool ignoreInheritedCtrlC)
    {
        FreeConsole();
        if (!AllocConsole())
            throw new InvalidOperationException("Cannot isolate the native cancellation console.");
        try
        {
            if (ignoreInheritedCtrlC && !SetConsoleCtrlHandler(null, true))
                throw new InvalidOperationException("Cannot establish the inherited ignore-Ctrl+C test condition.");
            // A non-null handler does not clear the ignore-Ctrl+C attribute inherited from a shell.
            if (!SetConsoleCtrlHandler(null, false) || !SetConsoleCtrlHandler(IgnoreForFixture, true))
                throw new InvalidOperationException("Cannot enable native Ctrl+C processing for the owned CLI.");
            var start = new ProcessStartInfo(executable) {
                UseShellExecute = false, CreateNoWindow = false, WorkingDirectory = workingDirectory,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using (var process = Process.Start(start))
            {
                if (process == null) throw new InvalidOperationException("CLI did not start.");
                try
                {
                    process.StandardInput.Close();
                    var stdout = process.StandardOutput.ReadToEndAsync();
                    var stderr = process.StandardError.ReadToEndAsync();
                    var elapsed = Stopwatch.StartNew();
                    var cancelled = false;
                    while (!process.WaitForExit(20))
                    {
                        if (!cancelled && File.Exists(cancelFile))
                        {
                            if (!GenerateConsoleCtrlEvent(0, 0))
                                throw new InvalidOperationException("Native Ctrl+C delivery failed.");
                            cancelled = true;
                        }
                        if (elapsed.Elapsed > TimeSpan.FromSeconds(40))
                            throw new TimeoutException("CLI failed to drain after native Ctrl+C.");
                    }
                    File.WriteAllText(outputFile, stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult());
                    if (!cancelled) throw new InvalidOperationException("CLI exited without native Ctrl+C delivery.");
                    return process.ExitCode;
                }
                finally
                {
                    if (!process.HasExited)
                    {
                        // Test failure containment only; never reported as cooperative cancellation.
                        process.Kill(true);
                        if (!process.WaitForExit(10000))
                            throw new TimeoutException("Failed to contain the fixture process tree.");
                    }
                }
            }
        }
        finally { FreeConsole(); GC.KeepAlive(IgnoreForFixture); }
    }
}
'@
$launch = Get-Content -LiteralPath $LaunchFile -Raw | ConvertFrom-Json
exit [AssessmentConsoleFixture]::Run($launch.executable, [string[]]$launch.arguments,
    $launch.workingDirectory, $launch.cancelFile, $launch.outputFile, [bool]$IgnoreInheritedCtrlC)
