namespace Snoop.Uia.Fixture;

using System;
using System.Drawing;
using System.IO;
using System.Text.Json;
using System.Windows.Forms;

internal static class Program
{
    private const string WindowTitle = "Snoop-Next UIA WinForms Fixture";

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length is not (4 or 6) || args[0] != "--ready-file" || args[2] != "--state-file"
            || (args.Length == 6 && (args[4] != "--snapshot-marker" || string.IsNullOrWhiteSpace(args[5]))))
        {
            return 2;
        }

        // The Host sends this only after assigning the fixture to its job.
        if (!Console.IsInputRedirected || Console.ReadLine() != "START1")
        {
            return 2;
        }

        ApplicationConfiguration.Initialize();
        using var window = CreateWindow(args[1], args[3], args.Length == 6 ? args[5] : null);
        Application.Run(window);
        return 0;
    }

    private static Form CreateWindow(string readyFile, string stateFile, string? snapshotMarker)
    {
        var title = snapshotMarker is null ? WindowTitle : $"{WindowTitle} ({snapshotMarker})";
        var window = new Form
        {
            Text = title,
            AccessibleName = title,
            ClientSize = new Size(580, snapshotMarker is null ? 300 : 500),
            StartPosition = FormStartPosition.CenterScreen,
        };
        var invoke = MakeButton("Invoke", "Snoop UIA Invoke", 16, 16);
        var valueControl = new TextBox
        {
            AccessibleName = "Snoop UIA Value",
            Location = new Point(208, 20),
            Name = "ValueInput",
            Text = "initial",
            Width = 170,
        };
        var toggleControl = new CheckBox
        {
            AccessibleName = "Snoop UIA Toggle",
            Location = new Point(400, 16),
            Name = "ToggleInput",
            Size = new Size(170, 30),
            Text = "Toggle",
        };
        var remove = MakeButton("Remove stale control", "Snoop UIA Remove", 16, 60);
        var staleControl = MakeButton("Stale control", "Snoop UIA Stale", 208, 60);
        window.Controls.AddRange(new Control[] { invoke, valueControl, toggleControl, remove, staleControl });
        for (var index = 0; index < 12; index++)
        {
            var name = FormattableString.Invariant($"Page item {index + 1:D2}");
            window.Controls.Add(MakeButton(name, name, 16 + ((index % 3) * 192), 104 + ((index / 3) * 44)));
        }

        if (snapshotMarker is not null)
        {
            for (var index = 0; index < 60; index++)
            {
                var name = FormattableString.Invariant($"Snapshot {index + 1:D2}");
                var button = MakeButton(name, name, 16 + ((index % 6) * 92), 284 + ((index / 6) * 20));
                button.Size = new Size(84, 20);
                window.Controls.Add(button);
            }
        }

        var invokeCount = 0;
        void PublishState() => WriteJson(stateFile, new
        {
            invokeCount,
            value = valueControl.Text,
            toggleState = toggleControl.Checked,
            staleRemoved = staleControl.IsDisposed,
        });

        invoke.Click += (_, _) =>
        {
            invokeCount++;
            PublishState();
        };
        valueControl.TextChanged += (_, _) => PublishState();
        toggleControl.CheckedChanged += (_, _) => PublishState();
        remove.Click += (_, _) =>
        {
            if (!staleControl.IsDisposed)
            {
                window.Controls.Remove(staleControl);
                staleControl.Dispose();
                PublishState();
            }
        };
        window.Shown += (_, _) =>
        {
            PublishState();
            WriteJson(readyFile, new { processId = Environment.ProcessId, windowHandle = window.Handle.ToInt64(), title });
        };
        return window;
    }

    private static Button MakeButton(string text, string accessibleName, int x, int y) => new()
    {
        AccessibleName = accessibleName,
        Location = new Point(x, y),
        Size = new Size(170, 30),
        Text = text,
    };

    private static void WriteJson<T>(string path, T value)
    {
        var temporaryPath = path + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(value));
        File.Move(temporaryPath, path, overwrite: true);
    }
}
