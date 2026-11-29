namespace Snoop.Host.SettingsSmoke;

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Xml.Serialization;
using Snoop.Controls;
using Snoop.Data;
using Snoop.Infrastructure;
using Snoop.Localization;
using Snoop.Windows;
using static Snoop.Host.SettingsSmoke.PropertyOriginFilterSmoke;
using static Snoop.Host.SettingsSmoke.WorkbenchDisconnectSmoke;

internal static class WorkbenchHistoryRestartSmoke
{
    internal const string Argument = "--workbench-history-restart-smoke";
    internal const string FixtureArgument = "--workbench-history-restart-fixture";

    private const string OriginalGeneration = "original";
    private const string RestartedGeneration = "restarted";
    private const string OriginalReady = "history-ready";
    private const string InitialContent = "Initial restart fixture content";
    private const string OldEdit = "Original process history sentinel";
    private const string OldRedo = "Original process redo sentinel";
    private const string NewEdit = "Restarted process history sentinel";
    private const int ExitTimeout = 5000;
    private static readonly TimeSpan fixtureTimeout = TimeSpan.FromSeconds(30);

    internal static int Run(string settingsRoot)
    {
        try
        {
            var ready = Path.Combine(settingsRoot, OriginalReady);
            var originalCreationTime = 0L;
            RunOwnedFixture(settingsRoot, OriginalGeneration, original =>
            {
                Await(() => File.Exists(ready) || original.HasExited,
                    "The original target must confirm it holds edit history before the abrupt exit.", fixtureTimeout);
                Require(File.Exists(ready) && !original.HasExited,
                    "The original target must still be running with populated edit history.");
                originalCreationTime = original.StartTime.ToFileTimeUtc();
                original.Kill();
                Require(original.WaitForExit(ExitTimeout), "The original target must exit before the replacement starts.");
            });

            RunOwnedFixture(settingsRoot, RestartedGeneration, restarted =>
            {
                Require(restarted.StartTime.ToFileTimeUtc() != originalCreationTime,
                    "The replacement fixture must be a new process generation.");
                Require(restarted.WaitForExit((int)fixtureTimeout.TotalMilliseconds) && restarted.ExitCode == 0,
                    "The replacement fixture must verify a fresh workbench history and exit successfully.");
            });
            Console.WriteLine("PASS: replacement WPF target starts with empty history and report after the original target exits abruptly.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    internal static int RunFixture(string generation, string settingsRoot)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        try
        {
            Require(generation is OriginalGeneration or RestartedGeneration, "Expected a known fixture generation.");
            var expectedSettings = Path.Combine(settingsRoot, "AppSettings", $"{Snoop.Core.EnvironmentEx.CurrentProcessName}.xml");
            Require(string.Equals(Snoop.Core.Settings.Default.SettingsFile, expectedSettings, StringComparison.OrdinalIgnoreCase),
                "Both target generations must use the same isolated workbench preferences.");

            var button = new Button { Name = "RestartFixtureButton", Content = InitialContent };
            var target = new Window
            {
                Title = "Snoop history restart fixture",
                Width = 280,
                Height = 120,
                ShowActivated = false,
                Content = new StackPanel { Children = { button } }
            };
            target.Show();
            var settingsPath = Path.Combine(settingsRoot, $"{generation}-attachment.xml");
            using (var stream = File.Create(settingsPath))
            {
                new XmlSerializer(typeof(TransientSettingsData)).Serialize(stream, new TransientSettingsData
                {
                    TargetWindowHandle = new WindowInteropHelper(target).Handle.ToInt64(),
                    MultipleAppDomainMode = MultipleAppDomainMode.NeverUse,
                    MultipleDispatcherMode = MultipleDispatcherMode.NeverUse,
                    LanguageTag = "en-US"
                });
            }

            Require(SnoopManager.StartSnoop(settingsPath) == 0, "The managed entry point must open the fixture's workbench.");
            var inspector = app.Windows.OfType<SnoopUI>().Single();
            var properties = (PropertyInspector)inspector.FindName("PropertyInspector");
            var undo = HistoryButton(properties, "UndoPropertyEditButton");
            var redo = HistoryButton(properties, "RedoPropertyEditButton");

            if (generation == OriginalGeneration)
            {
                Edit(inspector, button, OldEdit);
                Edit(inspector, button, OldRedo);
                Invoke(undo);
                Await(() => Equals(button.Content, OldEdit) && CanExecute(undo) && CanExecute(redo),
                    "The original workbench must have undo and redo history.");
                Require(GetWorkbenchReport(inspector).Contains(OldEdit),
                    "The original workbench's edited properties report must contain its live edit.");

                File.WriteAllText(Path.Combine(settingsRoot, OriginalReady), string.Empty);
                Await(() => false, "The parent must stop the original target without closing the workbench.", fixtureTimeout);
            }

            var newRow = SelectContent(inspector, button);
            Require(Equals(newRow.Value, InitialContent) && !newRow.IsValueChangedByUser
                    && !CanExecute(undo) && !CanExecute(redo),
                "The replacement workbench must start with the fixture value, no edited flag, and empty undo and redo history.");
            Require(GetWorkbenchReport(inspector) == InspectorLocalization.Default["PropertyInspector.NoEditedProperties"],
                "The replacement workbench's edit report must start empty.");

            Edit(inspector, button, NewEdit);
            var report = GetWorkbenchReport(inspector);
            Require(report.Contains(NewEdit) && !report.Contains(OldEdit) && !report.Contains(OldRedo),
                "The replacement workbench report must contain only its own edit.");
            Invoke(undo);
            Await(() => Equals(button.Content, InitialContent) && !CanExecute(undo) && CanExecute(redo),
                "The replacement workbench must undo its own edit without replaying an edit from the old process.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            app.Shutdown();
        }
    }

    private static void RunOwnedFixture(string settingsRoot, string generation, Action<Process> verify)
    {
        var executable = typeof(WorkbenchHistoryRestartSmoke).Assembly.Location;
        using var fixture = Process.Start(new ProcessStartInfo(executable, $"{FixtureArgument} {generation} \"{settingsRoot}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        }) ?? throw new InvalidOperationException($"Could not start the {generation} WPF history fixture.");
        var output = fixture.StandardOutput.ReadToEndAsync();
        var errors = fixture.StandardError.ReadToEndAsync();
        try
        {
            verify(fixture);
        }
        finally
        {
            if (!fixture.HasExited)
            {
                fixture.Kill();
                Require(fixture.WaitForExit(ExitTimeout), $"The {generation} WPF history fixture must exit during cleanup.");
            }

            Require(Task.WaitAll(new Task[] { output, errors }, ExitTimeout), "The history fixture must close its output.");
            Console.Write(output.GetAwaiter().GetResult());
            Console.Error.Write(errors.GetAwaiter().GetResult());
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
