using GubalLibrary;

namespace GubalDesktop;

internal sealed partial class MainWindow
{
    private const string CustomPackCode = "custom";
    private static string PackActionText(string? code) => UiText.Get(code == "en" ? "UseEnglish" : "InstallPack");

    private async Task SelectCustomPackAsync(CancellationToken cancel)
    {
        var folder = ShowPackDialog(CustomPackCode, settings.CustomPackFolder, null);
        if (folder is null) return;
        GameDetection.RequireClosed();
        var installer = new PackInstaller(store, store.Root);
        var result = await Task.Run(() => installer.InstallAsync(folder, cancel: cancel), cancel);
        if (!result.Success) throw new InvalidOperationException(result.Error);
        GameDetection.RequireClosed();
        cancel.ThrowIfCancellationRequested();
        var next = settings with { Language = CustomPackCode, CustomPackFolder = result.Path };
        store.Save(next);
        settings = next;
        chooseLanguage = false;
        languageChoice = null;
        disabledParts = [];
        updateStatus = UpdateStatus.NotDeclared;
        SetStatus(UiText.Get("PackReady"));
    }
}
