using System.IO;
using System.Xml.Linq;

namespace HotSonos.App.Wpf.Tests;

/// <summary>
/// On the Hotkeys tab, "Step per press (%)" sits directly under Volume down in the
/// Volume (all speakers) section, ahead of Mute toggle.
/// </summary>
public class VolumeStepPlacementTests
{
    private static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "HotSonos.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static int Row(XElement e) => int.Parse((string?)e.Attribute("Grid.Row") ?? "0");

    private static XElement Named(XElement root, string name) =>
        root.Descendants().Single(e => (string?)e.Attribute(X + "Name") == name);

    [Fact]
    public void VolumeStepBox_IsInTheRowRightAfterVolumeDown_AndBeforeMute()
    {
        var doc = XDocument.Load(Path.Combine(RepoRoot(), "src", "HotSonos.App", "MainWindow.xaml"));
        var root = doc.Root!;

        var down = Named(root, "VolumeDownHotkeyBox");
        var step = Named(root, "VolumeStepBox");
        var mute = Named(root, "MuteHotkeyBox");
        var up = Named(root, "VolumeUpHotkeyBox");

        // The step control lives in a StackPanel placed in the grid.
        var stepRow = step.Ancestors().First(a => a.Attribute("Grid.Row") is not null);
        var grid = down.Parent!;
        Assert.Same(grid, stepRow.Parent);
        Assert.Same(grid, mute.Parent);
        Assert.Same(grid, up.Parent);

        Assert.Equal(Row(down) + 1, Row(stepRow));
        Assert.Equal(Row(stepRow) + 1, Row(mute));
        Assert.Equal(Row(up) + 1, Row(down));

        // The label moved with the box.
        Assert.Contains(stepRow.Descendants(P + "TextBlock"),
            e => (string?)e.Attribute("Text") == "Step per press (%)");

        // Remaining rows keep their order below Mute toggle.
        var rows = new[] { "MuteHotkeyBox", "LevelVolumesHotkeyBox", "QuickTagHotkeyBox",
                           "QuickPlayHotkeyBox", "FailureDiagnosticHotkeyBox" }
            .Select(n => Row(Named(root, n))).ToList();
        Assert.Equal(rows.OrderBy(r => r), rows);
        Assert.Equal(rows.Distinct().Count(), rows.Count);
    }
}

