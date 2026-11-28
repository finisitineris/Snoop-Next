namespace Snoop.Host.SettingsSmoke;

using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Snoop.Infrastructure;
using static Snoop.Host.SettingsSmoke.PropertyOriginFilterSmoke;

internal static class LauncherHelperInstanceSmoke
{
    internal const string Argument = "--helper-instance-smoke";
    internal const string RejectionOnlyArgument = "--rejection-only";

    private const int IdentityRejectionExitCode = 2;
    private const string RejectionMessage = "The target process instance could not be verified.";
    private const string MissingAssemblyMessage = "Could not find assembly";

    internal static int Run(string helperPath, string settingsRoot, bool rejectionOnly)
    {
        try
        {
            Verify(helperPath, settingsRoot, rejectionOnly);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static void Verify(string helperPath, string settingsRoot, bool rejectionOnly)
    {
        Require(Path.IsPathRooted(helperPath) && File.Exists(helperPath)
                && string.Equals(Path.GetFileName(helperPath), "Snoop.InjectorLauncher.x64.exe", StringComparison.OrdinalIgnoreCase),
            "An absolute path to the built x64 helper is required.");

        var missingAssembly = Path.Combine(settingsRoot, $"{Guid.NewGuid():N}-missing.dll");
        var settingsFile = Path.Combine(settingsRoot, "helper-instance-smoke.xml");
        File.WriteAllText(settingsFile, "<TransientSettingsData />");

        using var fixture = Process.Start(new ProcessStartInfo(typeof(LauncherHelperInstanceSmoke).Assembly.Location,
            LauncherSearchSmoke.FixtureArgument)
        {
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Could not start the owned WPF process for the helper instance smoke.");

        try
        {
            var windowHandle = IntPtr.Zero;
            Await(() =>
            {
                fixture.Refresh();
                if (fixture.HasExited)
                {
                    return false;
                }

                windowHandle = fixture.MainWindowHandle;
                return NativeMethods.GetWindowThreadProcessId(windowHandle, out var owner) != 0 && owner == fixture.Id;
            }, "The owned WPF fixture must open its target window.", TimeSpan.FromSeconds(20));
            Require(NativeMethods.GetArchitecture(fixture) == "x64", "The test fixture must match the x64 helper architecture.");

            var creationTime = fixture.StartTime.ToFileTimeUtc();
            VerifyRequest("stale creation time", windowHandle, creationTime - 1, IdentityRejectionExitCode, RejectionMessage);
            VerifyRequest("explicit zero creation time", windowHandle, 0, IdentityRejectionExitCode, RejectionMessage);
            VerifyRequest("missing window handle", IntPtr.Zero, creationTime, IdentityRejectionExitCode, RejectionMessage);
            Console.WriteLine("PASS: standalone helper rejects a stale or zero creation time and an invalid HWND before profile logging.");

            if (!rejectionOnly)
            {
                VerifyRequest("matching creation time", windowHandle, creationTime, 1, MissingAssemblyMessage);
                VerifyRequest("legacy PID-only target", IntPtr.Zero, null, 1, MissingAssemblyMessage);
                Console.WriteLine("PASS: standalone helper accepts the current identity and legacy PID-only requests through the missing-assembly check.");
            }

            Require(!fixture.HasExited, "The owned fixture must remain alive after all guarded helper requests.");
        }
        finally
        {
            if (!fixture.HasExited && (!fixture.CloseMainWindow() || !fixture.WaitForExit(2000)) && !fixture.HasExited)
            {
                fixture.Kill();
                fixture.WaitForExit(2000);
            }
        }

        void VerifyRequest(string scenario, IntPtr windowHandle, long? creationTime, int expectedExitCode, string expectedMessage)
        {
            // A deliberately absent absolute payload makes it impossible to attach to the fixture in this test.
            Require(!File.Exists(missingAssembly), "The test payload path must remain absent.");
            var arguments = FormattableString.Invariant(
                $"--targetPID {fixture.Id} --targetHwnd {windowHandle.ToInt32()} --assembly \"{missingAssembly}\" --className UnusedFixture --methodName UnusedMethod --settingsFile \"{settingsFile}\"");
            if (creationTime is { } expectedTime)
            {
                arguments += FormattableString.Invariant($" --targetCreationTime {expectedTime}");
            }

            using var helper = Process.Start(new ProcessStartInfo(helperPath, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }) ?? throw new InvalidOperationException($"Could not start the standalone helper for {scenario}.");
            var stdout = helper.StandardOutput.ReadToEndAsync();
            var stderr = helper.StandardError.ReadToEndAsync();
            if (!helper.WaitForExit(15000))
            {
                if (!helper.HasExited)
                {
                    helper.Kill();
                    helper.WaitForExit(2000);
                }

                throw new InvalidOperationException($"The standalone helper timed out for {scenario}.");
            }

            Require(Task.WaitAll(new Task[] { stdout, stderr }, 2000), $"The helper did not close its output for {scenario}.");
            var output = stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();
            Require(helper.ExitCode == expectedExitCode && output.IndexOf(expectedMessage, StringComparison.Ordinal) >= 0,
                $"Unexpected response for {scenario}. Expected exit {expectedExitCode} and '{expectedMessage}', received exit {helper.ExitCode}.{Environment.NewLine}{output}");
            if (expectedExitCode == IdentityRejectionExitCode)
            {
                Require(output.IndexOf("Starting the injection process", StringComparison.Ordinal) < 0
                        && output.IndexOf(MissingAssemblyMessage, StringComparison.Ordinal) < 0,
                    $"The guard must reject {scenario} before the helper enters its ordinary launch path.");
            }
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
