namespace Snoop.Host.SettingsSmoke;

using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using Snoop;
using Snoop.Data;
using Snoop.Next.Localization;
using static Snoop.Host.SettingsSmoke.PropertyOriginFilterSmoke;

internal static partial class PackagedLauncherSmoke
{
    internal const string Argument = "--launcher-packaged-smoke";

    internal static int Run(string fixtureFramework)
    {
        if (fixtureFramework is not ("net462" or "net10.0-windows"))
        {
            Console.Error.WriteLine("Choose the repo-owned net462 or net10.0-windows WPF fixture.");
            return 1;
        }

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var localization = LocalizationManager.Default;
        var originalLanguage = localization.LanguageTag;
        var originalLanguagePreference = Settings.Default.LanguageTag;
        var chooser = new AppChooser();
        try
        {
            OwnedProcessWriteDenial.RemoveTestDebugPrivilege();
            Settings.Default.LanguageTag = "zh-CN";
            localization.SetLanguage("zh-CN");
            Settings.Default.GlobalHotKey = null;
            chooser.Show();
            VerifyNativeAccessDenied(chooser, fixtureFramework);
            var targetTitle = $"Snoop native launcher fixture {Guid.NewGuid():N}";
            using var target = StartNativeFixture(fixtureFramework, targetTitle);
            try
            {
                Await(() =>
                {
                    target.Refresh();
                    return !target.HasExited && target.MainWindowHandle != IntPtr.Zero
                           && target.MainWindowTitle == targetTitle;
                }, "The separate native launcher fixture must open its WPF window.", TimeSpan.FromSeconds(12));

                var other = new AppChooser { ShowActivated = false };
                try
                {
                    PrepareOtherLauncher(other, target, targetTitle);
                    var inspectorHandle = VerifyNativeAttachment(chooser, target, targetTitle);
                    VerifyNativeDisconnect(chooser, other, target, targetTitle, inspectorHandle);
                }
                finally
                {
                    other.Close();
                }
            }
            finally
            {
                StopNativeFixture(target);
            }

            Console.WriteLine($"PASS: the portable Launcher attaches and disconnects through the native helper on {fixtureFramework}.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
        finally
        {
            chooser.Close();
            Settings.Default.LanguageTag = originalLanguagePreference;
            localization.SetLanguage(originalLanguage);
            app.Shutdown();
        }
    }

    private static Process StartNativeFixture(string fixtureFramework, string windowTitle)
    {
        var executable = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fixtures", fixtureFramework,
            "Snoop.Host.SettingsSmoke.Fixture.exe");
        return Process.Start(new ProcessStartInfo(executable, $"\"{windowTitle}\" --focus-save")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("Could not start the native launcher WPF fixture.");
    }

    private static void StopNativeFixture(Process target)
    {
        if (!target.HasExited && (!target.CloseMainWindow() || !target.WaitForExit(2000)))
        {
            target.Kill();
            target.WaitForExit(2000);
        }
    }
}
