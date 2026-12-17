using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace GubalLibrary;

internal static class PackRetirement
{
    public const string PluginMarker = ".gubal-library";

    public static void DeleteEmptyFile(string path)
    {
        var file = new FileInfo(path);
        if (file.Exists && file.Length == 0 && !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            file.Delete();
    }

    public static bool Remove(PackInstaller old, string activePack, IEnumerable<string> protectedFolders,
        bool includeShadow, Action ensureUnused, string? marker = null)
    {
        var storage = Path.TrimEndingDirectorySeparator(old.StorageFolder);
        if (!Path.IsPathFullyQualified(storage) || string.IsNullOrEmpty(Path.GetFileName(storage))) return false;
        if (!Directory.Exists(old.StorageFolder))
            return Directory.Exists(Path.GetPathRoot(old.StorageFolder));

        return old.RemoveRetiredPack(() =>
        {
            if (old.HasPending || !File.Exists(Path.Combine(activePack, PackManifest.FileName))) return false;
            var root = Resolve(old.StorageFolder);
            if (root.IndexOf(Path.DirectorySeparatorChar, 4) < 0) return false;
            var protectedPaths = protectedFolders.Where(Directory.Exists).Append(activePack).Select(Resolve).ToArray();
            string[] names = includeShadow ? ["sheets", "sheets.pending", "sheets.staging", "sheets.backup", "pack"] : ["pack"];
            var folders = names.Select(name => (Name: name, Path: Path.Combine(old.StorageFolder, name)))
                .Where(folder => Directory.Exists(folder.Path)).ToArray();
            foreach (var folder in folders)
            {
                var resolved = Resolve(folder.Path);
                if (!string.Equals(resolved, Path.Combine(root, folder.Name), StringComparison.OrdinalIgnoreCase)
                    || protectedPaths.Any(path => Overlaps(path, resolved)))
                    return false;
            }

            ensureUnused();
            foreach (var folder in folders) Directory.Delete(folder.Path, recursive: true);
            var ownershipFile = includeShadow ? PluginMarker : marker;
            if (ownershipFile is not null) DeleteEmptyFile(Path.Combine(storage, ownershipFile));
            return true;
        });
    }

    private static bool Overlaps(string a, string b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
        || a.StartsWith(b + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
        || b.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static string Resolve(string folder)
    {
        const uint openExisting = 3;
        const uint backupSemantics = 0x02000000;
        const uint volumeGuid = 1;
        using var handle = CreateFile(folder, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
            openExisting, backupSemantics, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var path = new StringBuilder(32768);
        var length = GetFinalPathNameByHandle(handle, path, (uint)path.Capacity, volumeGuid);
        if (length == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (length >= path.Capacity) throw new IOException("The resolved folder path is too long.");
        return path.ToString().TrimEnd(Path.DirectorySeparatorChar);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint size, uint flags);
}
