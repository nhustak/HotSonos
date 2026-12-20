using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Xml.Linq;

namespace HotSonos.App.Wpf.Tests;

/// <summary>
/// The Control tab must scroll as a whole so the speaker volume sliders stay reachable
/// when the window is shorter than the tab content.
/// </summary>
public class ControlTabScrollTests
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

    private static XElement LoadControlTab()
    {
        var doc = XDocument.Load(Path.Combine(RepoRoot(), "src", "HotSonos.App", "MainWindow.xaml"));
        return doc.Descendants(P + "TabItem")
            .Single(e => (string?)e.Attribute(X + "Name") == "ControlTab");
    }

    [Fact]
    public void ControlTab_IsWrappedInAVerticalScrollViewer()
    {
        var tab = LoadControlTab();
        var child = tab.Elements().Single();
        Assert.Equal(P + "ScrollViewer", child.Name);
        Assert.Equal("Auto", (string?)child.Attribute("VerticalScrollBarVisibility"));

        // The speaker volume rows live inside that ScrollViewer.
        Assert.Contains(child.Descendants(P + "StackPanel"),
            e => (string?)e.Attribute(X + "Name") == "SpeakersPanel");
    }

    [Fact]
    public void ControlTabScrollViewer_HasABoundedParent()
    {
        var sv = LoadControlTab().Elements().Single();

        // Direct child of the TabItem: the tab content area bounds it, so it scrolls
        // instead of growing to infinite height.
        Assert.Equal(P + "TabItem", sv.Parent!.Name);
        for (var p = sv.Parent; p is not null; p = p.Parent)
            Assert.NotEqual(P + "StackPanel", p.Name);

        // The TabControl sits in the window's star (*) row.
        var tabs = sv.Document!.Descendants(P + "TabControl")
            .Single(e => (string?)e.Attribute(X + "Name") == "MainTabs");
        var grid = tabs.Parent!;
        Assert.Equal(P + "Grid", grid.Name);
        var row = int.Parse((string?)tabs.Attribute("Grid.Row") ?? "0");
        var rows = grid.Element(P + "Grid.RowDefinitions")!.Elements(P + "RowDefinition").ToList();
        Assert.Equal("*", (string?)rows[row].Attribute("Height"));
    }

    [Fact]
    public void ControlTab_ScrollsWhenMeasuredShorterThanItsContent()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var doc = XDocument.Load(Path.Combine(RepoRoot(), "src", "HotSonos.App", "MainWindow.xaml"));
                var copy = new XElement(LoadControlTab().Elements().Single());

                // Drop code-behind event handlers so the subtree parses without the window class.
                foreach (var e in copy.DescendantsAndSelf())
                {
                    foreach (var a in e.Attributes().Where(a => a.Name.Namespace == XNamespace.None
                                 && char.IsUpper(a.Name.LocalName[0])
                                 && System.Text.RegularExpressions.Regex.IsMatch(a.Value, @"^[A-Za-z0-9]+_[A-Za-z]+$")
                                 && !a.Value.StartsWith("{")).ToList())
                        a.Remove();
                }

                var resources = doc.Root!.Element(P + "Window.Resources");
                if (resources is not null)
                    copy.AddFirst(new XElement(P + "ScrollViewer.Resources", resources.Nodes()));
                foreach (var ns in doc.Root.Attributes().Where(a => a.IsNamespaceDeclaration))
                    if (copy.Attribute(ns.Name) is null)
                        copy.Add(new XAttribute(ns));

                var sv = (ScrollViewer)XamlReader.Parse(copy.ToString());
                sv.Measure(new System.Windows.Size(900, 400));
                sv.Arrange(new Rect(0, 0, 900, 400));
                sv.UpdateLayout();

                Assert.True(sv.ExtentHeight > sv.ViewportHeight,
                    $"Control tab content ({sv.ExtentHeight}) should exceed a 400px viewport ({sv.ViewportHeight}).");
                Assert.True(sv.ScrollableHeight > 0, "Control tab should be scrollable at 400px tall.");
                sv.ScrollToBottom();
                sv.UpdateLayout();
                Assert.True(sv.VerticalOffset > 0, "Scrolling to the bottom should move the offset.");
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            throw new Xunit.Sdk.XunitException(failure.ToString());
    }
}