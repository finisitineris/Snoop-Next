// ReSharper disable once CheckNamespace
namespace Snoop.Data;

using System;
using System.IO;
using System.Xml.Serialization;
using JetBrains.Annotations;
using Snoop.Core;
using Snoop.Infrastructure;

[PublicAPI]
public sealed class TransientSettingsData
{
    private static readonly XmlSerializer serializer = new(typeof(TransientSettingsData));

    public static TransientSettingsData? Current { get; private set; }

    public SnoopStartTarget StartTarget { get; set; } = SnoopStartTarget.SnoopUI;

    public MultipleAppDomainMode MultipleAppDomainMode { get; set; } = MultipleAppDomainMode.Ask;

    public MultipleDispatcherMode MultipleDispatcherMode { get; set; } = MultipleDispatcherMode.Ask;

    public bool SetOwnerWindow { get; set; } = true;

    public bool ShowActivated { get; set; } = true;

    public long TargetWindowHandle { get; set; }

    /// <summary>
    /// Identifies the originating Launcher for disconnect and workbench window requests. Empty for callers without a Launcher.
    /// </summary>
    public Guid LauncherReturnToken { get; set; }

    public int LauncherProcessId { get; set; }

    // The target verifies the Host process on a private bootstrap pipe before receiving a key.
    public Guid McpAttachmentId { get; set; }

    public int McpHostProcessId { get; set; }

    public long McpHostCreationTime { get; set; }

    public static string GetLauncherReturnEventName(Guid token)
        => $@"Local\Snoop.Next.ReturnToPicker.{token:N}";

    public static string GetLauncherMcpDashboardEventName(Guid token)
        => $@"Local\Snoop.Next.OpenMcpDashboard.{token:N}";

    public static string GetLauncherSettingsEventName(Guid token)
        => $@"Local\Snoop.Next.OpenSettings.{token:N}";

    public string? ILSpyPath { get; set; } = "%path%";

    public bool EnableDiagnostics { get; set; } = true;

    /// <summary>
    /// Host-selected Snoop UI language. Defaults to system for older callers
    /// and transient XML files that predate this field.
    /// </summary>
    public string LanguageTag { get; set; } = "system";

    public string? SnoopInstallPath { get; set; } = Environment.GetEnvironmentVariable(SettingsHelper.SNOOP_INSTALL_PATH_ENV_VAR);

    public string WriteToFile()
    {
        var settingsFile = Path.GetTempFileName();

        LogHelper.WriteLine($"Writing transient settings file to \"{settingsFile}\"");

        using var stream = new FileStream(settingsFile, FileMode.Create);
        this.WriteTo(stream);

        return settingsFile;
    }

    public void WriteTo(Stream stream) => serializer.Serialize(stream, this);

    public static TransientSettingsData LoadCurrentIfRequired(string settingsFile)
    {
        if (Current is not null)
        {
            return Current;
        }

        return LoadCurrent(settingsFile);
    }

    public static TransientSettingsData LoadCurrent(string settingsFile)
    {
        LogHelper.WriteLine($"Loading transient settings file from \"{settingsFile}\"");

        using var stream = new FileStream(settingsFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Current = (TransientSettingsData?)serializer.Deserialize(stream) ?? new TransientSettingsData();

        Environment.SetEnvironmentVariable(SettingsHelper.SNOOP_INSTALL_PATH_ENV_VAR, Current.SnoopInstallPath, EnvironmentVariableTarget.Process);

        return Current;
    }
}

[PublicAPI]
public enum MultipleAppDomainMode
{
    Ask = 0,
    AlwaysUse = 1,
    NeverUse = 2
}

[PublicAPI]
public enum MultipleDispatcherMode
{
    Ask = 0,
    AlwaysUse = 1,
    NeverUse = 2
}

[PublicAPI]
public enum SnoopStartTarget
{
    SnoopUI = 0,
    Zoomer = 1
}
