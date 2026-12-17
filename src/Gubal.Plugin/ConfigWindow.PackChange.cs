using System.Numerics;
using CheapLoc;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;

namespace GubalLibrary;

internal sealed partial class ConfigWindow
{
    private sealed record PackChange(string? Source, string Name, PackManifest? Manifest, string? StorageFolder,
        PackStorageStatus? Space = null, string? FolderError = null)
    {
        public bool IsCustom => Source is not null && StorageFolder is null;
    }
    private PackChange? requestedPackChange;
    private bool openPackChange;
    private string installPath = string.Empty;
    private long? checkPathAt;
    private bool checkingPath;

    private static string SuggestedFolder(string? source)
    {
        var code = KnownPacks.All.FirstOrDefault(pack => SameSource(pack.Source, source)).Code;
        return code is null ? "GubalLibrary" : $"GubalLibrary-{code}";
    }

    private void RequestPackChange(string? source, string name, PackManifest? manifest = null, string? storageFolder = null)
    {
        if (source is not null && PackInstaller.IsRemote(source))
        {
            var folder = storageFolder ?? this.operations.StorageFolder;
            if (storageFolder is null && KnownPacks.All.Any(pack =>
                    string.Equals(Path.GetFileName(folder), SuggestedFolder(pack.Source), StringComparison.OrdinalIgnoreCase)))
                folder = Path.Combine(Path.GetDirectoryName(folder)!, SuggestedFolder(source));
            var request = new PackChange(source, name, manifest, folder);
            this.requestedPackChange = request;
            this.operations.CheckInstallation(source, folder, manifest, (published, space) =>
            {
                if (!ReferenceEquals(this.requestedPackChange, request)) return;
                this.OpenPackChange(request with { Manifest = published, Space = space });
            });
            return;
        }
        this.OpenPackChange(new(source, name, manifest, null));
    }

    private void OpenCustomPack(string? folder = null) =>
        this.OpenPackChange(new(folder ?? this.config.OwnPackFolder, Loc.Localize("Setup.LanguageOwn", "Custom"), null, null));

    private void OpenPackChange(PackChange request)
    {
        this.installPath = request.StorageFolder ?? request.Source ?? string.Empty;
        this.checkingPath = request.IsCustom && !string.IsNullOrWhiteSpace(this.installPath);
        this.checkPathAt = this.checkingPath ? Environment.TickCount64 : null;
        this.requestedPackChange = request;
        this.openPackChange = true;
    }

    private void BrowseForInstallFolder(PackChange request, bool returnToDialog = false)
    {
        var title = request.IsCustom ? Loc.Localize("Setup.PickerTitle", "Select the folder your language pack was built into")
            : Loc.Localize("Install.ChooseFolder", "Choose where to install the language pack");
        var start = request.IsCustom ? this.installPath : request.StorageFolder ?? this.operations.StorageFolder;
        this.fileDialogs.OpenFolderDialog(title, (confirmed, selected) =>
        {
            if (request.IsCustom)
            {
                this.OpenCustomPack(confirmed && !string.IsNullOrWhiteSpace(selected) ? selected : start);
                return;
            }
            var folder = confirmed && !string.IsNullOrWhiteSpace(selected)
                ? PackStorage.InstallationFolder(selected, SuggestedFolder(request.Source)) : null;
            if (folder is null || SameSource(start, folder))
            {
                if (returnToDialog) this.OpenPackChange(request);
                return;
            }
            this.RequestPackChange(request.Source, request.Name, request.Manifest, folder);
        }, Directory.Exists(start) ? start : Path.IsPathFullyQualified(start) ? Path.GetPathRoot(start) ?? string.Empty : string.Empty, isModal: true);
    }

    private void CheckEditedPath(PackChange request)
    {
        this.checkPathAt = null;
        this.checkingPath = false;
        var folder = PackStorage.NormalizeFolder(this.installPath);
        if (folder is null) return;
        this.checkingPath = true;
        if (request.IsCustom)
        {
            this.operations.CheckCustomFolder(folder, (manifest, error) =>
            {
                if (!ReferenceEquals(request, this.requestedPackChange)) return;
                this.checkingPath = false;
                this.requestedPackChange = request with { Source = folder, Manifest = manifest, FolderError = error };
            });
            return;
        }
        this.operations.CheckFolder(folder, request.Manifest, space =>
        {
            if (!ReferenceEquals(request, this.requestedPackChange)) return;
            this.checkingPath = false;
            this.requestedPackChange = request with { StorageFolder = folder, Space = space };
        });
    }

    private bool DrawInstallLocation(PackChange request)
    {
        if (request.IsCustom)
        {
            this.DrawLanguageName(null, FontAwesomeIcon.FolderOpen, request.Name, prominent: true);
            if (request.Manifest is { } local)
            {
                var name = KnownPacks.ForCode(local.Language)?.Name ?? local.LanguageName ?? local.DisplayName;
                ImGui.TextUnformatted($"{name} · {PackVersionText(local)}");
            }
        }
        else using (var summary = ImRaii.Table("##installSummary", 4,
                   ImGuiTableFlags.NoPadOuterX | ImGuiTableFlags.NoSavedSettings))
        {
            if (summary)
            {
                ImGui.TableSetupColumn("##language", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("##download", ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableSetupColumn("##installed", ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableSetupColumn("##free", ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableNextColumn();
                var code = KnownPacks.All.FirstOrDefault(pack => SameSource(pack.Source, request.Source)).Code;
                this.DrawLanguageName(code, null, request.Name, prominent: true);
                DrawSize(Loc.Localize("Setup.DownloadSize", "Download"), request.Manifest?.DownloadBytes);
                DrawSize(Loc.Localize("Setup.InstalledSize", "On disk"), request.Manifest?.InstalledBytes);
                DrawSize(Loc.Localize("Install.FreeSpace", "Free space"), request.Space?.AvailableBytes,
                    request.Space is { Insufficient: true });
            }
        }
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        ImGui.TextUnformatted(request.IsCustom ? Loc.Localize("Install.LocalFolder", "Local pack folder")
            : Loc.Localize("Install.Location", "Installation folder"));
        var change = request.IsCustom ? Loc.Localize("Setup.Browse", "Browse...")
            : Loc.Localize("Install.ChangeLocation", "Change folder");
        var button = this.ui.MeasureActionButton(change, compact: true);
        var width = ImGui.GetContentRegionAvail().X - button.X - ImGui.GetStyle().ItemSpacing.X;
        ImGui.SetNextItemWidth(width);
        var padding = new Vector2(ImGui.GetStyle().FramePadding.X, Math.Max(0, (button.Y - ImGui.GetTextLineHeight()) / 2));
        using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, padding))
        {
            if (ImGui.InputText("##installPath", ref this.installPath, 4096))
            {
                this.requestedPackChange = request.IsCustom
                    ? request with { Source = this.installPath, Manifest = null, FolderError = null }
                    : request with { Space = null };
                this.checkingPath = true;
                this.checkPathAt = Environment.TickCount64 + 300;
            }
        }
        if (this.checkPathAt <= Environment.TickCount64) this.CheckEditedPath(request);
        SetTooltip(this.installPath);
        ImGui.SameLine();
        var browse = this.ui.DrawActionButton(change, false, compact: true);
        if (request.IsCustom)
        {
            if (!this.checkingPath && request.Manifest is null && this.installPath.Length > 0)
            {
                using var color = ImRaii.PushColor(ImGuiCol.Text, Red);
                ImGui.TextWrapped(request.FolderError ?? Loc.Localize("Install.InvalidLocal", "Select a folder with a valid gubal-manifest.json file."));
            }
        }
        else if (!this.checkingPath && request.Space is not { AvailableBytes: not null })
            ImGui.TextColored(Red, Loc.Localize("Install.InvalidPath", "Choose an empty folder or an existing Gubal installation."));
        else if (request.Space is { Insufficient: true } space)
            ImGui.TextColored(Red, string.Format(Loc.Localize("Install.SpaceRequired",
                "Not enough disk space. Required: {0}."), PackStorage.FormatBytes(space.RequiredBytes)));
        return browse;

        static void DrawSize(string label, long? bytes, bool warning = false)
        {
            ImGui.TableNextColumn();
            ImGui.TextColored(warning ? Red : Grey, label);
            using var color = ImRaii.PushColor(ImGuiCol.Text, Red, warning);
            ImGui.TextUnformatted(PackStorage.FormatBytes(bytes));
        }
    }

    private void DrawPackChangeDialog(ref bool changed)
    {
        if (this.openPackChange)
        {
            ImGui.OpenPopup("###libraryPackChange");
            this.openPackChange = false;
        }
        if (this.requestedPackChange is not { } request) return;
        var width = request.Source is null ? 460f : 560f;
        ImGui.SetNextWindowSize(new Vector2(width * ImGuiHelpers.GlobalScale, 0), ImGuiCond.Appearing);
        var open = true;
        if (!ImGui.BeginPopupModal(Loc.Localize("Library.ChangePack", "Change language pack") + "###libraryPackChange",
                ref open, ImGuiWindowFlags.AlwaysAutoResize)) return;
        var changeFolder = false;
        if (request.Source is not null)
            changeFolder = this.DrawInstallLocation(request);
        else
            ImGui.TextWrapped(string.Format(Loc.Localize("Library.PreparePack", "Prepare {0} for the next game start?"), request.Name));
        ImGui.Spacing();
        Icon(FontAwesomeIcon.ExclamationTriangle, Red,
            Loc.Localize("Library.CurrentSession", "Remember to restart the game."));
        ImGui.Spacing();
        var cancel = Loc.Localize("Report.Cancel", "Cancel");
        var confirm = Loc.Localize("Library.ConfirmPack", "Prepare for next start");
        var buttonRowWidth = this.ui.MeasureActionButton(cancel).X + ImGui.GetStyle().ItemSpacing.X
            + this.ui.MeasureActionButton(confirm).X;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0, ImGui.GetContentRegionAvail().X - buttonRowWidth));
        var cancelled = this.ui.DrawActionButton(cancel, false);
        ImGui.SameLine();
        var blocked = this.checkingPath || (request.IsCustom ? request.Manifest is null
            : request.StorageFolder is not null && request.Space is not { AvailableBytes: not null, Insufficient: false });
        bool confirmed;
        using (ImRaii.Disabled(blocked))
            confirmed = this.ui.DrawActionButton(confirm, true) && !blocked;
        if (!open || cancelled)
        {
            this.requestedPackChange = null;
            ImGui.CloseCurrentPopup();
        }
        else if (changeFolder)
        {
            this.requestedPackChange = null;
            ImGui.CloseCurrentPopup();
            this.BrowseForInstallFolder(request, returnToDialog: true);
        }
        else if (confirmed)
        {
            if (request.Source is { } source) this.InstallRequested(source, request: request);
            else
            {
                this.config.ServeLanguagePack = false;
                this.installMessage = null;
                this.restartReason = null;
                this.NoteServing();
                changed = true;
            }
            this.requestedPackChange = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }
}
