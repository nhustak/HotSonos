using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using HotSonos.App.Infrastructure;
using HotSonos.App.Models;

namespace HotSonos.App.Services;

/// <summary>
/// Loads and saves <see cref="AppSettings"/> as JSON under %LocalAppData%\HotSonos.
/// Saves are atomic (temp file, validate, replace). Valid settings are kept as rotating
/// timestamped backups, and a corrupt settings.json is copied aside and replaced by the
/// newest valid backup instead of being overwritten with defaults.
/// </summary>
public sealed class ConfigStore
{
    /// <summary>How many valid backups to keep.</summary>
    public const int MaxBackups = 10;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _path;
    private readonly object _gate = new();

    public ConfigStore(string? path = null)
    {
        _path = path ?? System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HotSonos", "settings.json");
    }

    public string Path => _path;

    private string DirectoryPath =>
        System.IO.Path.GetDirectoryName(_path) is { Length: > 0 } d ? d : ".";

    private string FileStem => System.IO.Path.GetFileNameWithoutExtension(_path);

    /// <summary>Folder holding settings.backup-*.json (next to settings.json).</summary>
    public string BackupDirectory => System.IO.Path.Combine(DirectoryPath, "backups");

    private string BackupPattern => $"{FileStem}.backup-*.json";

    /// <summary>
    /// Loads settings. A missing file gives defaults. A corrupt file is copied aside as
    /// settings.corrupt-&lt;timestamp&gt;.json and the newest valid backup is used when one
    /// exists; defaults only when there is no valid backup. The corrupt file is never
    /// replaced by defaults.
    /// </summary>
    public AppSettings Load()
    {
        lock (_gate)
        {
            if (!File.Exists(_path))
                return AppSettings.CreateDefault();

            if (TryReadValid(_path, out var settings, out var error))
            {
                BackupIfChanged(_path);
                return settings!;
            }

            AppLog.Warn($"Config load failed ({_path}): {error}");
            var preserved = PreserveCorruptFile();

            foreach (var backup in ListBackupsNewestFirst())
            {
                if (!TryReadValid(backup, out var restored, out _))
                    continue;

                try
                {
                    // Put the good backup back in place; the corrupt bytes are kept aside.
                    if (preserved)
                        AtomicReplace(_path, File.ReadAllText(backup));
                    AppLog.Warn($"Settings restored from backup {backup}" +
                                (preserved ? "" : " (in memory only; corrupt file could not be copied aside)"));
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"Settings restored from backup {backup} in memory; could not rewrite {_path}", ex);
                }

                return restored!;
            }

            AppLog.Warn("No valid settings backup; using defaults for this session. " +
                        $"Corrupt settings kept; {_path} is not replaced with defaults.");
            return AppSettings.CreateDefault();
        }
    }

    public void Save(AppSettings settings)
    {
        lock (_gate)
        {
            try
            {
                var directory = System.IO.Path.GetDirectoryName(_path);
                if (!string.IsNullOrWhiteSpace(directory))
                    Directory.CreateDirectory(directory);

                var shaped = settings.EnsureShape();
                var json = JsonSerializer.Serialize(shaped, JsonOptions);

                if (File.Exists(_path))
                {
                    if (TryReadValid(_path, out _, out _))
                    {
                        BackupIfChanged(_path);
                    }
                    else if (!PreserveCorruptFile())
                    {
                        // Existing file is corrupt and no copy could be kept: do not destroy it.
                        AppLog.Error($"Config save skipped: {_path} is corrupt and could not be copied aside");
                        return;
                    }
                }

                AtomicReplace(_path, json);
                BackupIfChanged(_path); // keep the just-saved valid settings as the newest backup

                if (!string.IsNullOrWhiteSpace(directory))
                    PhoneWirelessDebug.WriteEndpointFile(directory, shaped.PhoneAdbHost, shaped.PhoneAdbPort);
            }
            catch (Exception ex)
            {
                AppLog.Error($"Config save failed ({_path})", ex);
                throw;
            }
        }
    }

    /// <summary>Writes <paramref name="json"/> to a temp file, checks it parses, then replaces settings.json.</summary>
    private void AtomicReplace(string path, string json)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs, Utf8NoBom))
            {
                writer.Write(json);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }

            if (!TryReadValid(temp, out _, out var error))
                throw new InvalidDataException($"Refusing to write invalid settings JSON: {error}");

            if (File.Exists(path))
                File.Replace(temp, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
            else
                File.Move(temp, path);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* ignore */ }
        }
    }

    private static bool TryReadValid(string path, out AppSettings? settings, out string? error)
    {
        settings = null;
        error = null;
        try
        {
            var json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json))
            {
                error = "file is empty";
                return false;
            }

            using (var doc = JsonDocument.Parse(json))
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    error = "root is not a JSON object";
                    return false;
                }
            }

            settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            if (settings is null)
            {
                error = "file is null";
                return false;
            }

            settings = settings.EnsureShape();
            return true;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    /// <summary>Copies the current valid settings into backups unless the newest backup is identical.</summary>
    private void BackupIfChanged(string source)
    {
        try
        {
            var newest = ListBackupsNewestFirst().FirstOrDefault(b => TryReadValid(b, out _, out _));
            var current = File.ReadAllBytes(source);
            if (newest is not null && File.ReadAllBytes(newest).AsSpan().SequenceEqual(current))
                return;

            Directory.CreateDirectory(BackupDirectory);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            var target = System.IO.Path.Combine(BackupDirectory, $"{FileStem}.backup-{stamp}.json");
            for (var i = 1; File.Exists(target); i++)
                target = System.IO.Path.Combine(BackupDirectory, $"{FileStem}.backup-{stamp}-{i}.json");

            var temp = target + ".tmp";
            File.WriteAllBytes(temp, current);
            File.Move(temp, target);
            RotateBackups();
        }
        catch (Exception ex)
        {
            AppLog.Warn("Settings backup failed", ex);
        }
    }

    private void RotateBackups()
    {
        foreach (var old in ListBackupsNewestFirst().Skip(MaxBackups))
        {
            try { File.Delete(old); } catch { /* ignore */ }
        }
    }

    private List<string> ListBackupsNewestFirst()
    {
        if (!Directory.Exists(BackupDirectory))
            return [];
        return Directory.GetFiles(BackupDirectory, BackupPattern)
            .OrderByDescending(f => System.IO.Path.GetFileName(f), StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Copies a corrupt settings.json to settings.corrupt-&lt;timestamp&gt;.json. True if a copy exists.</summary>
    private bool PreserveCorruptFile()
    {
        try
        {
            if (!File.Exists(_path))
                return true;
            var bytes = File.ReadAllBytes(_path);

            foreach (var existing in Directory.GetFiles(DirectoryPath, $"{FileStem}.corrupt-*.json"))
            {
                if (File.ReadAllBytes(existing).AsSpan().SequenceEqual(bytes))
                    return true;
            }

            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            var target = System.IO.Path.Combine(DirectoryPath, $"{FileStem}.corrupt-{stamp}.json");
            for (var i = 1; File.Exists(target); i++)
                target = System.IO.Path.Combine(DirectoryPath, $"{FileStem}.corrupt-{stamp}-{i}.json");
            File.WriteAllBytes(target, bytes);
            AppLog.Warn($"Corrupt settings copied to {target}");
            return File.Exists(target);
        }
        catch (Exception ex)
        {
            AppLog.Error($"Could not copy corrupt settings aside ({_path})", ex);
            return false;
        }
    }
}
