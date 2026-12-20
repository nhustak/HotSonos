using System.IO;
using System.Text.Json;
using HotSonos.App.Models;
using HotSonos.App.Services;

namespace HotSonos.App.Wpf.Tests;

public class SpeakerOfflineNotificationSettingsTests
{
    [Fact]
    public void Default_HidesSpeakerOfflineNotifications()
    {
        Assert.False(new AppSettings().ShowSpeakerOfflineNotifications);
        Assert.False(AppSettings.CreateDefault().ShowSpeakerOfflineNotifications);
    }

    [Fact]
    public void Load_OlderSettingsWithoutTheKey_KeepsNotificationsOff()
    {
        var dir = NewDir();
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, """{ "ActiveRoom": "Office" }""");
            var loaded = new ConfigStore(path).Load();
            Assert.False(loaded.ShowSpeakerOfflineNotifications);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Save_PersistsNotificationsOn()
    {
        var dir = NewDir();
        try
        {
            var path = Path.Combine(dir, "settings.json");
            var store = new ConfigStore(path);
            var settings = AppSettings.CreateDefault();
            settings.ShowSpeakerOfflineNotifications = true;
            store.Save(settings);

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            Assert.True(doc.RootElement.GetProperty("ShowSpeakerOfflineNotifications").GetBoolean());
            Assert.True(store.Load().ShowSpeakerOfflineNotifications);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void OutageHandler_LogsReachabilityBeforeCheckingTheNotificationSetting()
    {
        var src = File.ReadAllText(Path.Combine(RepoRoot(), "src", "HotSonos.App", "App.xaml.cs"));
        var start = src.IndexOf("private void OnSpeakerOutageRecorded(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var body = src.Substring(start, src.IndexOf("private static string FriendlyError", start, StringComparison.Ordinal) - start);
        var log = body.IndexOf("_sonos.Activity.NoteReachability(", StringComparison.Ordinal);
        var gate = body.IndexOf("if (!_settings.ShowSpeakerOfflineNotifications)", StringComparison.Ordinal);
        var balloon = body.IndexOf("ShowBalloon(", StringComparison.Ordinal);
        Assert.True(log >= 0 && gate > log && balloon > gate);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "HotSonos.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hs-speakernotify-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        return dir;
    }
}