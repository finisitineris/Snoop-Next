// (c) Copyright Cory Plotts.
// This source is subject to the Microsoft Public License (Ms-PL).
// Please see http://go.microsoft.com/fwlink/?LinkID=131993 for details.
// All other rights reserved.

namespace Snoop;

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using CommandLine;
using Snoop.Data;
using Snoop.Infrastructure;
using Snoop.InjectorLauncher;
using Snoop.Next.Localization;

/// <summary>
/// Class responsible for launching a new injector process.
/// </summary>
public static class InjectorLauncherManager
{
    public static void Launch(ProcessInfo processInfo, IntPtr targetHwnd, MethodInfo methodInfo, TransientSettingsData transientSettingsData)
        => Launch(processInfo, targetHwnd, methodInfo, transientSettingsData, CancellationToken.None);

    internal static void Launch(ProcessInfo processInfo, IntPtr targetHwnd, MethodInfo methodInfo,
        TransientSettingsData transientSettingsData, CancellationToken cancellationToken)
    {
        var owner = methodInfo.DeclaringType!;
        var assembly = owner.Assembly.GetName().Name;
        if (transientSettingsData.McpAttachmentId == Guid.Empty)
        {
            Launch(processInfo, targetHwnd, assembly, owner.FullName!, methodInfo.Name, transientSettingsData.WriteToFile());
            return;
        }

        // The bootstrap locator is public metadata. Keeping this handle open prevents
        // modification or replacement while the target reads its launch settings.
        var path = Path.Combine(Path.GetTempPath(), $"snoop-mcp-{Guid.NewGuid():N}.xml");
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.DeleteOnClose);
        transientSettingsData.WriteTo(stream);
        stream.Flush();
        LaunchCore(processInfo, targetHwnd, assembly, owner.FullName!, methodInfo.Name, path,
            allowElevation: false, cancellationToken);
    }

    public static void Launch(ProcessInfo processInfo, IntPtr targetHwnd, string assembly, string className, string methodName, string transientSettingsFile)
    {
        if (File.Exists(transientSettingsFile) == false)
        {
            throw new FileNotFoundException("The generated temporary settings file could not be found.", transientSettingsFile);
        }

        try
        {
            LaunchCore(processInfo, targetHwnd, assembly, className, methodName, transientSettingsFile,
                allowElevation: true, CancellationToken.None);
        }
        finally
        {
            File.Delete(transientSettingsFile);
        }
    }

    private static void LaunchCore(ProcessInfo processInfo, IntPtr targetHwnd, string assembly, string className,
        string methodName, string transientSettingsFile, bool allowElevation, CancellationToken cancellationToken)
    {
        var location = Assembly.GetExecutingAssembly().Location;
        var directory = Path.GetDirectoryName(location) ?? string.Empty;
        // If we get the architecture wrong here the InjectorLauncher will fix this by starting a secondary instance.
        var architecture = NativeMethods.GetArchitectureWithoutException(processInfo.Process);
        var injectorLauncherExe = Path.Combine(directory, $"Snoop.InjectorLauncher.{architecture}.exe");

        if (File.Exists(injectorLauncherExe) is false)
        {
            var message = @$"Could not find the injector launcher ""{injectorLauncherExe}"".
Snoop requires this component, which is part of the Snoop project, to do it's job.
- If you compiled snoop yourself, you should compile all required components.
- If you downloaded snoop you should not omit any files contained in the archive you downloaded and make sure that no anti virus deleted the file.";
            throw new FileNotFoundException(message, injectorLauncherExe);
        }

        var injectorLauncherCommandLineOptions = new InjectorLauncherCommandLineOptions
        {
            TargetPID = processInfo.Process.Id,
            TargetHwnd = targetHwnd.ToInt32(),
            TargetCreationTime = processInfo.TargetCreationTime,
            Assembly = assembly,
            ClassName = className,
            MethodName = methodName,
            SettingsFile = transientSettingsFile,
            Debug = Program.Debug,
            AttachConsoleToParent = true
        };

        var commandLine = Parser.Default.FormatCommandLine(injectorLauncherCommandLineOptions);
        var processStartInfo = new ProcessStartInfo(injectorLauncherExe, commandLine)
        {
            UseShellExecute = allowElevation,
            CreateNoWindow = true,
            WindowStyle = Program.Debug ? ProcessWindowStyle.Normal : ProcessWindowStyle.Hidden,
            Verb = allowElevation && processInfo.IsProcessElevated
                ? "runas"
                : null
        };

        LogHelper.WriteLine($"Launching injector \"{processStartInfo.FileName}\".");
        LogHelper.WriteLine($"Arguments: {commandLine}.");

        using var process = new Process();
        process.StartInfo = processStartInfo;

        cancellationToken.ThrowIfCancellationRequested();
        if (!process.Start())
        {
            throw new InvalidOperationException("The Snoop injector launcher did not start.");
        }

        process.WaitForExit();
        var exitCode = process.ExitCode;
        LogHelper.WriteLine($"Injector returned exit code: {exitCode}.");
        if (exitCode == InjectorLauncherCommandLineOptions.TargetInstanceUnavailableExitCode)
        {
            throw new InvalidOperationException(LocalizationManager.Default["Chooser.TargetUnavailable"]);
        }

        if (exitCode == InjectorLauncherCommandLineOptions.TargetAccessDeniedExitCode)
        {
            throw new Win32Exception(NativeMethods.ERROR_ACCESS_DENIED);
        }

        if (exitCode != 0)
        {
            throw new InvalidOperationException($"The Snoop injector launcher exited with code {exitCode}.");
        }
    }
}
