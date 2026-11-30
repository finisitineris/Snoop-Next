# Isolated WPF localization demonstration (SN-007)

This sample opens an isolated native WPF window.

On an interactive Windows desktop, run:

    dotnet run --project Snoop.Next.Localization.Demo/Snoop.Next.Localization.Demo.csproj -c Release

Change the ComboBox between zh-CN and en-US. The menu, TextBlock, Style
Setter, DataTemplate and Window title should update without restarting.
The thread UI culture readout should remain unchanged.

Edit the sample button text and select Apply. Apply a second edit, then use
Undo and Redo. Reset demo data opens a confirmation. Cancel keeps your edits
and history. Confirm restores the original button text, discards the draft
and clears both histories. The window keeps its current language and size.

The STA NUnit suite opens the demo and its confirmation window in English
and Simplified Chinese. It checks cancellation, confirmed reset, and a new
edit after reset.
