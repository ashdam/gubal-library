using GubalLibrary;

namespace GubalDesktop;

internal sealed partial class MainWindow
{
    private static bool IsLegacyPack(string folder, string code) =>
        string.Equals(Path.GetFileName(folder), code, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Path.GetFileName(Path.GetDirectoryName(folder)), "packs", StringComparison.OrdinalIgnoreCase)
        && File.Exists(Path.Combine(folder, "pack", PackManifest.FileName));

    private async Task RemoveRetiredPacksAsync(CancellationToken cancel)
    {
        if (settings.RetiredPackFolders is not { Count: > 0 } retired || PackFolder is not { } activePack) return;
        var protectedFolders = KnownPacks.All.Select(pack => store.LanguageFolder(pack.Code, PackStorageFolder(pack.Code)))
            .Append(settings.CustomPackFolder).ToArray();
        var remaining = await Task.Run(() => retired.Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(folder => cancel.IsCancellationRequested || !RemoveDesktopPack(folder)).ToList(), cancel);
        if (remaining.Count == retired.Count) return;
        var next = settings with { RetiredPackFolders = remaining };
        try
        {
            store.Save(next);
            settings = next;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            store.Warning(error, "Could not save the pending pack cleanup.");
        }

        bool RemoveDesktopPack(string folder)
        {
            var marker = KnownPacks.All.Select(pack => DesktopStore.Marker(pack.Code))
                .FirstOrDefault(name => File.Exists(Path.Combine(folder, name)));
            var legacy = KnownPacks.All.Any(pack => IsLegacyPack(folder, pack.Code));
            return (legacy || marker is not null) && PackRetirement.Remove(new PackInstaller(store, folder), activePack,
                protectedFolders, includeShadow: false, ensureUnused: GameDetection.RequireClosed, marker: marker);
        }
    }

    private Task ChangeActivePackFolderAsync(CancellationToken cancel) =>
        InstallAsync(cancel, interactive: true, language: settings.Language, relocate: true);
}
