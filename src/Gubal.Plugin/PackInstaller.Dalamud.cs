using Dalamud.Plugin.Services;

namespace GubalLibrary;

internal static class DalamudPackInstaller
{
    public static bool IsManaged(string folder) => File.Exists(Path.Combine(folder, PackRetirement.PluginMarker));

    public static bool CanInstall(string folder) => PackStorage.CanInstall(folder, PackRetirement.PluginMarker);

    public static PackInstaller Create(IPluginLog log, string configDirectory) =>
        new(new DalamudInstallLog(log), configDirectory);

    public static InstallResult? ActivatePending(this PackInstaller installer, Configuration config, string defaultStorage,
        Action<Configuration> save) =>
        installer.ActivatePending((path, source) =>
        {
            var previous = (config.LanguagePackPath, config.InstalledFrom, config.PackSource,
                config.PackStorageFolder, config.PendingPackStorageFolder, config.RetiredPackStorageFolders);
            try
            {
                config.LanguagePackPath = path;
                config.InstalledFrom = source;
                config.PackSource = source;
                config.PackStorageFolder = config.PendingPackStorageFolder ?? config.PackStorageFolder;
                config.PendingPackStorageFolder = null;
                var previousFolder = previous.PackStorageFolder ?? defaultStorage;
                if (!string.Equals(previousFolder, installer.StorageFolder, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(previous.LanguagePackPath, Path.Combine(previousFolder, "pack"), StringComparison.OrdinalIgnoreCase)
                    && KnownPacks.All.Any(pack => string.Equals(pack.Source, previous.InstalledFrom, StringComparison.OrdinalIgnoreCase)))
                {
                    config.RetiredPackStorageFolders = [.. previous.RetiredPackStorageFolders, previousFolder];
                }
                config.RetiredPackStorageFolders = config.RetiredPackStorageFolders
                    .Where(folder => !string.Equals(folder, installer.StorageFolder, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                save(config);
            }
            catch
            {
                (config.LanguagePackPath, config.InstalledFrom, config.PackSource,
                    config.PackStorageFolder, config.PendingPackStorageFolder, config.RetiredPackStorageFolders) = previous;
                throw;
            }
        });

    private sealed class DalamudInstallLog(IPluginLog log) : IPackInstallLog
    {
        public void Information(string message, params object[] values) => Diagnostics.Log(log, message, values);
        public void Warning(string message, params object[] values) => log.Warning(message, values);
        public void Warning(Exception error, string message, params object[] values) => log.Warning(error, message, values);
        public void Error(Exception error, string message, params object[] values) => log.Error(error, message, values);
    }
}
