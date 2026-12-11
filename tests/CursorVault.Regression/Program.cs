using System.IO.Compression;
using System.Text.Json;
using CursorVault.Models;
using CursorVault.Services;

var sandbox = Directory.CreateTempSubdirectory("CursorVault-regression-").FullName;
try
{
    AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", sandbox + Path.DirectorySeparatorChar);
    Check(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar) == sandbox, "isolated base");
    File.WriteAllText(Path.Combine(sandbox, "portable.flag"), "");
    Check(AppPaths.DataRoot == Path.Combine(sandbox, "Data"), "isolated portable mode");
    AppPaths.Ensure();
    var packs = new PackService();

    var variants = Path.Combine(sandbox, "variants");
    foreach (var name in new[] { "Dark", "Light" })
    {
        var dir = Directory.CreateDirectory(Path.Combine(variants, name)).FullName;
        File.WriteAllBytes(Path.Combine(dir, "arrow.cur"), new byte[] { 0, 0, 2, 0, 1, 0 });
    }
    var zip = Path.Combine(sandbox, "variants.zip");
    ZipFile.CreateFromDirectory(variants, zip);
    var imported = packs.ImportArchive(zip);
    Check(imported.Select(p => p.Name).Order().SequenceEqual(new[] { "Dark", "Light" }), "both ZIP variants");

    var first = imported[0];
    var next = imported[1];
    var active = new Dictionary<string, string> {
        ["Arrow"] = Path.Combine(first.FolderPath, "arrow.cur"),
        ["Hand"] = Path.Combine(sandbox, "external.cur")
    };
    Expect<InvalidOperationException>(() => CursorSystemService.PlanPackRemoval(first, null, active));
    var changes = CursorSystemService.PlanPackRemoval(first, next, active);
    Check(changes.Count == 1 && changes["Arrow"] == Path.Combine(next.FolderPath, "arrow.cur")
        && File.Exists(changes["Arrow"]), "mixed theme replacement");

    var manifest = Path.Combine(first.FolderPath, "pack.json");
    var stamp = new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc);
    File.SetLastWriteTimeUtc(manifest, stamp);
    packs.LoadPacks();
    Check(File.GetLastWriteTimeUtc(manifest) == stamp, "read-only library load");
    var broken = Directory.CreateDirectory(Path.Combine(AppPaths.PacksRoot, "broken")).FullName;
    File.WriteAllText(Path.Combine(broken, "pack.json"), "{");
    Check(packs.LoadPacks().Count == 2 && packs.LoadErrors.Single().Contains(broken), "invalid manifest diagnostic");

    var hash = packs.ComputePackFingerprint(first);
    Check(hash == packs.ComputePackFingerprint(first), "repeat fingerprint");
    using (var stream = File.Open(active["Arrow"], FileMode.Append)) stream.WriteByte(1);
    Check(hash != packs.ComputePackFingerprint(first), "fingerprint invalidation");

    File.WriteAllText(zip, "previous archive");
    Expect<IOException>(() => AtomicFile.Write(zip, temp => {
        File.WriteAllText(temp, "partial"); throw new IOException("write failed");
    }));
    Check(File.ReadAllText(zip) == "previous archive", "failed export preserves previous archive");

    var staged = Directory.CreateDirectory(Path.Combine(sandbox, "staged")).FullName;
    var oldRoot = Path.Combine(sandbox, "another-user", "CursorVault", "Packs");
    var relative = Path.Combine(first.Id, "arrow.cur");
    var snapshot = Path.Combine(staged, "snapshot.json");
    foreach (var legacy in new[] { true, false })
    {
        File.WriteAllText(snapshot, JsonSerializer.Serialize(new {
            PacksRoot = legacy ? null : oldRoot,
            Values = new { Arrow = Path.Combine(oldRoot, relative), Hand = active["Hand"] }
        }));
        BackupService.RebaseSnapshot(snapshot, staged);
        var values = CursorSystemService.ReadBackup(snapshot).Values;
        Check(values["Arrow"] == active["Arrow"] && values["Hand"] == active["Hand"], "portable backup paths");
    }

    var restore = Directory.CreateDirectory(Path.Combine(sandbox, "restore")).FullName;
    File.WriteAllText(Path.Combine(restore, "backup.json"), """{"format":1,"app":"CursorVault"}""");
    File.WriteAllText(Path.Combine(restore, "settings.json"), "{}");
    File.WriteAllText(Path.Combine(restore, "current-cursors.json"), "{");
    File.WriteAllText(AppPaths.SettingsFile, """{"Theme":"Dark"}""");
    var archive = Path.Combine(sandbox, "restore.cvb");
    ZipFile.CreateFromDirectory(restore, archive);
    Expect<JsonException>(() => new BackupService().Import(archive));
    Check(File.ReadAllText(AppPaths.SettingsFile).Contains("Dark"), "invalid restore leaves settings intact");

    File.Delete(Path.Combine(restore, "current-cursors.json"));
    var restoredPack = Directory.CreateDirectory(Path.Combine(restore, "Packs", "New")).FullName;
    File.WriteAllText(Path.Combine(restoredPack, "pack.json"), "{}");
    File.Delete(archive);
    ZipFile.CreateFromDirectory(restore, archive);
    using (File.Open(AppPaths.SettingsFile, FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        try { new BackupService().Import(archive); throw new InvalidOperationException("Expected a locked destination"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
    Check(!Directory.Exists(Path.Combine(AppPaths.PacksRoot, "New")), "partial restore rolls back new pack");
    new BackupService().Import(archive);
    Check(File.ReadAllText(AppPaths.SettingsFile) == "{}", "valid restore commits");

    var local = Path.Combine(sandbox, "local");
    PortableModeService.RequestMode(false);
    File.WriteAllText(Path.Combine(AppPaths.DataRoot, "last-change"), "latest");
    PortableModeService.CompletePendingMigration(local);
    Check(File.ReadAllText(Path.Combine(local, "last-change")) == "latest"
        && !File.Exists(AppPaths.PortableFlag), "migration includes changes made before restart");
    Console.WriteLine("All CursorVault regression checks passed.");
}
finally { Directory.Delete(sandbox, true); }

static void Check(bool success, string scenario)
{
    if (!success) throw new InvalidOperationException(scenario);
}

static void Expect<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}");
}
