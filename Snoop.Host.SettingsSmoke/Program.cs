namespace Snoop.Host.SettingsSmoke;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Snoop;
using Snoop.Data;
using Snoop.Localization;
using Snoop.Next.Localization;
using Snoop.Windows;

/// <summary>
/// Tests host preferences and WPF UI on .NET Framework 4.x. Packaged modes also exercise
/// attachment to separate, repository-owned WPF targets.
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length is 1 or 2 && args[0] == LauncherSearchSmoke.FixtureArgument)
        {
            return LauncherSearchSmoke.RunFixture(args.Length == 2 ? args[1] : null);
        }

        if (LauncherAttachFailureSmoke.IsTestHelper())
        {
            return LauncherAttachFailureSmoke.RunHelper(args);
        }

        if (args.Length == 3 && args[0] == WorkbenchHistoryRestartSmoke.FixtureArgument)
        {
            // The two fixture generations inherit the same settings root from the parent smoke.
            return WorkbenchHistoryRestartSmoke.RunFixture(args[1], args[2]);
        }

        const string settingsRootVariable = Snoop.Core.SettingsHelper.SNOOP_SETTINGS_PATH_ENV_VAR;
        var path = Path.Combine(Path.GetTempPath(), "SnoopHostSettings-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(path, "SnoopSettings.xml");
        var originalSettingsRoot = Environment.GetEnvironmentVariable(settingsRootVariable);
        try
        {
            // Seed both settings lookups before touching the settings singletons.
            var appSettings = Directory.CreateDirectory(Path.Combine(path, "AppSettings"));
            var inspectorFile = Path.Combine(appSettings.FullName, $"{Snoop.Core.EnvironmentEx.CurrentProcessName}.xml");
            File.WriteAllText(file, "<Settings />");
            File.WriteAllText(inspectorFile, "<Settings />");
            Environment.SetEnvironmentVariable(settingsRootVariable, path);
            if (args.Length > 0 && args[0] == LauncherHelperInstanceSmoke.Argument)
            {
                if (args.Length != 2 && (args.Length != 3 || args[2] != LauncherHelperInstanceSmoke.RejectionOnlyArgument))
                {
                    Console.Error.WriteLine("Specify --helper-instance-smoke <absolute-x64-helper-path> [--rejection-only].");
                    return 1;
                }

                return LauncherHelperInstanceSmoke.Run(args[1], path, rejectionOnly: args.Length == 3);
            }

            if (args.Length == 1 && args[0] == "--launcher-search-smoke")
            {
                return RunLauncherSearchSmoke();
            }

            if (args.Length == 1 && args[0] == "--launcher-appearance-smoke")
            {
                return RunLauncherAppearanceSmoke();
            }

            if (args.Length == 1 && args[0] == McpDashboardSmoke.Argument)
            {
                return McpDashboardSmoke.Run();
            }

            if (args.Length == 2 && args[0] == McpDashboardSmoke.UiaDashboardArgument)
            {
                return McpDashboardSmoke.RunUiaDashboard(args[1]);
            }

            if (args.Length is 1 or 2
                && args[0] is McpDashboardSmoke.ProbeAttachArgument or McpDashboardSmoke.InspectionProbeAttachArgument
                    or McpDashboardSmoke.LegacyProbeAttachArgument or McpDashboardSmoke.ScrollActionArgument)
            {
                return McpDashboardSmoke.RunProbeAttach(args.Length == 2 ? args[1] : "net10.0-windows", args[0]);
            }

            if (args.Length is 1 or 2 && args[0] == PackagedLauncherSmoke.Argument)
            {
                return PackagedLauncherSmoke.Run(args.Length == 2 ? args[1] : "net10.0-windows");
            }

            if (args.Length == 2 && args[0] == PackagedUiaLauncherSmoke.Argument)
            {
                return PackagedUiaLauncherSmoke.Run(args[1]);
            }

            if (args.Length == 1 && args[0] == WorkbenchInitialSelectionSmoke.Argument)
            {
                return WorkbenchInitialSelectionSmoke.Run();
            }

            if (args.Length == 1 && args[0] == WorkbenchDisconnectSmoke.Argument)
            {
                return WorkbenchDisconnectSmoke.Run();
            }

            if (args.Length == 1 && args[0] == WorkbenchHistoryRestartSmoke.Argument)
            {
                return WorkbenchHistoryRestartSmoke.Run(path);
            }

            if (args.Length == 2 && args[0] == WorkbenchReturnToPickerSmoke.FixtureArgument)
            {
                return WorkbenchReturnToPickerSmoke.RunFixture(args[1]);
            }

            if (args.Length == 1 && args[0] == LauncherAttachFailureSmoke.ProbeArgument)
            {
                return LauncherAttachFailureSmoke.RunProbe();
            }

            if (args.Length == 1 && args[0] == LauncherAttachFailureSmoke.SmokeArgument)
            {
                try
                {
                    LauncherAttachFailureSmoke.Verify(path);
                    return 0;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(ex);
                    return 1;
                }
            }

            return RunSmoke(file, inspectorFile);
        }
        finally
        {
            Environment.SetEnvironmentVariable(settingsRootVariable, originalSettingsRoot);
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, true);
                }
            }
            catch (IOException)
            {
                // Test process still exits; temporary files are non-sensitive.
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunLauncherSearchSmoke()
    {
        var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
        var chooser = new AppChooser();
        try
        {
            chooser.ApplyTemplate();
            LauncherSearchSmoke.Verify(chooser, (System.Windows.Controls.ComboBox)chooser.FindName("windowsComboBox"));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            chooser.Close();
            app.Shutdown();
        }
    }

    private static int RunLauncherAppearanceSmoke()
    {
        var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
        try
        {
            LauncherAppearanceSmoke.Verify(inspector: null);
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

    // Keep the JIT from initializing the settings singletons before Main sets the temporary root.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunSmoke(string file, string inspectorFile)
    {
        var originalCulture = Thread.CurrentThread.CurrentUICulture;
        try
        {
            Require(Settings.Default.SettingsFile == file, "host settings did not use the temporary settings root");
            Require(Snoop.Core.Settings.Default.SettingsFile == inspectorFile,
                "inspector settings did not use the temporary settings root");

            AppDomainLanguageSmoke.Verify(Path.GetDirectoryName(file)!);
            LauncherAttachFailureSmoke.Verify(Path.GetDirectoryName(file)!);

            var settings = new Settings { SettingsFile = file };
            Require(settings.LanguageTag == "zh-CN", "default language must be zh-CN");

            settings.LanguageTag = "en-US";
            settings.Save();
            var serialized = File.ReadAllText(file);
            Require(serialized.Contains("<LanguageTag>en-US</LanguageTag>"), "XML did not persist language");

            var loaded = new Settings { SettingsFile = file };
            loaded.Reload();
            Require(loaded.LanguageTag == "en-US", "reload did not restore en-US");

            loaded.LanguageTag = "system";
            loaded.Save();
            var systemLoaded = new Settings { SettingsFile = file };
            systemLoaded.Reload();
            Require(systemLoaded.LanguageTag == "system", "system preference did not persist or reload");

            loaded.LanguageTag = "invalid-value";
            Require(loaded.LanguageTag == "zh-CN", "invalid value did not normalize");
            loaded.Reset();
            Require(loaded.LanguageTag == "zh-CN", "reset did not restore default");

            // Simulate a legacy SnoopSettings.xml with no language field at all.
            var legacy = serialized.Replace("<LanguageTag>en-US</LanguageTag>", string.Empty);
            Require(legacy != serialized, "cannot construct legacy XML fixture");
            File.WriteAllText(file, legacy);
            var legacyLoaded = new Settings { SettingsFile = file };
            legacyLoaded.Reload();
            Require(legacyLoaded.LanguageTag == "zh-CN", "old XML without language did not load");

            File.WriteAllText(file, serialized.Replace(
                "<LanguageTag>en-US</LanguageTag>", "<LanguageTag>broken-value</LanguageTag>"));
            var invalidLoaded = new Settings { SettingsFile = file };
            invalidLoaded.Reload();
            Require(invalidLoaded.LanguageTag == "zh-CN", "invalid persisted XML value was not normalized");

            Require(Thread.CurrentThread.CurrentUICulture.Equals(originalCulture),
                "settings preference modified the thread UI culture");

            var committedHostLanguage = Settings.Default.LanguageTag;
            var committedManagerLanguage = LocalizationManager.Default.LanguageTag;
            var originalHostCulture = Thread.CurrentThread.CurrentUICulture;
            try
            {
                var factory = typeof(ProcessInfo).GetMethod(
                    "CreateTransientSettingsData", BindingFlags.NonPublic | BindingFlags.Static);
                if (factory == null)
                {
                    throw new InvalidOperationException("ProcessInfo transient settings factory was not found");
                }

                Settings.Default.LanguageTag = "en-US";
                LocalizationManager.Default.SetLanguage("en-US");
                var hostPayload = factory.Invoke(null, new object[] { SnoopStartTarget.SnoopUI, IntPtr.Zero })
                    as TransientSettingsData
                    ?? throw new InvalidOperationException("ProcessInfo did not create transient settings data");
                Require(hostPayload.LanguageTag == "en-US",
                    "ProcessInfo did not copy the committed host LanguageTag into the injector payload");
                Require(hostPayload.LauncherReturnToken == Guid.Empty && hostPayload.LauncherProcessId == 0,
                    "The common payload must leave picker return unset for attachment without a chooser.");

                // The CLI does not run App.OnStartup to initialize the live manager.
                LocalizationManager.Default.SetLanguage("zh-CN");
                Settings.Default.LanguageTag = "system";
                var systemCases = new[]
                {
                    new { Culture = "de-DE", ExpectedTag = "en-US" },
                    new { Culture = "zh-TW", ExpectedTag = "zh-CN" }
                };
                foreach (var systemCase in systemCases)
                {
                    var culture = systemCase.Culture;
                    Thread.CurrentThread.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
                    var systemPayload = factory.Invoke(null, new object[] { SnoopStartTarget.SnoopUI, IntPtr.Zero })
                        as TransientSettingsData
                        ?? throw new InvalidOperationException("ProcessInfo did not create system-language payload");
                    Require(systemPayload.LanguageTag == systemCase.ExpectedTag,
                        "ProcessInfo did not resolve the supported system language for " + culture);
                    Require(Thread.CurrentThread.CurrentUICulture.Name == culture,
                        "resolving system language modified the host thread CurrentUICulture");
                }
            }
            finally
            {
                Thread.CurrentThread.CurrentUICulture = originalHostCulture;
                Settings.Default.LanguageTag = committedHostLanguage;
                LocalizationManager.Default.SetLanguage(committedManagerLanguage);
            }

            // The host transports its committed language choice through the
            // existing transient XML channel used by the injector.
            var transient = new TransientSettingsData { LanguageTag = "en-US" };
            var transientPath = transient.WriteToFile();
            try
            {
                var transientXml = File.ReadAllText(transientPath);
                Require(transientXml.Contains("<LanguageTag>en-US</LanguageTag>"),
                    "transient settings XML did not include LanguageTag");

                var transientSerializer = new System.Xml.Serialization.XmlSerializer(typeof(TransientSettingsData));
                using (var stream = File.OpenRead(transientPath))
                {
                    var loadedTransient = transientSerializer.Deserialize(stream) as TransientSettingsData
                        ?? throw new InvalidOperationException("Transient settings could not be deserialized");
                    Require(loadedTransient.LanguageTag == "en-US", "transient language preference did not round-trip");
                }

                const string legacyTransientXml = "<TransientSettingsData><TargetWindowHandle>0</TargetWindowHandle></TransientSettingsData>";
                using (var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(legacyTransientXml)))
                {
                    var legacyTransient = transientSerializer.Deserialize(stream) as TransientSettingsData
                        ?? throw new InvalidOperationException("Legacy transient settings could not be deserialized");
                    Require(legacyTransient.LanguageTag == "system", "legacy transient XML did not default to system");
                    Require(legacyTransient.LauncherReturnToken == Guid.Empty && legacyTransient.LauncherProcessId == 0,
                        "Legacy transient XML must not select a launcher return endpoint.");
                }
            }
            finally
            {
                File.Delete(transientPath);
            }

            // Exercise the actual host settings view against a temporary
            // settings file. No real user profile settings are read or changed.
            var persistedSettingsPath = Settings.Default.SettingsFile;
            var persistedLanguage = Settings.Default.LanguageTag;
            var originalManagerLanguage = LocalizationManager.Default.LanguageTag;
            Settings.Default.SettingsFile = file;
            try
            {
                Settings.Default.LanguageTag = "zh-CN";
                Settings.Default.Save();
                LocalizationManager.Default.SetLanguage("zh-CN");

                // Exercise Snoop.Core's actual inspector XAML in this isolated
                // process. No other WPF application is attached or injected.
                var inspectorCulture = Thread.CurrentThread.CurrentUICulture;
                var inspectorSettingsPath = new TransientSettingsData { LanguageTag = "zh-CN" }.WriteToFile();
                try
                {
                    var loadedInspectorSettings = TransientSettingsData.LoadCurrent(inspectorSettingsPath);
                    InspectorLocalization.Default.InitializeFrom(loadedInspectorSettings);

                    var coreAssembly = typeof(SnoopUI).Assembly;
                    var resourceNames = coreAssembly.GetManifestResourceNames();
                    Require(Array.IndexOf(resourceNames, "Snoop.Localization.InspectorStrings.resources") >= 0,
                        "inspector strings were not embedded into Snoop.Core");
                    Require(!File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "zh-CN", "Snoop.Core.resources.dll")),
                        "inspector localization unexpectedly emitted a satellite assembly");

                    var resourceManager = new System.Resources.ResourceManager(
                        "Snoop.Localization.InspectorStrings", coreAssembly);
                    var resourceSet = resourceManager.GetResourceSet(CultureInfo.InvariantCulture, true, true);
                    if (resourceSet == null)
                    {
                        throw new InvalidOperationException("embedded inspector resource set was not found");
                    }

                    var resourceKeys = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
                    var resourceEnumerator = resourceSet.GetEnumerator();
                    while (resourceEnumerator.MoveNext())
                    {
                        var key = (string)resourceEnumerator.Key;
                        Require(resourceEnumerator.Value is string value && !string.IsNullOrWhiteSpace(value),
                            "empty or invalid inspector resource " + key);
                        resourceKeys.Add(key);
                    }

                    var englishKeyCount = 0;
                    foreach (var key in resourceKeys)
                    {
                        if (key.StartsWith("en-US.", StringComparison.Ordinal))
                        {
                            englishKeyCount++;
                            Require(resourceKeys.Contains("zh-CN." + key.Substring("en-US.".Length)),
                                "missing zh-CN inspector resource for " + key);
                        }
                    }

                    Require(englishKeyCount > 0 && resourceKeys.Count == englishKeyCount * 2,
                        "inspector resources must contain matching en-US and zh-CN key sets");
                    Console.WriteLine($"PASS: {englishKeyCount} non-empty inspector resource pairs");

                    var app = System.Windows.Application.Current
                        ?? new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                    var surfaceFailures = new List<Exception>();
                    CheckSurface(() => WorkbenchInitialSelectionSmoke.Verify(app));
                    CheckSurface(WorkbenchDisconnectSmoke.Verify);
                    CheckSurface(InspectorTableSmoke.Verify);
                    CheckSurface(HighlightSettingsFormSmoke.Verify);
                    CheckSurface(() => LauncherSettingsFormSmoke.Verify(file));
                    Thread.CurrentThread.CurrentUICulture = CultureInfo.GetCultureInfo("de-DE");
                    var inspector = new SnoopUI();
                    try
                    {
                        var fileMenu = FindRequired<System.Windows.Controls.MenuItem>(inspector, "FileMenuItem");
                        var treeHeader = FindRequired<System.Windows.Controls.Label>(inspector, "TreeHeaderLabel");
                        var inspectSnoop = FindRequired<System.Windows.Controls.MenuItem>(inspector, "InspectSnoopMenuItem");
                        var versionHeader = FindRequired<System.Windows.Controls.TextBlock>(inspector, "SnoopVersionHeader");
                        var version = coreAssembly.GetName().Version;
                        Require(inspectSnoop.Header as string == "检查 Snoop", "SnoopUI did not localize the self-inspection command");
                        Require(versionHeader.Text == $"版本: {version}", "SnoopUI did not localize the version header");
                        Require(fileMenu.Header as string == "文件", "SnoopUI did not load the zh-CN File menu resource");
                        Require(treeHeader.Content as string == "树模式", "SnoopUI did not load the zh-CN tree header");
                        Require(Thread.CurrentThread.CurrentUICulture.Name == "de-DE",
                            "inspector localization modified the inspected thread CurrentUICulture");

                        InspectorLocalization.Default.SetLanguage("en-US");
                        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                            System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(() => { }));
                        Require(fileMenu.Header as string == "File", "SnoopUI File menu did not live-switch to en-US");
                        Require(treeHeader.Content as string == "Tree mode", "SnoopUI tree header did not live-switch to en-US");
                        Require(inspectSnoop.Header as string == "Snoop Snoop", "self-inspection command did not live-switch to en-US");
                        Require(versionHeader.Text == $"Version: {version}", "version header did not live-switch to en-US");

                        InspectorLocalization.Default.SetLanguage("system");
                        var expectedSystemFile = CultureInfo.InstalledUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                            ? "文件"
                            : "File";
                        Require(fileMenu.Header as string == expectedSystemFile,
                            "system language did not resolve independently of target thread culture");
                        Require(Thread.CurrentThread.CurrentUICulture.Name == "de-DE",
                            "system language resolution changed the inspected thread CurrentUICulture");

                        InspectorFilterSmoke.Verify(inspector);
                        CheckSurface(() => LauncherAppearanceSmoke.Verify(inspector));
                        InspectorDispatcherSmoke.Verify(app, inspector, fileMenu);
                        InspectorThemeResourceSmoke.Verify(inspector);
                        InspectorDensitySmoke.Verify(app, inspector, Path.GetDirectoryName(file)!);
                        CheckSurface(() => WorkbenchLayoutSmoke.Verify(inspector, Path.GetDirectoryName(file)!));
                        WorkbenchPaneSmoke.Verify(inspector, Path.GetDirectoryName(file)!);
                        WorkbenchLayoutPresetSmoke.Verify(inspector, Path.GetDirectoryName(file)!);
                        WorkbenchNavigationSmoke.Verify(inspector);
                        WorkbenchStatusSmoke.Verify(inspector);
                        WorkbenchPreviewPathSmoke.Verify(inspector);
                        WorkbenchPreviewHighlightSmoke.Verify(inspector);
                        WorkbenchPreviewPickSmoke.Verify();
                        WorkbenchCommandBarSmoke.Verify(inspector);
                        WorkbenchPaletteSmoke.Verify(inspector);
                        WorkbenchEventsDockSmoke.Verify(inspector);
                        WorkbenchOutputDockSmoke.Verify(inspector);
                        WorkbenchDiagnosticLocationSmoke.Verify();
                        WorkbenchBindingDiagnosticsSmoke.Verify();
                        InspectorAuxiliaryViewSmoke.Verify();
                        CheckSurface(ScreenshotPreviewSmoke.Verify);
                        CheckSurface(InspectorPropertyAndDebugSmoke.Verify);
                        InspectorRemainingViewSmoke.Verify();
                        TargetWindowRenderingSmoke.Verify(app);
                        CheckSurface(() => InspectorFlyoutSmoke.Verify(inspector));
                        CheckSurface(PropertyOriginSmoke.Verify);
                        CheckSurface(PropertyOriginFilterSmoke.Verify);
                        CheckSurface(PropertyEditFeedbackSmoke.Verify);
                        CheckSurface(ZoomerPresentationSmoke.Verify);
                        if (surfaceFailures.Count > 0)
                        {
                            throw new AggregateException("Inspector surface checks failed.", surfaceFailures);
                        }
                    }
                    finally
                    {
                        inspector.Close();
                        app.Shutdown();
                    }

                    Thread.CurrentThread.CurrentUICulture = inspectorCulture;
                    Console.WriteLine("PASS: SnoopUI embedded EN/ZH resources, live bindings and target thread culture isolation");

                    void CheckSurface(Action check)
                    {
                        Console.WriteLine($"Checking {check.Method.DeclaringType?.Name}.{check.Method.Name}");
                        try
                        {
                            check();
                        }
                        catch (Exception exception)
                        {
                            Console.Error.WriteLine(exception);
                            surfaceFailures.Add(exception);
                        }
                    }
                }
                finally
                {
                    Thread.CurrentThread.CurrentUICulture = inspectorCulture;
                    File.Delete(inspectorSettingsPath);
                }

                Settings.Default.SettingsFile = persistedSettingsPath;
                Settings.Default.LanguageTag = persistedLanguage;
                LocalizationManager.Default.SetLanguage(originalManagerLanguage);
            }
            finally
            {
                Settings.Default.SettingsFile = persistedSettingsPath;
                Settings.Default.LanguageTag = persistedLanguage;
                LocalizationManager.Default.SetLanguage(originalManagerLanguage);
            }

            Console.WriteLine("PASS: CLR4 Snoop host-only XML language preference, reload, reset, legacy fallback and culture isolation");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL: " + ex);
            return 1;
        }
    }

    private static T FindRequired<T>(System.Windows.FrameworkElement element, string name)
        where T : class
    {
        var result = element.FindName(name) as T;
        if (result == null)
        {
            throw new InvalidOperationException("Required SettingsView control was not found: " + name);
        }

        return result;
    }

    private static void Require(bool result, string description)
    {
        if (!result)
        {
            throw new InvalidOperationException(description);
        }
    }
}
