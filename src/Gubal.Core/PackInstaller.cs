using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;

namespace GubalLibrary;

internal sealed class PackInstaller
{
    private const string InstalledFolder = "pack";

    private const string StagingFolder = "pack.staging";
    private const string BackupFolder = "pack.backup";
    private const string PendingFolder = "pack.pending";
    private const string PendingBackupFolder = "pack.pending.backup";
    private const string PendingFile = "gubal-pending-install.json";

    private const string DownloadFile = "pack.download.zip";
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int DiskFull = unchecked((int)0x80070070);
    private const int HandleDiskFull = unchecked((int)0x80070027);

    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan ManifestTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan LockRetryDelay = TimeSpan.FromSeconds(5);

    private readonly IPackInstallLog log;
    private readonly string configDirectory;

    public PackInstaller(IPackInstallLog log, string configDirectory)
    {
        this.log = log;
        this.configDirectory = configDirectory;
    }

    public string InstalledPath => Path.Combine(this.configDirectory, InstalledFolder);
    public string StorageFolder => this.configDirectory;

    public bool RemoveRetiredPack(Func<bool> remove)
    {
        try
        {
            string lockPath;
            using (var installLock = this.LockInstallation(null, CancellationToken.None))
            {
                if (!remove()) return false;
                lockPath = installLock.Name;
            }
            try { PackRetirement.DeleteEmptyFile(lockPath); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                this.log.Warning(error, "Could not delete the unused installation lock.");
            }
            this.log.Information("Removed the previous pack from {Folder}.", this.configDirectory);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            this.log.Warning(error, "Could not remove the previous pack from {Folder}.", this.configDirectory);
            return false;
        }
    }

    public static bool IsRemote(string source) =>
        Uri.TryCreate(source.Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    private static bool IsArchive(string source) =>
        source.Trim().EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

    public bool HasPending => File.Exists(Path.Combine(this.configDirectory, PendingFolder, PendingFile))
        || File.Exists(Path.Combine(this.configDirectory, PendingBackupFolder, PendingFile))
        || File.Exists(Path.Combine(this.InstalledPath, PendingFile));

    public string? ReadPendingSource()
    {
        try
        {
            foreach (var folder in new[] { PendingFolder, PendingBackupFolder, InstalledFolder })
            {
                var path = Path.Combine(this.configDirectory, folder, PendingFile);
                if (File.Exists(path))
                    return JsonSerializer.Deserialize<PendingPack>(File.ReadAllText(path))?.Source;
            }
        }
        catch (Exception error) { this.log.Warning(error, "Could not read the pending pack selection."); }
        return null;
    }

    public async Task<InstallResult> InstallAsync(string source, IProgress<InstallProgress>? progress = null,
        CancellationToken cancel = default, bool prepareForRestart = false, PackManifest? expectedManifest = null,
        bool automaticUpdate = false, Func<string, string, PackManifest, CancellationToken, Action?>? preparePending = null,
        string? storageMarker = null, Action? ensureCanActivate = null, Action? saveSelection = null)
    {
        source = source.Trim();
        if (source.Length == 0) return InstallResult.Failed("Nothing to install.");
        var createdFolder = false;
        var createdLock = false;
        var claimed = false;
        var completed = false;
        FileStream? installLock = null;
        Action? discardPreparation = null;
        try
        {
            if (!IsRemote(source)) this.RequireExternalSource(source);
            createdFolder = !Directory.Exists(this.configDirectory);
            Directory.CreateDirectory(this.configDirectory);
            createdLock = !File.Exists(Path.Combine(this.configDirectory, PackStorage.LockFile));
            installLock = this.LockInstallation(automaticUpdate ? "automatic update" : null, cancel);
            claimed = storageMarker is not null && PackStorage.ClaimFolder(this.configDirectory, storageMarker);
            prepareForRestart |= saveSelection is not null;
            var destination = Path.Combine(this.configDirectory, prepareForRestart ? PendingFolder : InstalledFolder);
            var backup = Path.Combine(this.configDirectory, prepareForRestart ? PendingBackupFolder : BackupFolder);
            RecoverDirectory(destination, backup);
            var staging = Path.Combine(this.configDirectory, StagingFolder);
            var download = Path.Combine(this.configDirectory, DownloadFile);
            DeleteIfPresent(staging);
            try
            {
                InstallResult result;
                string root;
                var custom = !IsRemote(source) && !IsArchive(source);
                if (custom)
                {
                    result = this.Adopt(Path.GetFullPath(source));
                    if (!result.Success) return result;
                    if (!prepareForRestart)
                    {
                        completed = true;
                        return result;
                    }
                    root = staging;
                    Directory.CreateDirectory(root);
                }
                else
                {
                    if (IsRemote(source))
                    {
                        DeleteFileIfPresent(download);
                        var pack = KnownPacks.All.FirstOrDefault(pack => string.Equals(pack.Source, source, StringComparison.OrdinalIgnoreCase));
                        if (expectedManifest is null && pack.ManifestUrl is { } manifestUrl)
                            expectedManifest = await this.FetchManifestAsync(manifestUrl, cancel).ConfigureAwait(false);
                        if (expectedManifest is { DownloadBytes: > 0, InstalledBytes: > 0 })
                            PackStorage.Check(staging, PackStorage.RequiredBytes(expectedManifest.DownloadBytes.Value,
                                expectedManifest.InstalledBytes.Value)).RequireSpace();
                    }
                    if (IsRemote(source)) await FileOperationDiagnostics.RunAsync("download", "download-archive", download,
                        () => this.DownloadAsync(source, progress, cancel)).ConfigureAwait(false);
                    else download = source;
                    if (!File.Exists(download)) return InstallResult.Failed($"No archive at '{source}'.");
                    Extract(download, staging, progress, cancel);
                    progress?.Report(InstallProgress.Working("Checking the pack"));
                    result = ValidateArchive(staging);
                    if (!result.Success) return result;
                    if (automaticUpdate && (string.IsNullOrWhiteSpace(expectedManifest?.GameVersion)
                        || !string.Equals(result.Manifest?.GameVersion, expectedManifest.GameVersion, StringComparison.Ordinal)))
                        return InstallResult.Failed("The downloaded update is for a different or unknown game version.");
                    root = result.Path;
                }
                cancel.ThrowIfCancellationRequested();
                if (prepareForRestart)
                {
                    discardPreparation = preparePending?.Invoke(result.Path, custom ? result.Path : this.InstalledPath, result.Manifest!, cancel);
                    cancel.ThrowIfCancellationRequested();
                    FileOperationDiagnostics.Run("write-pending-selection", "pending-pack", Path.Combine(root, PendingFile),
                        () => File.WriteAllText(Path.Combine(root, PendingFile),
                            JsonSerializer.Serialize(new PendingPack(source, custom ? result.Path : null))));
                }
                else DeleteFileIfPresent(Path.Combine(root, PendingFile));
                this.ReplaceDirectory(root, destination, backup);
                if (saveSelection is not null)
                {
                    try
                    {
                        var activated = this.ActivateLocked((_, _) => saveSelection(), cancel, ensureCanActivate)
                            ?? throw new IOException("The prepared language pack is missing.");
                        completed = activated.Success;
                        return activated;
                    }
                    finally
                    {
                        if (!completed) TryRemove(() => DeleteIfPresent(destination));
                    }
                }
                completed = true;
                return InstallResult.Succeeded(custom ? result.Path : destination, result.Manifest!, !custom);
            }
            finally
            {
                TryRemove(() => DeleteIfPresent(staging));
                if (IsRemote(source)) TryRemove(() => DeleteFileIfPresent(download));
            }
        }
        catch (OperationCanceledException)
        {
            return InstallResult.Failed("The install was cancelled before activation.");
        }
        catch (Exception error)
        {
            var cause = error.GetBaseException();
            var space = (cause as PackInsufficientSpaceException)?.Status;
            var insufficientSpace = space is not null || cause.HResult is DiskFull or HandleDiskFull;
            if (insufficientSpace)
                this.log.Warning("Could not prepare the language pack. {Reason}", cause.Message);
            else
                this.log.Error(error, automaticUpdate ? "Could not prepare the automatic language pack update from {Source}."
                    : "Could not install the language pack from {Source}.", source);
            return InstallResult.Failed(error.Message) with
            {
                FailureLogged = true,
                InsufficientSpace = insufficientSpace,
                DiskSpace = space,
            };
        }
        finally
        {
            if (!completed && discardPreparation is not null) TryRemove(discardPreparation);
            if (!completed && claimed)
                TryRemove(() =>
                {
                    // Keep the marker if Windows prevented cleanup so the installer can retry.
                    var marker = Path.Combine(this.configDirectory, storageMarker!);
                    if (Directory.EnumerateFileSystemEntries(this.configDirectory).All(entry =>
                        string.Equals(entry, marker, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(entry, installLock!.Name, StringComparison.OrdinalIgnoreCase)))
                        PackRetirement.DeleteEmptyFile(marker);
                });
            installLock?.Dispose();
            if (!completed && createdLock && installLock is not null)
                TryRemove(() => PackRetirement.DeleteEmptyFile(installLock.Name));
            if (!completed && createdFolder)
                TryRemove(() => Directory.Delete(this.configDirectory, recursive: false));
        }
    }

    // Call only during game boot, before any resource hooks are installed.
    public InstallResult? ActivatePending(Action<string, string> applySelection, CancellationToken cancel = default,
        Action? ensureCanActivate = null)
    {
        try
        {
            var backup = Path.Combine(this.configDirectory, BackupFolder);
            var pendingBackup = Path.Combine(this.configDirectory, PendingBackupFolder);
            if (!Directory.Exists(backup) && !Directory.Exists(pendingBackup) && !this.HasPending)
                return null;

            using var installLock = this.LockInstallation("pending pack activation", cancel);
            return this.ActivateLocked(applySelection, cancel, ensureCanActivate);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            this.log.Error(error, "Could not activate the pending language pack.");
            return InstallResult.Failed(error.Message);
        }
    }

    private InstallResult? ActivateLocked(Action<string, string> applySelection, CancellationToken cancel,
        Action? ensureCanActivate)
    {
        var pending = Path.Combine(this.configDirectory, PendingFolder);
        var backup = Path.Combine(this.configDirectory, BackupFolder);
        var pendingBackup = Path.Combine(this.configDirectory, PendingBackupFolder);
        cancel.ThrowIfCancellationRequested();
        ensureCanActivate?.Invoke();
        RecoverDirectory(this.InstalledPath, backup);
        RecoverDirectory(pending, pendingBackup);
        // An interrupted activation can leave its selection record in the installed folder.
        var root = File.Exists(Path.Combine(pending, PendingFile)) ? pending : this.InstalledPath;
        var selectionPath = Path.Combine(root, PendingFile);
        if (!File.Exists(selectionPath)) return null;
        var selection = JsonSerializer.Deserialize<PendingPack>(FileOperationDiagnostics.Run(
            "read-pending-selection", "pending-pack", selectionPath, () => File.ReadAllText(selectionPath)))
            ?? throw new InvalidDataException("Invalid pending pack selection.");
        if (string.IsNullOrWhiteSpace(selection.Source))
            throw new InvalidDataException("The pending pack has no source.");
        if (selection.Folder is { } folder)
        {
            if (!Path.IsPathFullyQualified(folder))
                throw new InvalidDataException("The pending pack folder must be an absolute path.");
            this.RequireExternalSource(folder);
        }
        var result = selection.Folder is { } custom ? this.Adopt(custom) : ValidateArchive(root);
        if (!result.Success) return result;
        var activePath = selection.Folder ?? this.InstalledPath;
        void Apply()
        {
            applySelection(activePath, selection.Source);
        }
        if (selection.Folder is null && root != this.InstalledPath)
            this.ReplaceDirectory(root, this.InstalledPath, backup, Apply);
        else FileOperationDiagnostics.Run("activate-selection", "pack", activePath, Apply);
        // Retain the selection record until configuration has been saved.
        try { DeleteFileIfPresent(Path.Combine(selection.Folder is null ? this.InstalledPath : root, PendingFile)); }
        catch (Exception error) { this.log.Warning(error, "Could not remove the completed pack selection."); }
        if (root == pending) this.TryCleanup(pending);
        return InstallResult.Succeeded(activePath, result.Manifest!, selection.Folder is null);
    }

    private void RequireExternalSource(string source)
    {
        var path = Path.GetFullPath(source).TrimEnd(Path.DirectorySeparatorChar);
        foreach (var name in new[] { StagingFolder, BackupFolder, PendingFolder, PendingBackupFolder, DownloadFile })
        {
            var reserved = Path.GetFullPath(Path.Combine(this.configDirectory, name));
            if (path.Equals(reserved, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(reserved + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Select a pack outside the installation work folders.");
        }
    }

    private sealed record PendingPack(string Source, string? Folder);

    private static void Extract(
        string archivePath, string destination, IProgress<InstallProgress>? progress, CancellationToken cancel)
    {
        using var archive = FileOperationDiagnostics.Run("open-archive", "download-archive", archivePath,
            () => ZipFile.OpenRead(archivePath));

        long unpacked = 0;
        foreach (var entry in archive.Entries) unpacked = checked(unpacked + entry.Length);
        PackStorage.Check(destination, PackStorage.RequiredBytes(new FileInfo(archivePath).Length, unpacked,
            downloaded: true)).RequireSpace();

        var root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(destination);

        var total = archive.Entries.Count;
        var done = 0;

        foreach (var entry in archive.Entries)
        {
            cancel.ThrowIfCancellationRequested();

            done++;

            // A directory entry, which has no content and only needs to exist.
            if (entry.Name.Length == 0)
            {
                continue;
            }

            var target = Path.GetFullPath(Path.Combine(destination, entry.FullName));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"The archive tries to write outside the install folder ('{entry.FullName}'). Refusing it.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            FileOperationDiagnostics.Run("extract", "staging-pack", target,
                () => entry.ExtractToFile(target, overwrite: true));

            // Often enough to move, rarely enough not to spend the install marshalling reports.
            if (done % 200 == 0 || done == total)
            {
                progress?.Report(InstallProgress.Working("Unpacking", done, total));
            }
        }
    }

    private InstallResult Adopt(string folder)
    {
        var (manifest, error) = PackManifest.Read(folder);
        return manifest is null
            ? InstallResult.Failed(error ?? "That folder is not a language pack.")
            : InstallResult.Succeeded(folder, manifest, unpacked: false);
    }

    private static InstallResult ValidateArchive(string folder)
    {
        var root = folder;
        var (manifest, error) = PackManifest.Read(root);
        if (manifest is null)
        {
            var nested = Directory.GetDirectories(root);
            if (nested.Length != 1 || PackManifest.Read(nested[0]).Manifest is not { } inner)
                return InstallResult.Failed(error ?? "The archive has no pack manifest.");
            root = nested[0];
            manifest = inner;
        }
        return Directory.EnumerateFiles(root, "*.exd", SearchOption.AllDirectories).Any()
            ? InstallResult.Succeeded(root, manifest, true)
            : InstallResult.Failed("The archive holds a manifest but no pages.");
    }

    // Do not cancel between the folder swap and configuration commit.
    private void ReplaceDirectory(string source, string destination, string backup, Action? apply = null)
    {
        DeleteIfPresent(backup);
        var existed = Directory.Exists(destination);
        if (existed) FileOperationDiagnostics.Run("backup-pack", "pack", destination,
            () => Directory.Move(destination, backup));
        var moved = false;
        try
        {
            FileOperationDiagnostics.Run("activate-pack", "pack", destination,
                () => Directory.Move(source, destination));
            moved = true;
            if (apply is not null) FileOperationDiagnostics.Run("save-pack-selection", "pack", destination, apply);
        }
        catch
        {
            if (moved) FileOperationDiagnostics.Run("rollback-pack", "pack", destination,
                () => Directory.Move(destination, source));
            if (existed) FileOperationDiagnostics.Run("restore-backup", "backup-pack", backup,
                () => Directory.Move(backup, destination));
            throw;
        }
        this.TryCleanup(backup);
    }

    private async Task<string> DownloadAsync(
        string url, IProgress<InstallProgress>? progress, CancellationToken cancel)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(DownloadTimeout);
        cancel = deadline.Token;
        using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };

        var target = Path.Combine(this.configDirectory, DownloadFile);
        DeleteFileIfPresent(target);

        this.log.Information("Downloading a language pack from {Url}.", url);
        progress?.Report(InstallProgress.Working("Connecting"));

        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancel)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var total = response.Content.Headers.ContentLength;
        if (total is > 0)
            PackStorage.Check(this.configDirectory, PackStorage.RequiredBytes(total.Value, 0)).RequireSpace();

        await using (var http = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false))
        await using (var file = FileOperationDiagnostics.Run("create-download", "download-archive", target,
            () => File.Create(target)))
        {
            // Copied by hand rather than with CopyToAsync, only so the bytes can be counted.
            var buffer = new byte[81920];
            long received = 0;
            int read;

            while ((read = await http.ReadAsync(buffer, cancel).ConfigureAwait(false)) > 0)
            {
                await file.WriteAsync(buffer.AsMemory(0, read), cancel).ConfigureAwait(false);
                received += read;
                progress?.Report(InstallProgress.Downloading(received, total));
            }
        }

        RequireArchive(target, url);
        return target;
    }

    private static void RequireArchive(string file, string url)
    {
        Span<byte> magic = stackalloc byte[2];

        using (var stream = FileOperationDiagnostics.Run("check-archive", "download-archive", file,
            () => File.OpenRead(file)))
        {
            if (stream.Read(magic) == magic.Length && magic[0] == (byte)'P' && magic[1] == (byte)'K')
            {
                return;
            }
        }

        var size = new FileInfo(file).Length;
        DeleteFileIfPresent(file);

        throw new InvalidDataException(
            $"{url} did not return a zip file ({size:N0} bytes of something else, most likely a web "
            + "page). Share links from WeTransfer, Google Drive and Dropbox give you a page rather "
            + "than the file; you need an address that downloads the archive directly.");
    }

    public async Task<UpdateStatus> CheckForUpdateAsync(PackManifest? installed, CancellationToken cancel = default,
        string? runningGame = null)
    {
        if (installed?.UpdateUrl is not { Length: > 0 } updateUrl)
        {
            return UpdateStatus.NotDeclared;
        }

        if (!IsRemote(updateUrl))
        {
            return UpdateStatus.Unreachable($"'{updateUrl}' is not an http address.");
        }

        try
        {
            var published = await ReadManifestAsync(updateUrl, cancel).ConfigureAwait(false);

            if (published?.TranslationVersion is not { Length: > 0 } latest)
            {
                return UpdateStatus.Unreachable("what is published there is not a pack manifest.");
            }

            var targetsCurrentGame = !string.IsNullOrWhiteSpace(runningGame) &&
                string.Equals(published.GameVersion, runningGame, StringComparison.Ordinal) &&
                !string.Equals(installed.GameVersion, runningGame, StringComparison.Ordinal);
            return targetsCurrentGame || string.CompareOrdinal(latest, installed.TranslationVersion ?? string.Empty) > 0
                ? UpdateStatus.Available(published)
                : new UpdateStatus(UpdateState.UpToDate, published, null);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { throw; }
        catch (Exception e)
        {
            this.log.Warning(e, "Could not reach {Url} to check for a newer pack.", updateUrl);
            return UpdateStatus.Unreachable(e.Message);
        }
    }

    public async Task<PackManifest?> FetchManifestAsync(string url, CancellationToken cancel = default)
    {
        try
        {
            var manifest = await ReadManifestAsync(url, cancel).ConfigureAwait(false);
            return manifest?.TranslationVersion is { Length: > 0 } ? manifest : null;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { throw; }
        catch (Exception e)
        {
            this.log.Warning(e, "Could not read the manifest at {Url}.", url);
            return null;
        }
    }

    private static async Task<PackManifest?> ReadManifestAsync(string url, CancellationToken cancel)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(ManifestTimeout);
        cancel = deadline.Token;
        using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        await using var stream = await client.GetStreamAsync(url, cancel).ConfigureAwait(false);

        return await System.Text.Json.JsonSerializer
            .DeserializeAsync<PackManifest>(stream, cancellationToken: cancel).ConfigureAwait(false);
    }

    // The lock also prevents an unloading instance from sharing staging files with its replacement.
    private FileStream LockInstallation(string? retryContext, CancellationToken cancel)
    {
        const string operation = "acquire-install-lock";
        const string resource = "installation-lock";
        var path = Path.Combine(this.configDirectory, PackStorage.LockFile);
        FileStream Open() => new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        try
        {
            return FileOperationDiagnostics.Run(operation, resource, path, Open);
        }
        catch (IOException error) when (retryContext is not null && error.HResult == SharingViolation)
        {
            var owner = Task.Run(() => InstallLockOwner.Query(path));
            Task.Delay(LockRetryDelay, cancel).GetAwaiter().GetResult();
            var observed = owner.IsCompletedSuccessfully ? owner.Result : "indeterminate";
            var detail = $"During {retryContext}, Windows observed after the first failure: {observed}.";

            FileStream acquired;
            try
            {
                acquired = Open();
            }
            catch (Exception retryError) when (retryError is IOException or UnauthorizedAccessException)
            {
                FileOperationDiagnostics.Attach(retryError, operation, resource, path,
                    $"{detail} Lock retry failed.");
                throw;
            }

            try
            {
                this.log.Warning(error, $"{detail} Lock retry succeeded.");
                return acquired;
            }
            catch
            {
                acquired.Dispose();
                throw;
            }
        }
    }

    private static void RecoverDirectory(string destination, string backup)
    {
        if (!Directory.Exists(backup)) return;
        if (!Directory.Exists(destination)) FileOperationDiagnostics.Run("recover-backup", "backup-pack", backup,
            () => Directory.Move(backup, destination));
        else DeleteIfPresent(backup);
    }

    private static void TryRemove(Action remove)
    {
        try { remove(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    private void TryCleanup(string directory)
    {
        try { DeleteIfPresent(directory); }
        catch (Exception error) { this.log.Warning(error, "Could not remove pack staging or backup files."); }
    }

    private static string InstallationResource(string path) => Path.GetFileName(path) switch
    {
        DownloadFile => "download-archive",
        StagingFolder => "staging-pack",
        PendingFolder or PendingBackupFolder or PendingFile => "pending-pack",
        BackupFolder => "backup-pack",
        _ => "pack",
    };

    private static void DeleteIfPresent(string directory)
    {
        if (Directory.Exists(directory))
        {
            FileOperationDiagnostics.Run("remove-directory", InstallationResource(directory), directory,
                () => Directory.Delete(directory, recursive: true));
        }
    }

    private static void DeleteFileIfPresent(string file)
    {
        if (File.Exists(file))
        {
            FileOperationDiagnostics.Run("remove-file", InstallationResource(file), file, () => File.Delete(file));
        }
    }
}

internal readonly record struct InstallProgress(string Label, float? Fraction, string Detail)
{
    public static InstallProgress Working(string label) => new(label, null, string.Empty);

    public static InstallProgress Working(string label, int done, int total) =>
        new(label, total > 0 ? (float)done / total : null, $"{done:N0} / {total:N0} files");

    public static InstallProgress Downloading(long received, long? total)
    {
        var got = received / 1024d / 1024d;
        return total is > 0
            ? new("Downloading", (float)((double)received / total.Value), $"{got:N1} / {total.Value / 1024d / 1024d:N1} MB")
            : new("Downloading", null, $"{got:N1} MB");
    }
}

internal readonly record struct UpdateStatus(UpdateState State, PackManifest? Published, string? Error)
{
    public static readonly UpdateStatus NotDeclared = new(UpdateState.NotDeclared, null, null);

    public static readonly UpdateStatus UpToDate = new(UpdateState.UpToDate, null, null);

    public static UpdateStatus Available(PackManifest published) => new(UpdateState.Available, published, null);

    public static UpdateStatus Unreachable(string error) => new(UpdateState.Unreachable, null, error);
}

internal enum UpdateState
{
    Checking,

    NotDeclared,

    UpToDate,

    Available,

    Unreachable,
}

internal readonly record struct InstallResult(
    bool Success, string Path, PackManifest? Manifest, bool Unpacked, string? Error)
{
    public bool FailureLogged { get; init; }
    public bool InsufficientSpace { get; init; }
    public PackStorageStatus? DiskSpace { get; init; }

    public static InstallResult Succeeded(string path, PackManifest manifest, bool unpacked) =>
        new(true, path, manifest, unpacked, null);

    public static InstallResult Failed(string error) => new(false, string.Empty, null, false, error);
}
