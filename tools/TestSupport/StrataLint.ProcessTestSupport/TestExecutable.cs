using System.Text;
using StrataLint.Runtime;

namespace StrataLint.TestSupport;

internal static class TestExecutable
{
    internal static string ScribeContentChecks(string repository)
    {
        if (Environment.GetEnvironmentVariable("TRURETURING_TEST_SCRIBE_CONTENT_CHECKS") is { Length: > 0 } fixtureProgram)
        {
            return fixtureProgram;
        }

        var resolved = TestProcessRunner.Run("mise",
            ["--quiet", "-C", "Meta/scribe-content-checks", "exec", "http:scribe-content-checks", "--",
             "/usr/bin/which", "scribe-content-checks"], repository, BoundedProcessRunner.HangDetectionBudget, 16384);
        if (resolved.ExitCode != 0)
        {
            throw new InvalidOperationException(Encoding.UTF8.GetString(resolved.StandardError));
        }

        return Encoding.UTF8.GetString(resolved.StandardOutput).TrimEnd('\r', '\n');
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    internal static void WriteExecutable(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
