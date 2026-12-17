using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;

namespace GubalLibrary;

internal static class PackStorage
{
    public const string LockFile = "pack.install.lock";
    private const long MinimumReserve = 512L * 1024 * 1024;

    // Keep the download and unpacked files together, plus a reserve for allocation and other writes.
    public static long RequiredBytes(long download, long installed, bool downloaded = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(download);
        ArgumentOutOfRangeException.ThrowIfNegative(installed);
        var total = (decimal)download + installed;
        var reserve = Math.Max(MinimumReserve, decimal.Ceiling(total / 5));
        return (long)Math.Min(long.MaxValue, (downloaded ? installed : total) + reserve);
    }

    public static PackStorageStatus Check(string destination, long required)
    {
        var path = Path.GetFullPath(destination);
        try
        {
            var existing = path;
            while (!Directory.Exists(existing))
                existing = Path.GetDirectoryName(existing)
                    ?? throw new IOException("The installation drive is not available.");
            if (!Path.EndsInDirectorySeparator(existing)) existing += Path.DirectorySeparatorChar;
            if (!GetDiskFreeSpaceEx(existing, out var available, out _, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return new(path, required, (long)Math.Min(available, (ulong)long.MaxValue), null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return new(path, required, null, error.Message);
        }
    }

    public static PackStorageStatus? Check(string destination, PackManifest? manifest) =>
        manifest is { DownloadBytes: > 0, InstalledBytes: > 0 }
            ? Check(destination, RequiredBytes(manifest.DownloadBytes.Value, manifest.InstalledBytes.Value))
            : null;

    public static string InstallationFolder(string selectedFolder, string applicationFolder)
    {
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selectedFolder));
        return string.Equals(Path.GetFileName(folder), applicationFolder, StringComparison.OrdinalIgnoreCase)
            ? folder
            : Path.Combine(folder, applicationFolder);
    }

    public static string? NormalizeFolder(string input)
    {
        var path = input.Trim().Replace('/', '\\');
        if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
            return null;
        var invalid = Path.GetInvalidFileNameChars();
        if (path[3..].Split('\\').Any(part => part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(invalid) >= 0))
            return null;
        try
        {
            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            return Path.GetDirectoryName(folder) is null ? null : folder;
        }
        catch (Exception error) when (error is IOException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public static (PackManifest? Manifest, string? Error) ReadLocalPack(string folder, string invalid, string noPages)
    {
        if (folder.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return (null, invalid);
        var manifest = PackManifest.Read(folder).Manifest;
        if (string.IsNullOrWhiteSpace(manifest?.Language)) return (null, invalid);
        var pages = Path.Combine(folder, "exd");
        return Directory.Exists(pages) && Directory.EnumerateFiles(pages, "*.exd", SearchOption.AllDirectories).Any()
            ? (manifest, null) : (null, noPages);
    }

    public static bool CanInstall(string folder, string marker)
    {
        try
        {
            return !File.Exists(folder) && (!Directory.Exists(folder) || File.Exists(Path.Combine(folder, marker))
                || !Directory.EnumerateFileSystemEntries(folder).Any(entry =>
                    !string.Equals(Path.GetFileName(entry), LockFile, StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public static bool ClaimFolder(string folder, string marker)
    {
        var path = Path.Combine(folder, marker);
        if (File.Exists(path)) return false;
        if (!CanInstall(folder, marker)) throw new IOException("The installation folder is not empty.");
        using var file = File.Open(path, FileMode.CreateNew, FileAccess.Write);
        return true;
    }

    public static string FormatBytes(long? bytes) => bytes is not >= 0 ? "N/A"
        : bytes >= 1_000_000_000 ? (bytes.Value / 1_000_000_000d).ToString("0.##", CultureInfo.CurrentCulture) + " GB"
        : bytes >= 1_000_000 ? (bytes.Value / 1_000_000d).ToString("0.##", CultureInfo.CurrentCulture) + " MB"
        : bytes >= 1_000 ? (bytes.Value / 1_000d).ToString("0.##", CultureInfo.CurrentCulture) + " KB"
        : bytes.Value.ToString(CultureInfo.CurrentCulture) + " B";

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong available, out ulong total, out ulong free);
}

internal readonly record struct PackStorageStatus(string Path, long RequiredBytes, long? AvailableBytes, string? Error)
{
    public bool Insufficient => this.AvailableBytes is { } available && available < this.RequiredBytes;

    public void RequireSpace()
    {
        if (this.Insufficient)
            throw new PackInsufficientSpaceException(this);
    }
}

internal sealed class PackInsufficientSpaceException(PackStorageStatus status) : IOException(
    $"Not enough free space for '{status.Path}'. Required: {PackStorage.FormatBytes(status.RequiredBytes)}. "
    + $"Available: {PackStorage.FormatBytes(status.AvailableBytes)}. Includes download, extraction, and a safety reserve.")
{
    public PackStorageStatus Status { get; } = status;
}
