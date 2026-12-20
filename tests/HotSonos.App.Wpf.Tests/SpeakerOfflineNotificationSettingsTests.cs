using System.IO;
using System.Text.Json;
using HotSonos.App.Models;
using HotSonos.App.Services;

namespace HotSonos.App.Wpf.Tests;

public class SpeakerOfflineNotificationSettingsTests
{
    [Fact]
    public void Default_ShowsSpeakerOfflineNotifications()
    {
        Assert.True(new AppSettings().ShowSpeakerOfflineNotifications);
        Assert.True(AppSettings.CreateDefault().ShowSpeakerOfflineNotifications);
    }

    [Fact]
    public void Load_OlderSettingsWithoutTheKey_KeepsNotificationsOn()
    {
        var dir = NewDir();
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, """{ "ActiveRoom": "Office" }""");
            var loaded = new ConfigStore(path).Load();
            Assert.True(loaded.ShowSpeakerOfflineNotifications);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Save_PersistsNotificationsOff()
    {
        var dir = NewDir();
        try
        {
            var path = Path.Combine(dir, "settings.json");
            var store = new ConfigStore(path);
            var settings = AppSettings.CreateDefault();
            settings.ShowSpeakerOfflineNotifications = false;
            store.Save(settings);

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            Assert.False(doc.RootElement.GetProperty("ShowSpeakerOfflineNotifications").GetBoolean());
            Assert.False(store.Load().ShowSpeakerOfflineNotifications);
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