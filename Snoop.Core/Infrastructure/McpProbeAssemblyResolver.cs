namespace Snoop.Infrastructure;

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

internal static class McpProbeAssemblyResolver
{
    private static readonly Assembly CoreAssembly = typeof(McpProbeAssemblyResolver).Assembly;
    private static readonly HashSet<string> ProbeAssemblies = new(StringComparer.OrdinalIgnoreCase)
    {
        "Snoop.Bridge.Contracts",
        "Snoop.Bridge.Probe",
        "Snoop.Bridge.Transport",
#if !NET6_0_OR_GREATER
        "Microsoft.Bcl.AsyncInterfaces",
        "System.Buffers",
        "System.IO.Pipelines",
        "System.Memory",
        "System.Numerics.Vectors",
        "System.Runtime.CompilerServices.Unsafe",
        "System.Text.Encodings.Web",
        "System.Text.Json",
        "System.Threading.Tasks.Extensions",
        "System.ValueTuple",
#endif
    };

    static McpProbeAssemblyResolver()
    {
        AppDomain.CurrentDomain.AssemblyResolve += ResolveAssembly;
    }

    public static void Initialize()
    {
    }

    private static Assembly? ResolveAssembly(object? sender, ResolveEventArgs args)
    {
        var directory = Path.GetDirectoryName(CoreAssembly.Location);
        if (directory is null || args.RequestingAssembly is not { IsDynamic: false } requester
            || (requester != CoreAssembly && !IsProbeAssemblyInDirectory(requester, directory)))
        {
            return null;
        }

        var requested = new AssemblyName(args.Name);
        if (requested.Name is not { } name || !ProbeAssemblies.Contains(name))
        {
            return null;
        }

        var path = Path.Combine(directory, name + ".dll");
        return File.Exists(path)
               && string.Equals(AssemblyName.GetAssemblyName(path).FullName, requested.FullName, StringComparison.OrdinalIgnoreCase)
            ? Assembly.LoadFrom(path)
            : null;
    }

    private static bool IsProbeAssemblyInDirectory(Assembly assembly, string directory)
        => assembly.GetName().Name is { } name && ProbeAssemblies.Contains(name)
           && string.Equals(Path.GetDirectoryName(assembly.Location), directory, StringComparison.OrdinalIgnoreCase);
}
