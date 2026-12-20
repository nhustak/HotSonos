using System.IO;
using System.Text.Json;
using HotSonos.App.Models;
using HotSonos.App.Services;

namespace HotSonos.App.Wpf.Tests;

public class ConfigStoreBackupTests
{
    private const string Corrupt = """
        {
          "ActiveRoom": "Office",
          "Tags": [
            {
              "Key": "be24d5d4",
              "Label": "Slow"
            },
            1
          ]
        }
        """;

    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hotsonos-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static AppSettings WithRoom(string room)
    {
        var s = AppSettings.CreateDefault();
        s.ActiveRoom = room;
        s.WakeEnabled = true;
        s.Next = new HotkeyConfig { Control = true, Alt = true, Shift = true, Key = "N" };
        return s;
    }

    private static string[] Backups(ConfigStore store) =>
        Directory.Exists(store.BackupDirectory)
            ? Directory.GetFiles(store.BackupDirectory, "settings.backup-*.json")
            : [];

    private static List<string?> BackupRooms(ConfigStore store) =>
        Backups(store).Select(b =>
        {
            using var d = JsonDocument.Parse(File.ReadAllText(b));
            return d.RootElement.GetProperty("ActiveRoom").GetString();
        }).ToList();

    private static string[] CorruptCopies(string dir) =>
        Directory.GetFiles(dir, "settings.corrupt-*.json");

    [Fact]
    public void Save_WritesValidJson_AndLeavesNoTempFiles()
    {
        var dir = NewDir();
        try
        {
            var path = Path.Combine(dir, "settings.json");
            var store = new ConfigStore(path);
            store.Save(WithRoom("Office"));
            store.Save(WithRoom("Kitchen"));

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal("Kitchen", doc.RootElement.GetProperty("ActiveRoom").GetString());
            Assert.Empty(Directory.GetFiles(dir, "*.tmp", SearchOption.AllDirectories));
            Assert.Equal("Kitchen", new ConfigStore(path).Load().ActiveRoom);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Save_KeepsEachValidSaveAsBackup()
    {
        var dir = NewDir();
        try
        {
            var path = Path.Combine(dir, "settings.json");
            var store = new ConfigStore(path);
            store.Save(WithRoom("Office"));
            Assert.Single(Backups(store));

            store.Save(WithRoom("Kitchen"));
            Assert.Equal(2, Backups(store).Length);
            var rooms = BackupRooms(store);
            Assert.Contains("Office", rooms);
            Assert.Contains("Kitchen", rooms);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Load_ValidSettings_CreatesBackupOnce()
    {
        var dir = NewDir();
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, JsonSerializer.Serialize(WithRoom("Office"), new JsonSerializerOptions { WriteIndented = true }));

            var store = new ConfigStore(path);
            Assert.Equal("Office", store.Load().ActiveRoom);
            Assert.Single(Backups(store));
            store.Load();
            Assert.Single(Backups(store)); // unchanged content is not backed up twice
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Backups_Rotate_KeepingNewestTen()
    {
        var dir = NewDir();
        try
        {
            var path = Path.Combine(dir, "settings.json");
            var store = new ConfigStore(path);
            for (var i = 0; i < 15; i++)
                store.Save(WithRoom("Room" + i));

            Assert.Equal(ConfigStore.MaxBackups, Backups(store).Length);
            var rooms = BackupRooms(store);
            Assert.Contains("Room14", rooms);
            Assert.Contains("Room5", rooms);
            Assert.DoesNotContain("Room4", rooms);
            Assert.DoesNotContain("Room0", rooms);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Load_CorruptFile_IsPreserved_AndFallsBackToNewestValidBackup()
    {
        var dir = NewDir();
        try
        {
            var path = Path.Combine(dir, "settings.json");
            var store = new ConfigStore(path);
            store.Save(WithRoom("Office"));
            store.Save(WithRoom("Kitchen"));
            File.WriteAllText(path, Corrupt);

            var loaded = new ConfigStore(path).Load();

            Assert.Equal("Kitchen", loaded.ActiveRoom);
            Assert.True(loaded.WakeEnabled);
            Assert.Equal("N", loaded.Next.Key);
            Assert.True(loaded.Next.Shift);

            var copies = CorruptCopies(dir);
            Assert.Single(copies);
            Assert.Equal(Corrupt, File.ReadAllText(copies[0]));

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal("Kitchen", doc.RootElement.GetProperty("ActiveRoom").GetString());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Load_CorruptFile_NoBackup_UsesDefaults_AndDoesNotOverwriteCorruptFile()
    {
        var dir = NewDir();
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, Corrupt);

            var loaded = new ConfigStore(path).Load();

            Assert.Equal(AppSettings.CreateDefault().ActiveRoom, loaded.ActiveRoom);
            Assert.Equal(Corrupt, File.ReadAllText(path));
            var copies = CorruptCopies(dir);
            Assert.Single(copies);
            Assert.Equal(Corrupt, File.ReadAllText(copies[0]));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Save_OverCorruptFile_PreservesItFirst()
    {
        var dir = NewDir();
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, Corrupt);

            var store = new ConfigStore(path);
            store.Load();
            store.Save(WithRoom("Theater")); // startup save after falling back to defaults

            var copies = CorruptCopies(dir);
            Assert.Single(copies); // same corrupt bytes are not copied twice
            Assert.Equal(Corrupt, File.ReadAllText(copies[0]));
            Assert.Equal("Theater", new ConfigStore(path).Load().ActiveRoom);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Load_CorruptNewestBackup_UsesOlderValidBackup()
    {
        var dir = NewDir();
        try
        {
            var path = Path.Combine(dir, "settings.json");
            var store = new ConfigStore(path);
            store.Save(WithRoom("Office"));
            store.Save(WithRoom("Kitchen"));
            store.Save(WithRoom("Garage"));
            var newest = Backups(store).OrderByDescending(Path.GetFileName, StringComparer.Ordinal).First();
            File.WriteAllText(newest, "{ broken");
            File.WriteAllText(path, Corrupt);

            var loaded = new ConfigStore(path).Load();
            Assert.Equal("Kitchen", loaded.ActiveRoom);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
