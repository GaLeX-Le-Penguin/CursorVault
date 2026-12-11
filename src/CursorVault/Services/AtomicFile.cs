using System;
using System.IO;

namespace CursorVault.Services;

internal static class AtomicFile
{
    internal static void Write(string destination, Action<string> write)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(destination))!;
        var temp = Path.Combine(parent, "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            write(temp);
            File.Move(temp, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    internal static void WriteText(string path, string content) =>
        Write(path, temp => File.WriteAllText(temp, content));
}
