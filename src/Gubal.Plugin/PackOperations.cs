using CheapLoc;
using Dalamud.Plugin.Services;

namespace GubalLibrary;

// Workers perform I/O. Only Framework.Update applies results to configuration and UI state.
internal sealed class PackOperations : IDisposable
{
    private readonly PackInstaller installer;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly string gameDataRoot;
    private readonly string defaultStorage;
    private readonly CancellationTokenSource cancellation = new();
    private readonly Queue<Action> completed = new();
    private readonly List<Task> tasks = [];
    private readonly Dictionary<string, PackManifest?> published = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> fetching = new(StringComparer.OrdinalIgnoreCase);
    private PackStorageStatus? storage;
    private object? storageRequest;
    private readonly object gate = new();
    private volatile bool disposed;
    private InstallProgress progress = InstallProgress.Working("Starting");
    private InstallResult? automaticUpdateSpaceFailure;

    public PackOperations(PackInstaller installer, string? pendingFolder, IFramework framework, IPluginLog log, string gameDataRoot,
        string defaultStorage)
    {
        this.defaultStorage = defaultStorage;
        this.installer = installer;
        this.framework = framework;
        this.log = log;
        this.gameDataRoot = gameDataRoot;
        var pendingInstaller = pendingFolder is null ? installer : DalamudPackInstaller.Create(log, pendingFolder);
        this.HasPending = pendingInstaller.HasPending;
        this.PendingSource = pendingInstaller.ReadPendingSource();
        this.StorageFolder = this.HasPending ? pendingInstaller.StorageFolder : installer.StorageFolder;
        framework.Update += this.ApplyResults;
    }

    public string InstalledPath => this.installer.InstalledPath;
    public string StorageFolder { get; private set; }
    public bool Installing { get; private set; }
    public bool HasPending { get; private set; }
    public bool AutomaticUpdateNeedsSpace => this.automaticUpdateSpaceFailure is not null;
    public string? PendingSource { get; private set; }
    public string? InstallingSource { get; private set; }
    public InstallProgress Progress { get { lock (this.gate) return this.progress; } }
    public string? UpdateSpaceNotice => this.automaticUpdateSpaceFailure switch
    {
        null => null,
        { DiskSpace: { AvailableBytes: { } available } space } => string.Format(
            Loc.Localize("Update.InsufficientDiskSpaceDetails",
                "Could not install the language pack update. Not enough free disk space. Required: {0}. Available: {1}."),
            PackStorage.FormatBytes(space.RequiredBytes), PackStorage.FormatBytes(available)),
        _ => Loc.Localize("Update.InsufficientDiskSpace", "Could not install the language pack update. Not enough free disk space."),
    };
    public string PendingRestartNotice
    {
        get
        {
            var name = KnownPacks.All.FirstOrDefault(pack => pack.Source is not null
                && string.Equals(pack.Source, this.PendingSource, StringComparison.OrdinalIgnoreCase)).Name;
            return name is not null
                ? string.Format(Loc.Localize("Restart.PackReady", "The {0} language pack is ready. Restart FFXIV to apply it."), name)
                : Loc.Localize("Restart.LocalPackReady", "The language pack is ready. Restart FFXIV to apply it.");
        }
    }

    public void Install(string source, Configuration config, Action<Configuration> save,
        Action notice, Action<InstallResult> finished, PackManifest? automaticUpdate = null,
        string? storageFolder = null, PackManifest? expectedManifest = null)
    {
        if (this.Installing || this.disposed) return;
        this.Installing = true;
        this.InstallingSource = source;
        this.automaticUpdateSpaceFailure = null;
        lock (this.gate) this.progress = InstallProgress.Working("Starting");
        var report = new InstallReporter(value => { lock (this.gate) this.progress = value; });
        var disabledSheets = new HashSet<string>(config.DisabledSheets, config.DisabledSheets.Comparer);
        var shadowLabel = Loc.Localize("Install.PreparingShadow", "Preparing shared translation");
        var pack = KnownPacks.All.FirstOrDefault(pack => string.Equals(pack.Source, source, StringComparison.OrdinalIgnoreCase));
        this.published.TryGetValue(pack.Code ?? string.Empty, out var manifest);
        var folder = PackInstaller.IsRemote(source) ? storageFolder ?? this.StorageFolder : this.installer.StorageFolder;
        var target = string.Equals(folder, this.installer.StorageFolder, StringComparison.OrdinalIgnoreCase)
            ? this.installer : DalamudPackInstaller.Create(this.log, folder);
        this.Run(cancel => target.InstallAsync(source, report, cancel, prepareForRestart: true,
            expectedManifest: automaticUpdate ?? expectedManifest ?? manifest, automaticUpdate: automaticUpdate is not null,
            preparePending: (working, destination, packManifest, token) =>
            {
                report.Report(InstallProgress.Working(shadowLabel));
                return GubalLumina.Prepare(this.gameDataRoot, GubalLumina.Folder(folder), working, destination, packManifest,
                    disabledSheets, this.log, token);
            }, storageMarker: this.IsConfigured(folder) ? null : PackRetirement.PluginMarker), result =>
        {
            try
            {
                if (!result.Success && !result.FailureLogged)
                    this.log.Error("Could not install the language pack: {Error}", result.Error ?? "Unknown installation error.");
                if (result.Success)
                {
                    this.HasPending = true;
                    this.PendingSource = source;
                    this.StorageFolder = folder;
                    if (automaticUpdate is null)
                    {
                        config.PackSource = source;
                        if (!PackInstaller.IsRemote(source)) config.OwnPackFolder = source;
                        config.ServeLanguagePack = true;
                        config.PendingPackStorageFolder = target == this.installer ? null : folder;
                        save(config);
                    }
                }
                if (automaticUpdate is not null && result.InsufficientSpace)
                    this.automaticUpdateSpaceFailure = result;
                if (result.Success || this.AutomaticUpdateNeedsSpace)
                    notice();
                finished(result);
            }
            catch (Exception error)
            {
                this.log.Error(error, "Could not apply the pack installation result.");
                finished(InstallResult.Failed(error.Message));
            }
            finally
            {
                this.ResetStorage();
                this.Installing = false;
                this.InstallingSource = null;
            }
        }, InstallResult.Failed("The pack installation failed. See the plugin log."));
    }

    private bool IsConfigured(string folder) =>
        string.Equals(folder, this.defaultStorage, StringComparison.OrdinalIgnoreCase)
        || string.Equals(folder, this.installer.StorageFolder, StringComparison.OrdinalIgnoreCase);

    private PackStorageStatus? CheckDestination(string folder, PackManifest? manifest) =>
        this.IsConfigured(folder) || DalamudPackInstaller.CanInstall(folder)
            ? PackStorage.Check(folder, manifest) ?? PackStorage.Check(folder, 0) : null;

    public void CheckFolder(string folder, PackManifest? manifest, Action<PackStorageStatus?> finished) =>
        this.Run(_ => Task.FromResult(this.CheckDestination(folder, manifest)), finished, null);

    public void CheckCustomFolder(string folder, Action<PackManifest?, string?> finished)
    {
        var invalid = Loc.Localize("Install.InvalidLocal", "Select a folder with a valid gubal-manifest.json file.");
        var missing = Loc.Localize("Setup.OwnNoFolder", "No folder at '{0}'.");
        var noPages = Loc.Localize("Install.NoPages", "This pack has no translation pages.");
        var managed = Loc.Localize("Install.ManagedPack", "This folder contains the installed language pack. Choose a local pack.");
        this.Run(_ => Task.FromResult(Read()), result => finished(result.Manifest, result.Error), (null, invalid));

        (PackManifest? Manifest, string? Error) Read()
        {
            try
            {
                if (!Directory.Exists(folder)) return (null, string.Format(missing, folder));
                if (string.Equals(folder, this.installer.InstalledPath, StringComparison.OrdinalIgnoreCase))
                    return (null, managed);
                return PackStorage.ReadLocalPack(folder, invalid, noPages);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return (null, ex.Message);
            }
        }
    }

    public void CheckInstallation(string source, string folder, PackManifest? manifest,
        Action<PackManifest?, PackStorageStatus?> finished)
    {
        var pack = KnownPacks.All.FirstOrDefault(pack => string.Equals(pack.Source, source, StringComparison.OrdinalIgnoreCase));
        this.Run(async cancel =>
        {
            if (manifest is not { DownloadBytes: > 0, InstalledBytes: > 0 } && pack.ManifestUrl is { } url)
                manifest = await this.installer.FetchManifestAsync(url, cancel).ConfigureAwait(false) ?? manifest;
            return (manifest, this.CheckDestination(folder, manifest));
        }, result => finished(result.Item1, result.Item2), (manifest, (PackStorageStatus?)null));
    }

    public void Check(PackManifest? manifest, string? gameVersion, Action<UpdateStatus> finished) =>
        this.Run(cancel => this.installer.CheckForUpdateAsync(manifest, cancel, gameVersion), finished,
            UpdateStatus.Unreachable("The update check failed. See the plugin log."));

    public void RemoveRetiredPacks(Configuration config, Action<Configuration> save)
    {
        var retired = config.RetiredPackStorageFolders.ToArray();
        if (retired.Length == 0) return;
        var activePack = config.LanguagePackPath;
        var protectedFolders = new[] { this.installer.StorageFolder, config.OwnPackFolder };
        this.Run(cancel => Task.FromResult(retired.TakeWhile(_ => !cancel.IsCancellationRequested)
            .Where(folder => DalamudPackInstaller.IsManaged(folder)
                || string.Equals(Path.TrimEndingDirectorySeparator(folder), Path.TrimEndingDirectorySeparator(this.defaultStorage),
                    StringComparison.OrdinalIgnoreCase))
            .Where(folder => PackRetirement.Remove(DalamudPackInstaller.Create(this.log, folder), activePack, protectedFolders,
                includeShadow: true, ensureUnused: EnsureNoOtherGame)).ToArray()), removed =>
        {
            if (removed.Length == 0) return;
            config.RetiredPackStorageFolders.RemoveAll(folder => removed.Contains(folder, StringComparer.OrdinalIgnoreCase));
            save(config);
        }, Array.Empty<string>());
    }

    private static void EnsureNoOtherGame()
    {
        var games = System.Diagnostics.Process.GetProcessesByName("ffxiv_dx11");
        try
        {
            if (games.Any(game => game.Id != Environment.ProcessId))
                throw new InvalidOperationException("Another FFXIV client is running.");
        }
        finally
        {
            foreach (var game in games) game.Dispose();
        }
    }

    public (PackManifest? Manifest, bool Loading) Published(KnownPack pack)
    {
        if (this.published.TryGetValue(pack.Code, out var manifest)) return (manifest, false);
        if (pack.ManifestUrl is not { } url || this.disposed) return (null, false);
        if (this.fetching.Add(pack.Code))
            this.Run(cancel => this.installer.FetchManifestAsync(url, cancel),
                result => this.published[pack.Code] = result, (PackManifest?)null);
        return (null, true);
    }

    public void ResetStorage()
    {
        this.storage = null;
        this.storageRequest = null;
    }

    public PackStorageStatus? Storage(PackManifest? manifest)
    {
        if (manifest is not { DownloadBytes: > 0, InstalledBytes: > 0 }) return null;
        var required = PackStorage.RequiredBytes(manifest.DownloadBytes.Value, manifest.InstalledBytes.Value);
        if (this.storage is { } cached) return cached with { RequiredBytes = required };
        if (this.storageRequest is not null) return null;
        var folder = this.StorageFolder;
        var request = this.storageRequest = new object();
        this.Run(_ => Task.FromResult(PackStorage.Check(folder, required)), result =>
        {
            if (!ReferenceEquals(request, this.storageRequest)) return;
            this.storage = result;
            this.storageRequest = null;
        }, new PackStorageStatus(folder, required, null, "Could not check free disk space."));
        return null;
    }

    private void Run<T>(Func<CancellationToken, Task<T>> work, Action<T> apply, T failure)
    {
        lock (this.gate)
        {
            if (this.disposed) return;
            var token = this.cancellation.Token;
            this.tasks.RemoveAll(task => task.IsCompleted);
            this.tasks.Add(Task.Run(async () =>
            {
                var result = failure;
                try { result = await work(token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception error) { this.log.Error(error, "A pack operation failed."); }
                lock (this.gate)
                {
                    if (!this.disposed) this.completed.Enqueue(() => apply(result));
                }
            }));
        }
    }

    private void ApplyResults(IFramework _)
    {
        lock (this.gate)
        {
            if (this.disposed) return;
            while (this.completed.TryDequeue(out var apply))
            {
                try { apply(); }
                catch (Exception error) { this.log.Error(error, "Could not apply a pack operation result."); }
            }
        }
    }

    public void Dispose()
    {
        Task[] pending;
        lock (this.gate)
        {
            if (this.disposed) return;
            this.disposed = true;
            this.completed.Clear();
            pending = this.tasks.ToArray();
        }
        this.framework.Update -= this.ApplyResults;
        this.cancellation.Cancel();
        _ = Task.WhenAll(pending).ContinueWith(_ => this.cancellation.Dispose(), TaskScheduler.Default);
    }

    private sealed class InstallReporter(Action<InstallProgress> report) : IProgress<InstallProgress>
    {
        public void Report(InstallProgress value) => report(value);
    }
}
