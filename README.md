# Snoop Next

Snoop Next is an independent fork of [Snoop WPF](https://github.com/snoopwpf/snoopwpf), originally created by [Pete Blois](https://github.com/peteblois) and maintained upstream by [Bastian Schmidt](https://github.com/batzen).

Use it to inspect the visual, logical and automation trees of WPF applications, inspect bindings and property values, and edit properties on an attached target.

[Windows builds](https://github.com/finisitineris/Snoop-Next/actions/workflows/continuous.yml) · [Report a Snoop Next issue](https://github.com/finisitineris/Snoop-Next/issues)

## Portable preview

Get the portable ZIP and its SHA-256 file from [Snoop Next Releases](https://github.com/finisitineris/Snoop-Next/releases). Compare the ZIP hash with the SHA-256 file, extract the full archive into its own folder, and open `Snoop.exe`. In PowerShell, run `.\Snoop.com --help` from the extracted folder for the CLI commands.

The portable launcher uses the inherited Snoop settings and log locations. Use a separate Windows user profile when evaluating Snoop Next alongside upstream Snoop. See the [portable preview guide](docs/next/portable-preview.md) for the acceptance scope and release assets.

Choose **UIA** in the launcher to inspect a desktop window and use the UI Automation actions its controls support. [Desktop UIA inspection and actions](docs/next/uia-desktop-attach.md)

## Optional MCP dashboard

The launcher starts with MCP stopped. To start it, install [ASP.NET Core Runtime 10](https://dotnet.microsoft.com/download/dotnet/10.0)
for the native Windows architecture, open **MCP** in the launcher and select **Start**. The default endpoint is
`http://127.0.0.1:39001/mcp`. **Copy connection configuration** includes a bearer credential that expires when
the service stops. The read-only `list_processes` tool lists visible WPF process candidates for the current
Windows user and session.
The MCP dashboard keeps the latest 128 activity records for the current launcher run. Each row shows the UTC
time, operation, outcome and request ID. Stopping the service keeps the rows available until the next start.

To pair an MCP client with a UIA window, select that window in **UIA** mode before opening the dashboard. [Desktop UIA actions](docs/next/uia-desktop-actions.md)

## Preview validation scope

- The launcher targets .NET Framework 4.6.2. Recorded CLR4 desktop tests ran on .NET Framework 4.8.1.
- Windows x64 CI checks the extracted package against a 32-bit CLR4 WPF fixture and a 64-bit .NET 10 WPF fixture, including native attachment and the authenticated MCP Probe.
- See the [desktop compatibility matrix](docs/next/p0/SMOKE-MATRIX.md) for the recorded CLR4 and .NET 6, 8, 10 and 11 WPF tests. Attaching to a self-contained single-file WPF target is outside the preview scope.
- The standalone `--uia-snapshot` command requires a matching UIA Worker. Build it using the [UIA prototype instructions](docs/next/uia-backend-prototype.md).

## Upstream versions

You can read the [changelog](Changelog.md) for details on what changed in which version.

### [6.0.0](https://github.com/snoopwpf/snoopwpf/releases/tag/v6.0.0)

Breaking:

- Dropped support for all .NET Framework versions prior to .NET 4.6.2
- Dropped support for .NET 3.1 and NET 5

### [5.0.0](https://github.com/snoopwpf/snoopwpf/releases/tag/v5.0.0)

Highlights:

- Improved settings system that does not rely on `System.Configuration`  
  The new system allows sharing of settings between different snooped applications.  
  It also allows to define settings for whole directory trees.
- It's now possible to hide properties from Snoop in it's default view.  
  Just annotate your properties with `[System.ComponentModel.BrowsableAttribute(false)]`.
- Added the ability to show browser dev tools on browser controls.  
  `WebView2` and `CefSharp` are currently supported.
- Added dark theme

Breaking:

- Dropped support for all .NET Framework versions prior to .NET 4.5.2
- Dropped support for .NET 3.0
- Added support for .NET versions >= 6.0 (by not explicitly blocking versions greater than 6.0)

### [4.0.0](https://github.com/snoopwpf/snoopwpf/releases/tag/v4.0.0)

Highlights:

- Support for .NET 6.0
- Support for ARM/ARM64
- New "Diagnostics" view
- Settings for highlighting
- Artifacts are digitally signed thanks to SignPath.io (MSI, Chocolatey NUPKG and zip)

Breaking:

- Dropped support for all .NET versions prior to .NET 4.5.1

### [3.0.0](https://github.com/snoopwpf/snoopwpf/releases/tag/v3.0.0)

Highlights:

- Support for .NET Core (3.0, 3.1 and 5.0) (including self contained and single file applications)
- Rewritten injector code
- You no longer have to have installed any Microsoft Visual C++ Redistributable(s)
- Snooping disabled controls when holding `CTRL + SHIFT` works now
- Snoop now filters uncommon properties by default
- Snoop is now able to show `MergedDictionaries` from `ResourceDictionary`
- Snoop now has two tracking modes.
  - Holding `CTRL` tries to skip template parts => this is changed to `CTRL + ALT` in newer versions
  - Holding `CTRL + SHIFT` does not skip template parts
- Drastically improved performance of `AppChooser.Refresh()` (thanks @mikel785)
- Usability improvements for process dropdown (thanks @mikel785)
- Support for displaying the logical tree and the tree of WPF automation peers
- Ability to inspect `Popup` without opening it
- `Snoop.exe` and the injector launcher now support commandline args
- Global hotkey support (just start snoop, focus a WPF application and hit `CTRL + WIN + ALT + F12`)

Known issues:

- Trying to snoop a trimmed single file application might not work as trimming might have removed things Snoop relies on

### [2.11.0](https://github.com/snoopwpf/snoopwpf/releases/tag/2.11.0)

Highlights:

- Support for multiple app domains
- Auto elevation to enable spying of elevated processes without running Snoop as administrator
- Persistent settings for various settings
- Improved error dialog and issue reporting
- Rewritten window finder

### [2.10.0](https://github.com/snoopwpf/snoopwpf/releases/tag/2.10.0)

Was released on September 19th, 2018.
In this version we finally got rid of support for snooping WPF 3.5 applications.
This allowed us to move the Snoop projects forward to Visual Studio 2017 which should make it much easier to work with Snoop's source code.

### [2.9.0](https://github.com/snoopwpf/snoopwpf/releases/tag/2.9.0)

Was released on July 27th, 2018.
The big addition in this version was the inclusion of the triggers tab which was a useful feature of another WPF spying utility called WPF Inspector (written by [Christan Moser](https://github.com/ChristianMoser)).
It was ported to Snoop by Bastian Schmidt.

## Documentation on how to use Snoop

Unfortunately there isn't any exhaustive documentation on how to use Snoop and there are plenty of hidden features. If someone is willing to work on this, please let me know. On the bright side, it is a pretty easy utility to use and learn. I have made three videos which should get most people quick started.

Here are the links to the current Snoop Tips & Tricks:

- https://www.youtube.com/watch?v=n8EdRR0Tc1k
- https://www.youtube.com/watch?v=98UEVCQHmVA
- https://www.youtube.com/watch?v=frXAgGzZnrU

## Why can't I snoop my application?

Well, you can! You will just need to use an earlier version of Snoop, in order to do so.  
The minimum versions are:

| Snoop | .NET Framework | .NET |
|-------|----------------|------|
| 3.0   | 4.0            | 3.0  |
| 4.0   | 4.5.1          | 3.0  |
| 5.0   | 4.5.2          | 3.1  |
| 6.0   | 4.6.2          | 6.0  |

## How do i build Snoop?

Just open `Snoop.sln` with Visual Studio and build it.

Requirements:

- Visual Studio 2022 or later
  - C++ payloads (x86/x64 and optionally ARM/ARM64)
  - You can import the [.vsconfig](.vsconfig) file in the Visual Studio installer to let it install all required components
- .NET SDK 10.0.100 or later

## Contributors

Over time contributions have been added by several people, most notably:

- [Bastian Schmidt](https://github.com/batzen), [batzen.dev](https://batzen.dev) (current maintainer)
- [Cory Plotts](https://github.com/cplotts)
- [Dan Hanan](http://blogs.interknowlogy.com/author/danhanan/)
- [Andrei Kashcha](http://blog.yasiv.com/)
- [Maciek Rakowski](https://github.com/MaciekRakowski)
- [Bailey Ling](https://github.com/bling)

## Code Signing

Upstream Snoop uses free code signing provided by [SignPath.io](https://signpath.io?utm_source=foundation&utm_medium=github&utm_campaign=snoopwpf) and a certificate from the [SignPath Foundation](https://signpath.org?utm_source=foundation&utm_medium=github&utm_campaign=snoopwpf). Snoop Next records the signature status of its portable preview on the release page.
