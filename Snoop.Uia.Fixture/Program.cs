namespace Snoop.Uia.Fixture;

using System;
using System.ComponentModel;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class Program
{
    private const string WindowTitle = "Snoop-Next UIA WinForms Fixture";

    [STAThread]
    private static int Main(string[] args)
    {
        var hostedButton = args.Length == 5 && args[0] == "--hosted-button";
        var siblingWindow = args.Length == 5 && args[4] == "--sibling-window";
        var mainWindow = (args.Length is 4 or 6) && args[0] == "--ready-file" && args[2] == "--state-file"
                         && (args.Length == 4 || (args[4] == "--snapshot-marker" && !string.IsNullOrWhiteSpace(args[5])));
        if (!hostedButton && !mainWindow
            && !(siblingWindow && args[0] == "--ready-file" && args[2] == "--state-file"))
        {
            return 2;
        }

        // The Host sends this only after assigning the fixture to its job.
        if (!Console.IsInputRedirected || Console.ReadLine() != "START1")
        {
            return 2;
        }

        ApplicationConfiguration.Initialize();
        if (hostedButton)
        {
            return RunHostedButton(args);
        }

        using var window = CreateWindow(args[1], args[3], args.Length == 6 ? args[5] : null);
        if (siblingWindow)
        {
            RunWindowPair(window, args[1]);
        }
        else
        {
            Application.Run(window);
        }

        return 0;
    }

    private static void RunWindowPair(Form window, string readyFile)
    {
        using var sibling = new Form { Text = "Snoop UIA sibling window" };
        sibling.Controls.Add(MakeButton("Sibling", "Snoop UIA sibling button", 16, 16));
        window.Controls.Add(new TextBox
        {
            AccessibleName = "Snoop UIA Password",
            Location = new Point(400, 64),
            UseSystemPasswordChar = true,
            Text = "fixture-secret",
        });
        var longPrefix = new string('x', 256);
        var longValue = new TextBox
        {
            AccessibleName = "Snoop UIA Long Value",
            Location = new Point(400, 86),
            Text = longPrefix + "original",
        };
        window.Controls.Add(longValue);
        void PublishLongValue() => WriteJson(readyFile + ".value", new { value = longValue.Text });
        longValue.TextChanged += (_, _) => PublishLongValue();
        window.Shown += (_, _) =>
        {
            WriteJson(readyFile + ".sibling", new { windowHandle = sibling.Handle.ToInt64() });
            PublishLongValue();
            _ = Task.Run(() =>
            {
                while (Console.ReadLine() is { } command)
                {
                    if (command == "CLOSE_SELECTED1")
                    {
                        window.BeginInvoke(window.Close);
                        return;
                    }

                    if (command == "DRIFT_LONG_VALUE1")
                    {
                        window.BeginInvoke(() => longValue.Text = longPrefix + "drift");
                    }
                }
            });
        };
        sibling.Show();
        window.Show();
        Application.Run();
    }

    private static int RunHostedButton(string[] args)
    {
        if (!IntPtr.TryParse(args[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parent)
            || parent == IntPtr.Zero
            || !uint.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out var parentProcessId)
            || parentProcessId == 0 || parentProcessId == Environment.ProcessId
            || string.IsNullOrWhiteSpace(args[4])
            || NativeMethods.GetWindowThreadProcessId(parent, out var actualProcessId) == 0
            || actualProcessId != parentProcessId)
        {
            return 2;
        }

        const uint childVisible = 0x50000000;
        var button = NativeMethods.CreateWindowEx(0, "BUTTON", args[4], childVisible, 22, 380, 260, 34, parent, new IntPtr(900), IntPtr.Zero, IntPtr.Zero);
        if (button == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        try
        {
            // Put the excluded child before the owned controls to exercise aggregation across Worker pages.
            const uint noSizeMoveOrActivate = 0x0013;
            if (!NativeMethods.SetWindowPos(button, IntPtr.Zero, 0, 0, 0, 0, noSizeMoveOrActivate))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            WriteJson(args[1], new { processId = Environment.ProcessId, windowHandle = button.ToInt64() });
            Application.Run();
            return 0;
        }
        finally
        {
            _ = NativeMethods.DestroyWindow(button);
        }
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

    private static class NativeMethods
    {
        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

        [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        public static extern IntPtr CreateWindowEx(int extendedStyle, string className, string windowName, uint style, int x, int y, int width, int height,
            IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

        [DllImport("user32.dll")]
        public static extern bool DestroyWindow(IntPtr window);
    }
}
