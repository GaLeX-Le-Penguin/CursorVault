using System.Collections.Generic;
using System.Linq;
using CursorVault.Models;
using System;
using System.IO;
using System.IO.Compression;
using System.Text.Json;

namespace CursorVault.Services;

public sealed class BackupService
{
    public void Export(string destination)
    {
        AppPaths.Ensure();
        var temp = Path.Combine(AppPaths.TempRoot, "backup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var meta = new { format = 1, createdUtc = DateTime.UtcNow, app = "CursorVault" };
            File.WriteAllText(Path.Combine(temp, "backup.json"), JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }));
            if (File.Exists(AppPaths.SettingsFile)) File.Copy(AppPaths.SettingsFile, Path.Combine(temp, "settings.json"), true);
            if (File.Exists(AppPaths.BackupFile)) File.Copy(AppPaths.BackupFile, Path.Combine(temp, "cursor-backup.json"), true);
            new CursorSystemService().SaveBackup(Path.Combine(temp, "current-cursors.json"));
            if (Directory.Exists(AppPaths.PacksRoot)) CopyDirectory(AppPaths.PacksRoot, Path.Combine(temp, "Packs"));
            AtomicFile.Write(destination, path => ZipFile.CreateFromDirectory(temp, path, CompressionLevel.Optimal, false));
        }
        finally { TryDelete(temp); }
    }

    public void Import(string source)
    {
        AppPaths.Ensure();
        var temp = Path.Combine(AppPaths.TempRoot, "restore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var archive = Path.Combine(temp, "archive");
        var rollback = Path.Combine(temp, "rollback");
        Directory.CreateDirectory(archive);
        Directory.CreateDirectory(rollback);
        var journal = new Stack<(string Target, string? Original)>();
        var createdDirs = new Stack<string>();
        var cursors = new CursorSystemService();
        var previousCursors = Path.Combine(rollback, "previous.json");
        var registryStarted = false;
        var keepRollback = false;
        try
        {
            ExtractSafely(source, archive);
            using var meta = JsonDocument.Parse(File.ReadAllText(Path.Combine(archive, "backup.json")));
            if (meta.RootElement.GetProperty("format").GetInt32() != 1 ||
                meta.RootElement.GetProperty("app").GetString() != "CursorVault")
                throw new InvalidDataException("Format de sauvegarde incompatible.");

            var packs = Path.Combine(archive, "Packs");
            var files = new List<(string Source, string Target)>();
            if (Directory.Exists(packs))
            {
                foreach (var manifest in Directory.GetFiles(packs, "pack.json", SearchOption.AllDirectories))
                {
                    var pack = JsonSerializer.Deserialize<CursorPack>(File.ReadAllText(manifest), ReadOptions);
                    if (pack is null || string.IsNullOrWhiteSpace(pack.Name) || pack.Cursors is null ||
                        pack.Cursors.Values.Any(value => value is null))
                        throw new InvalidDataException($"Manifeste invalide : {manifest}");
                }
                foreach (var file in Directory.GetFiles(packs, "*", SearchOption.AllDirectories))
                    files.Add((file, Path.Combine(AppPaths.PacksRoot, Path.GetRelativePath(packs, file))));
            }
            var settings = Path.Combine(archive, "settings.json");
            if (File.Exists(settings))
            {
                var restoredSettings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(settings), ReadOptions)
                    ?? throw new InvalidDataException("Paramètres invalides.");
                if (typeof(AppSettings).GetProperties().Any(p => p.PropertyType == typeof(string) && p.GetValue(restoredSettings) is null))
                    throw new InvalidDataException("Un paramètre texte contient une valeur nulle.");
                files.Add((settings, AppPaths.SettingsFile));
            }
            var backup = Path.Combine(archive, "cursor-backup.json");
            if (File.Exists(backup))
            {
                RebaseSnapshot(backup, packs);
                files.Add((backup, AppPaths.BackupFile));
            }
            var current = Path.Combine(archive, "current-cursors.json");
            if (File.Exists(current))
            {
                RebaseSnapshot(current, packs);
                cursors.SaveBackup(previousCursors);
            }

            foreach (var (file, target) in files)
            {
                string? original = null;
                if (File.Exists(target))
                {
                    original = Path.Combine(rollback, Guid.NewGuid().ToString("N"));
                    File.Copy(target, original);
                }
                var missing = new Stack<string>();
                for (var dir = Path.GetDirectoryName(target); dir != null && !Directory.Exists(dir); dir = Path.GetDirectoryName(dir))
                    missing.Push(dir);
                while (missing.TryPop(out var dir))
                {
                    Directory.CreateDirectory(dir);
                    createdDirs.Push(dir);
                }
                AtomicFile.Write(target, next => File.Copy(file, next));
                journal.Push((target, original));
            }
            if (File.Exists(current))
            {
                registryStarted = true;
                cursors.RestoreBackup(current);
            }
        }
        catch (Exception failure)
        {
            var errors = new List<Exception> { failure };
            while (journal.TryPop(out var entry))
            {
                try
                {
                    if (entry.Original is null) File.Delete(entry.Target);
                    else AtomicFile.Write(entry.Target, p => File.Copy(entry.Original, p));
                }
                catch (Exception error) { errors.Add(error); }
            }
            while (createdDirs.TryPop(out var dir))
            {
                try { Directory.Delete(dir); }
                catch (Exception error) { errors.Add(error); }
            }
            if (registryStarted)
            {
                try { cursors.RestoreBackup(previousCursors); }
                catch (Exception error) { errors.Add(error); }
            }
            if (errors.Count == 1) throw;
            keepRollback = true;
            throw new AggregateException($"Restauration interrompue. Copies de récupération : {rollback}", errors);
        }
        finally { if (!keepRollback) TryDelete(temp); }
    }

    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    internal static void RebaseSnapshot(string path, string stagedPacks)
    {
        var snapshot = CursorSystemService.ReadBackup(path);
        foreach (var (role, value) in snapshot.Values.ToArray())
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            var expanded = Environment.ExpandEnvironmentVariables(value);
            if (!Path.IsPathFullyQualified(expanded)) continue;
            string? relative = null;
            if (!string.IsNullOrWhiteSpace(snapshot.PacksRoot))
            {
                var oldRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(snapshot.PacksRoot)) + Path.DirectorySeparatorChar;
                if (Path.GetFullPath(expanded).StartsWith(oldRoot, StringComparison.OrdinalIgnoreCase))
                    relative = Path.GetFullPath(expanded)[oldRoot.Length..];
            }
            else
            {
                // Older snapshots stored only absolute paths. Match the historical layouts.
                foreach (var marker in new[] { @"\CursorVault\Packs\", @"\Data\Packs\" })
                {
                    var index = expanded.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
                    if (index >= 0) { relative = expanded[(index + marker.Length)..]; break; }
                }
            }
            if (relative is null) continue;
            var target = Path.GetFullPath(Path.Combine(AppPaths.PacksRoot, relative));
            if (!target.StartsWith(AppPaths.PacksRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Chemin de curseur invalide.");
            if (!File.Exists(Path.Combine(stagedPacks, relative)) && !File.Exists(target))
                throw new FileNotFoundException($"Le curseur du rôle {role} est absent.", relative);
            snapshot.Values[role] = target;
        }
        snapshot.PacksRoot = AppPaths.PacksRoot;
        File.WriteAllText(path, JsonSerializer.Serialize(snapshot));
    }

    private static void ExtractSafely(string archivePath, string destination)
    {
        var root = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        using var archive = ZipFile.OpenRead(archivePath);
        foreach (var entry in archive.Entries)
        {
            var target = Path.GetFullPath(Path.Combine(destination, entry.FullName));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Sauvegarde refusée : chemin non autorisé.");
            if (string.IsNullOrEmpty(entry.Name)) { Directory.CreateDirectory(target); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, true);
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source)) File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), true);
        foreach (var dir in Directory.GetDirectories(source)) CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
    }

    private static void TryDelete(string path) { try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { } }
}
