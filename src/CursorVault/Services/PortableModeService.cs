using System;
using System.IO;

namespace CursorVault.Services;

public static class PortableModeService
{
    public static bool IsPortable => AppPaths.IsPortable;

    private static string Pending => Path.Combine(AppContext.BaseDirectory, "portable.pending");

    public static bool RequestedMode => File.Exists(Pending) ? File.ReadAllText(Pending) == "portable" : AppPaths.IsPortable;

    public static void RequestMode(bool portable)
    {
        if (portable == AppPaths.IsPortable)
            File.Delete(Pending);
        else
            AtomicFile.WriteText(Pending, portable ? "portable" : "local");
    }

    public static void CompletePendingMigration() =>
        CompletePendingMigration(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CursorVault"));

    internal static void CompletePendingMigration(string local)
    {
        if (!File.Exists(Pending)) return;
        var portable = File.ReadAllText(Pending) switch
        {
            "portable" => true,
            "local" => false,
            _ => throw new InvalidDataException("Mode de migration inconnu.")
        };
        var flag = Path.Combine(AppContext.BaseDirectory, "portable.flag");
        if (File.Exists(flag) != portable)
        {
            var external = Path.Combine(AppContext.BaseDirectory, "Data");
            var source = portable ? local : external;
            var target = portable ? external : local;
            if (Directory.Exists(source)) CopyDirectory(source, target);
            Directory.CreateDirectory(target);
            if (portable) AtomicFile.WriteText(flag, "CursorVault portable mode");
            else File.Delete(flag);
        }
        File.Delete(Pending);
    }

    private static void CopyDirectory(string source, string destination)
    {
        if (Path.GetFullPath(source).Equals(Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase)) return;
        if (Path.GetFullPath(destination).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(source)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Le dossier de destination se trouve dans le dossier source.");
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
            AtomicFile.Write(Path.Combine(destination, Path.GetFileName(file)), temp => File.Copy(file, temp));
        foreach (var dir in Directory.GetDirectories(source))
            CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
    }
}
