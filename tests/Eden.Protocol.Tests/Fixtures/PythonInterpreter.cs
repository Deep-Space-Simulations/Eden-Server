using System.ComponentModel;
using System.Diagnostics;

namespace Eden.Protocol.Tests.Fixtures;

internal static class PythonInterpreter
{
    private static readonly Lazy<Task<string>> s_executable = new(() =>
        CheckAsync(Environment.GetEnvironmentVariable("EDEN_TEST_PYTHON") is { Length: > 0 } path ? path : "python")
    );

    internal static async Task<ProcessStartInfo> StartInfoAsync() => StartInfo(await s_executable.Value);

    private static ProcessStartInfo StartInfo(string executable) =>
        new(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

    private static InvalidOperationException Failure(string executable, string reason, Exception? inner = null) =>
        new(
            $"Python check failed for '{executable}': {reason}. "
                + "Install 64-bit Python 3.11 or later and restart your terminal, or set EDEN_TEST_PYTHON to the interpreter path. "
                + "On Windows, check that a WindowsApps alias is not taking precedence on PATH.",
            inner
        );

    internal static async Task<string> CheckAsync(string executable)
    {
        var start = StartInfo(executable);
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("import sys, struct; print('%d.%d' % sys.version_info[:2], struct.calcsize('P') * 8)");
        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Win32Exception error)
        {
            throw Failure(executable, error.Message, error);
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            await Task.WhenAll(output, error);
            Validate(executable, process.ExitCode, (await output).Trim());
            return executable;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
            throw Failure(executable, "interpreter probe timed out");
        }
    }

    internal static void Validate(string executable, int exitCode, string output)
    {
        if (exitCode != 0)
        {
            throw Failure(executable, $"interpreter probe exited with code {exitCode}");
        }
        if (output.Split(' ') is not [var version, var bits] || !Version.TryParse(version, out var actual))
        {
            throw Failure(executable, "unexpected response to the version check");
        }
        if (actual < new Version(3, 11) || bits != "64")
        {
            throw Failure(executable, $"found Python {actual} ({bits}-bit)");
        }
    }
}
