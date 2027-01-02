using System.Numerics;
using CheapLoc;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using TextureResourceHandle = FFXIVClientStructs.FFXIV.Client.System.Resource.Handle.TextureResourceHandle;
using System.Globalization;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using Lumina.Data.Files;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using KernelTexture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;

namespace GubalLibrary;

internal sealed partial class ConfigWindow
{
    public bool PreviewPluginUpdate { get; set; }
    public bool DevToolsEnabled => this.config.ShowDevTab == true;
    private Action? initializeDevPreview;

    public bool ToggleDevTab()
    {
        this.config.ShowDevTab = !this.DevToolsEnabled;
        this.save(this.config);
        if (!this.DevToolsEnabled)
        {
            this.PreviewPluginUpdate = false;
            this.DisposeDevPreview();
        }
        return this.DevToolsEnabled;
    }
    private readonly IDataManager? previewData;
    private readonly IGameGui? previewGui;
    private int previewId = 120052;
    private bool previewOriginal;
    private bool previewTextureOnly;
    private readonly Func<bool>? canPreview;
    private bool previewRequested;
    private string previewFilter = string.Empty;
    private string? previewCatalogPath;
    private string? previewCatalogError;
    private BannerPreview[] previewBanners = [];
    private Task<BannerPreview[]>? previewCatalogLoad;
    private CancellationTokenSource? previewCatalogCancellation;
    private CancellationTokenSource? previewCancellation;
    private bool previewNeedsShow;
    private IAddonLifecycle? previewLifecycle;
    private IFramework? previewFramework;

    private sealed record BannerPreview(int Id, string Name,
        string RelativePath = "", string OriginalName = "", PreviewScene? NativeScene = null, bool HasTranslation = false,
        bool KeepsOriginal = false);

    private sealed record PreviewScene(uint CutScreenImageId = 0, uint ScreenImageId = 0, int Streak = 0, int ManeuverStreak = 0, uint TerritoryId = 0, uint CompanyId = 0, uint ImageId = 0, int DisplayType = 0, uint LocationImageId = 0, uint SourceTitleId = 0, int Mode = 0, int Index = 0, int[]? Images = null, int[]? RequestImages = null, bool KtgCountdown = false, NativeLayout? Layout = null, int StreakVariant = 0, int SoundEffect = -1, bool TextureSizePreview = false, bool FallGuysResult = false, bool Equivalent = false);
    private sealed record SceneGeometry(nint Node, float X, float Y, ushort Width, ushort Height);
    private sealed record SceneTexture(nint Asset, AtkTexture Texture, nint Metadata, SceneGeometry? Geometry);
    private Task<Dictionary<int, IDalamudTextureWrap>>? previewSceneTextures;
    private readonly Dictionary<int, nint> nativeSceneTextures = [];
    private readonly Dictionary<nint, List<SceneTexture>> savedSceneTextures = [];
    private PreviewScene? previewScene;
    private nint showScreenImage;
    private nint showCutScreenImage;
    private nint showRawImage;
    private nint showFallGuysResult;
    private readonly HashSet<int> nativeSceneSeen = [];
    private int[] requiredNativeImages = [];

    public void ConfigureDevPreview(IAddonLifecycle lifecycle, ISigScanner scanner, IFramework framework)
    {
        this.initializeDevPreview = () => this.InitializeDevPreview(lifecycle, scanner, framework);
        if (this.DevToolsEnabled) this.initializeDevPreview();
    }

    private void InitializeDevPreview(IAddonLifecycle lifecycle, ISigScanner scanner, IFramework framework)
    {
        if (this.previewLifecycle is not null) return;
        this.previewLifecycle = lifecycle;
        this.previewFramework = framework;
        this.ConfigureSceneControl(scanner);
        this.ConfigureLayoutPreview(scanner);
        scanner.TryScanText("48 83 EC 38 44 8B D2 BA 02 00 00 00 41 83 F9 03", out this.showRawImage);
        scanner.TryScanText("48 89 5C 24 10 48 89 6C 24 18 48 89 74 24 20 57 41 56 41 57 48 81 EC 10 01 00 00 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 00 01 00 00 66 0F 6F 05", out this.showFallGuysResult);
        scanner.TryScanText("48 89 5C 24 08 57 48 83 EC 40 48 8B F9 8B DA 8B CA E8 ?? ?? ?? ?? 4C 8B C8 48 85 C0 75 0B 48 8B 5C 24 50 48 83 C4 40 5F C3 F6 05", out this.showScreenImage);
        scanner.TryScanText("48 89 5C 24 08 57 48 83 EC 40 48 8B F9 8B DA 8B CA E8 ?? ?? ?? ?? 4C 8B C8 48 85 C0 75 0B 48 8B 5C 24 50 48 83 C4 40 5F C3 0F BF 48 0A", out this.showCutScreenImage);
        lifecycle.RegisterListener(AddonEvent.PreDraw, this.PrepareDevPreview);
        lifecycle.RegisterListener(AddonEvent.PostDraw, this.RestoreDevPreview);
        lifecycle.RegisterListener(AddonEvent.PreFinalize, this.RestoreDevPreview);
    }

    public void DisposeDevPreview()
    {
        this.previewCatalogCancellation?.Cancel();
        this.previewCatalogCancellation?.Dispose();
        this.previewCatalogCancellation = null;
        this.previewLifecycle?.UnregisterListener(this.PrepareDevPreview, this.RestoreDevPreview);
        this.previewLifecycle = null;
        if (this.previewFramework is { IsInFrameworkUpdateThread: false } framework)
            _ = framework.RunOnFrameworkThread(this.ReleaseDevTexture);
        else this.ReleaseDevTexture();
        this.previewFramework = null;
    }

    private unsafe void ReleaseDevTexture()
    {
        this.RestorePreviewBackground();
        this.previewEpilogueFrame = null;
        this.previewBackgroundStatus = null;
        foreach (var addon in this.savedSceneTextures.Keys.ToArray()) this.RestoreSceneTextures(addon);
        this.ReleaseLayoutPreview();
        this.CancelSceneRequest();
        foreach (var texture in this.nativeSceneTextures.Values) ((KernelTexture*)texture)->DecRef();
        this.nativeSceneTextures.Clear();
        this.nativeSceneSeen.Clear();
        this.requiredNativeImages = [];
        if (this.previewSceneTextures is { } sceneTask)
            _ = sceneTask.ContinueWith(done =>
            {
                if (done.Status == TaskStatus.RanToCompletion)
                    foreach (var texture in done.Result.Values) texture.Dispose();
                else _ = done.Exception;
            }, TaskScheduler.Default);
        this.previewSceneTextures = null;
        this.previewScene = null;
        this.previewCancellation?.Cancel();
        this.previewCancellation?.Dispose();
        this.previewCancellation = null;
        this.previewNeedsShow = false;
    }

    private void LoadDevBanners()
    {
        if (!this.DevToolsEnabled) return;
        this.ReleaseDevTexture();
        this.previewCatalogPath = this.config.LanguagePackPath;
        this.previewCatalogError = null;
        this.previewBanners = [];
        this.previewCatalogCancellation?.Cancel();
        this.previewCatalogCancellation?.Dispose();
        this.previewCatalogCancellation = new CancellationTokenSource();
        var token = this.previewCatalogCancellation.Token;
        try
        {
            var names = new Dictionary<int, BannerPreview>();
            var catalog = Path.Combine(this.previewCatalogPath, "dev", "banner-translations.json");
            if (File.Exists(catalog))
            {
                try
                {
                    using var stream = File.OpenRead(catalog);
                    using var labels = JsonDocument.Parse(stream);
                    foreach (var row in labels.RootElement.EnumerateArray())
                    {
                        var key = row.GetProperty("gameKey").GetString()!;
                        if (!TryBannerTextureId(key, out var id))
                            throw new InvalidDataException($"Invalid banner key: {key}");
                        if (!names.TryAdd(id, new(id, row.GetProperty("target").GetString() ?? "",
                                RelativePath: key[..^5],
                                OriginalName: row.GetProperty("en").GetString() ?? "")))
                            throw new InvalidDataException($"Duplicate banner key: {key}");
                    }
                }
                catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
                {
                    this.previewCatalogError = error.Message;
                }
            }
            Dictionary<int, PreviewScene> scenes;
            try
            {
                scenes = this.ReadNativeScenes();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
                or JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
            {
                this.previewCatalogError = error.Message;
                scenes = [];
            }
            var pack = this.previewCatalogPath;
            this.previewCatalogLoad = Task.Run(() =>
            {
                var rows = new List<BannerPreview>();
                foreach (var label in names.Values.OrderBy(row => row.Id))
                {
                    token.ThrowIfCancellationRequested();
                    scenes.TryGetValue(label.Id, out var scene);
                    var translated = File.Exists(Path.Combine(pack, label.RelativePath));
                    var original = label.OriginalName;
                    var translation = label.Name;
                    if (scene?.Layout?.Counter is { } counter)
                    {
                        original = FormatCounterCaption(original, counter.Value);
                        translation = FormatCounterCaption(translation, counter.Value);
                    }
                    rows.Add(new(label.Id, translated ? string.IsNullOrWhiteSpace(translation) ? "Uncataloged text" : translation : "N/A",
                        RelativePath: label.RelativePath, OriginalName: original,
                        NativeScene: scene, HasTranslation: translated,
                        KeepsOriginal: !translated && original.Length > 0 && translation == original));
                }
                return rows.OrderBy(row => row.Id).ToArray();
            }, token);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or InvalidDataException or JsonException or KeyNotFoundException or InvalidOperationException or OverflowException or FormatException)
        {
            this.previewCatalogError = error.Message;
        }
    }

    private static bool TryBannerTextureId(string key, out int id)
    {
        id = 0;
        if (key.EndsWith(".tex#text", StringComparison.Ordinal)
            && int.TryParse(Path.GetFileName(key[..^9]), out id)
            && key == $"ui/icon/{id / 1000 * 1000:D6}/en/{id}.tex#text") return true;

        var movie = Regex.Match(key, @"^ui/uld/moviesubtitle_(?:opening|voyage|trailer)_(125[0-9]{3})_en\.tex#text$");
        return movie.Success && int.TryParse(movie.Groups[1].Value, out id);
    }

    private static string FormatCounterCaption(string caption, int value)
    {
        if (string.IsNullOrWhiteSpace(caption)) return caption;
        var separator = caption.EndsWith('#') ? "" : " ";
        return string.Create(CultureInfo.InvariantCulture, $"{caption}{separator}{value}");
    }

    private void ShowDevBanner()
    {
        if (!this.DevToolsEnabled || this.previewData is null || this.canPreview?.Invoke() != true) return;
        this.ReleaseDevTexture();
        var row = this.previewBanners.FirstOrDefault(row => row.Id == this.previewId);
        if (row is null)
        {
            this.previewCatalogError = $"Banner {this.previewId} is not in the catalog.";
            return;
        }
        if (!this.previewOriginal && !row.HasTranslation)
        {
            this.previewCatalogError = $"N/A: {row.Id} has no translation in the active language pack.";
            return;
        }
        this.previewCatalogError = null;
        this.previewCancellation = new CancellationTokenSource();
        this.previewScene = this.previewTextureOnly ? null : row.NativeScene;
        var paths = this.previewBanners.ToDictionary(banner => banner.Id, banner => banner.RelativePath);
        var images = this.previewScene is { } scene ? SceneImages(scene) : [row.Id];
        this.previewSceneTextures = this.LoadSceneTextures(images, paths, this.previewOriginal, this.previewCancellation.Token);
        this.previewNeedsShow = true;
    }

    private async Task<Dictionary<int, IDalamudTextureWrap>> LoadSceneTextures(
        IReadOnlyList<int> images, IReadOnlyDictionary<int, string> paths, bool original, CancellationToken token)
    {
        var result = new Dictionary<int, IDalamudTextureWrap>();
        try
        {
            foreach (var id in images)
            foreach (var scale in new[] { 1, 2 })
            {
                var normal = paths.GetValueOrDefault(id) ?? $"ui/icon/{id / 1000 * 1000:D6}/en/{id}.tex";
                var relative = scale == 2 ? normal[..^4] + "_hr1.tex" : normal;
                var native = await Task.Run(() => this.previewData!.GetFile<TexFile>(relative), token)
                    ?? throw new FileNotFoundException("Banner texture not found.", relative);
                var translated = Path.Combine(this.config.LanguagePackPath, relative);
                if (!original && File.Exists(translated))
                {
                    var data = await File.ReadAllBytesAsync(translated, token);
                    if (data.Length < 80 || BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(8)) != native.Header.Width
                        || BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(10)) != native.Header.Height)
                        throw new InvalidDataException("Scene texture dimensions differ from the game.");
                    result.Add(id * 10 + scale, await this.textures.CreateFromImageAsync(data, "Gubal native scene: " + relative, token));
                }
                else result.Add(id * 10 + scale, await this.textures.CreateFromTexFileAsync(native, "Gubal native scene: " + relative, token));
            }
            return result;
        }
        catch
        {
            foreach (var texture in result.Values) texture.Dispose();
            throw;
        }
    }

    private unsafe void UpdateScenePreview()
    {
        if (this.previewSceneTextures is not { IsCompleted: true } task) return;
        this.previewNeedsShow = false;
        if (!task.IsCompletedSuccessfully)
        {
            this.previewCatalogError = task.Exception?.GetBaseException().Message ?? "Native scene loading was cancelled.";
            return;
        }
        try
        {
            var ui = UIModule.Instance();
            if (ui == null || this.canPreview?.Invoke() != true) return;
            this.requiredNativeImages = [this.previewId];
            foreach (var (id, texture) in task.Result)
            {
                var kernel = this.textures.ConvertToKernelTexture(texture, leaveWrapOpen: true);
                if (kernel == 0) throw new InvalidOperationException("Native scene texture creation failed.");
                this.nativeSceneTextures.Add(id, kernel);
            }
            var scene = this.previewScene!;
            if (scene.Layout is not null)
            {
                this.BeginLayoutPreview(scene.Layout);
                return;
            }
            var mode = scene.Mode;
            var index = scene.Index;
            if (index < 0) throw new InvalidOperationException("Native scene control is unavailable.");
            this.BeginSceneRequest(mode, index, scene.RequestImages
                ?? throw new InvalidDataException("Native request images are missing from the catalog."));
            if (scene.KtgCountdown) this.ShowKtgCountdown(scene);
            else if (scene.FallGuysResult)
            {
                if (this.showFallGuysResult == 0) throw new InvalidOperationException("Native result function was not found.");
                var module = (UIModuleInterface*)ui;
                var atk = module->VirtualTable->GetRaptureAtkModule2(module);
                if (atk == null) throw new InvalidOperationException("Native result module is unavailable.");
                var show = (delegate* unmanaged<RaptureAtkModule*, uint, void>)this.showFallGuysResult;
                show(atk, scene.ImageId);
            }
            else if (scene.Streak != 0) ui->ShowStreak(scene.Streak, scene.StreakVariant);
            else if (scene.ManeuverStreak != 0) ui->ShowAddonKillStreakForManeuvers(scene.ManeuverStreak, scene.StreakVariant);
            else if (scene.CompanyId != 0) ui->ShowGrandCompanyRankUp(scene.CompanyId, 1, false);
            else if (scene.ImageId != 0)
            {
                if (this.showRawImage == 0) throw new InvalidOperationException("Native image function was not found.");
                var show = (delegate* unmanaged<RaptureAtkModule*, uint, byte, int, int, byte>)this.showRawImage;
                if (show(ui->GetRaptureAtkModule(), scene.ImageId, 1, scene.DisplayType, scene.SoundEffect) == 0)
                    throw new InvalidOperationException("The game did not open the native image.");
            }
            else if (scene.TerritoryId != 0)
            {
                var language = 1;
                ui->ShowLocationTitle(scene.TerritoryId, true, true, &language);
            }
            else
            {
                var function = scene.CutScreenImageId != 0 ? this.showCutScreenImage : this.showScreenImage;
                if (function == 0) throw new InvalidOperationException("Native screen image function was not found.");
                var show = (delegate* unmanaged<RaptureAtkModule*, uint, byte>)function;
                var rowId = scene.CutScreenImageId != 0 ? scene.CutScreenImageId : scene.ScreenImageId;
                if (show(ui->GetRaptureAtkModule(), rowId) == 0)
                    throw new InvalidOperationException("The game did not open the native scene.");
            }
            this.CaptureSceneChildren();
        }
        catch (Exception error)
        {
            this.previewCatalogError = error.Message;
        }
    }

    private static int[] SceneImages(PreviewScene scene) => scene.Images
        ?? throw new InvalidDataException("Native scene textures are missing from the catalog.");

    private int SceneTextureId(int id) => this.previewScene is { SourceTitleId: > 0, LocationImageId: > 0 } scene
        && id == scene.SourceTitleId ? (int)scene.LocationImageId : id;

    private unsafe bool TrySceneTexture(int id, KernelTexture* native, out nint texture)
    {
        id = this.SceneTextureId(id);
        foreach (var scale in new[] { 1, 2 })
        {
            if (!this.nativeSceneTextures.TryGetValue(id * 10 + scale, out var candidate)) continue;
            var kernel = (KernelTexture*)candidate;
            if (kernel->ActualWidth != native->ActualWidth || kernel->ActualHeight != native->ActualHeight) continue;
            texture = candidate;
            return true;
        }
        texture = 0;
        return false;
    }

    private unsafe void PrepareSceneTextures(AtkUnitBase* addon)
    {
        if (addon == null || this.nativeSceneTextures.Count == 0 || !this.IsSceneChild(addon)
            || this.savedSceneTextures.ContainsKey((nint)addon)) return;
        var saved = new List<SceneTexture>();
        try
        {
            var images = new List<nint>();
            CollectSceneImages(&addon->UldManager, images);
            foreach (var address in images)
            {
                var image = (AtkImageNode*)address;
                if (image->PartsList == null || image->PartId >= image->PartsList->PartCount) continue;
                var asset = image->PartsList->Parts[image->PartId].UldAsset;
                if (asset == null || asset->AtkTexture.TextureType != TextureType.Resource || asset->AtkTexture.Resource == null) continue;
                var resource = asset->AtkTexture.Resource;
                if (resource->TexFileResourceHandle == null || saved.Any(entry => entry.Asset == (nint)asset)) continue;
                var native = resource->TexFileResourceHandle->Texture;
                if (native == null) continue;
                var id = (int)resource->IconId;
                if (!this.TrySceneTexture(id, native, out var texture))
                {
                    var name = Path.GetFileNameWithoutExtension(resource->TexFileResourceHandle->FileName.ToString());
                    if (name.EndsWith("_hr1", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
                    if (!int.TryParse(name, out id) || !this.TrySceneTexture(id, native, out texture)) continue;
                }
                var memory = NativeMemory.Alloc((nuint)(sizeof(AtkTextureResource) + sizeof(TextureResourceHandle)));
                if (memory == null) throw new OutOfMemoryException();
                var copy = (AtkTextureResource*)memory;
                *copy = *resource;
                var handle = (TextureResourceHandle*)(copy + 1);
                *handle = *resource->TexFileResourceHandle;
                handle->Texture = (KernelTexture*)texture;
                copy->TexFileResourceHandle = handle;
                copy->KernelTextureObject = (KernelTexture*)texture;
                // Borrow metadata during drawing. Do not register or release these copies with the game.
                SceneGeometry? geometry = null;
                if (this.previewScene is { TextureSizePreview: true } && id == this.previewId
                    && this.nativeSceneTextures.TryGetValue(id * 10 + 1, out var standardTexture)
                    && ((KernelTexture*)standardTexture)->ActualWidth is > 0 and <= ushort.MaxValue
                    && ((KernelTexture*)standardTexture)->ActualHeight is > 0 and <= ushort.MaxValue)
                {
                    var standard = (KernelTexture*)standardTexture;
                    var width = (ushort)standard->ActualWidth;
                    var height = (ushort)standard->ActualHeight;
                    geometry = new SceneGeometry(address, image->X, image->Y, image->Width, image->Height);
                    image->SetPositionFloat(geometry.X + (geometry.Width - width) * image->ScaleX / 2f,
                        geometry.Y + (geometry.Height - height) * image->ScaleY / 2f);
                    image->SetWidth(width);
                    image->SetHeight(height);
                }
                saved.Add(new SceneTexture((nint)asset, asset->AtkTexture, (nint)memory, geometry));
                asset->AtkTexture.Resource = copy;
                this.nativeSceneSeen.Add(this.SceneTextureId(id));
                this.RememberSceneChild(addon);
            }
        }
        catch (Exception error)
        {
            this.previewCatalogError = error.Message;
        }
        if (saved.Count > 0) this.savedSceneTextures[(nint)addon] = saved;
    }

    private static unsafe void CollectSceneImages(AtkUldManager* manager, List<nint> images, int depth = 0)
    {
        if (manager == null || depth > 16) return;
        for (var index = 0; index < manager->NodeListCount; index++)
        {
            var node = manager->NodeList[index];
            if (node == null) continue;
            if (node->Type == NodeType.Image) images.Add((nint)node);
            else if ((int)node->Type >= 1000)
            {
                var component = ((AtkComponentNode*)node)->Component;
                if (component != null) CollectSceneImages(&component->UldManager, images, depth + 1);
            }
        }
    }

    private unsafe void RestoreSceneTextures(nint addon)
    {
        if (!this.savedSceneTextures.Remove(addon, out var saved)) return;
        foreach (var entry in saved)
        {
            if (entry.Geometry is { } geometry)
            {
                var image = (AtkImageNode*)geometry.Node;
                image->SetWidth(geometry.Width);
                image->SetHeight(geometry.Height);
                image->SetPositionFloat(geometry.X, geometry.Y);
            }
            ((AtkUldAsset*)entry.Asset)->AtkTexture = entry.Texture;
            NativeMemory.Free((void*)entry.Metadata);
        }
    }

    private void UpdateDevPreview()
    {
        if (this.previewCatalogLoad is { IsCompleted: true } catalog)
        {
            this.previewCatalogLoad = null;
            if (catalog.IsCompletedSuccessfully) this.previewBanners = catalog.Result;
            else if (catalog.IsFaulted) this.previewCatalogError = catalog.Exception!.GetBaseException().Message;
        }
        if (!this.previewNeedsShow) return;
        if (this.previewScene is not null) this.UpdateScenePreview();
        else if (this.previewSceneTextures is { IsCompleted: true } texture)
        {
            this.previewNeedsShow = false;
            if (!texture.IsCompletedSuccessfully)
                this.previewCatalogError = texture.Exception?.GetBaseException().Message ?? "Texture loading was cancelled.";
        }
    }

    private void DrawDirectBannerPreview()
    {
        if (this.previewScene is not null || this.previewSceneTextures is not { IsCompletedSuccessfully: true } task) return;
        var standard = task.Result.Single(pair => pair.Key % 10 == 1).Value;
        var display = task.Result.Single(pair => pair.Key % 10 == 2).Value;
        var scale = Math.Clamp(ImGui.GetContentRegionAvail().X / standard.Width, 0.01f, 1f);
        ImGui.TextUnformatted($"Texture preview ({standard.Width} x {standard.Height})");
        ImGui.Image(display.Handle, new Vector2(standard.Width, standard.Height) * scale);
    }

    private unsafe void PrepareDevPreview(AddonEvent _, AddonArgs args)
    {
        // Standalone layouts own their texture borrow and restore boundaries.
        if (args.Addon.Address == this.previewLayoutUnit) return;
        this.DrawLayoutPreview();
        if (this.previewScene is not null)
        {
            var addon = (AtkUnitBase*)args.Addon.Address;
            this.RecordEpilogueDraw(addon);
            this.CompleteKtgCountdown(addon);
            this.PrepareSceneTextures(addon);
        }
    }

    private void RestoreDevPreview(AddonEvent _, AddonArgs args)
    {
        if (args.Addon.Address != this.previewLayoutUnit) this.RestoreSceneTextures(args.Addon.Address);
    }

    private void DrawDevTab()
    {
        if (!this.DevToolsEnabled) return;
        this.initializeDevPreview?.Invoke();
        this.DrawPageHeading(Loc.Localize("Library.DeveloperTools", "Developer tools"),
            Loc.Localize("Library.DeveloperIntro", "Compare original and translated banners in the game."));
        var previewUpdate = this.PreviewPluginUpdate;
        if (PluginUi.Checkbox("Preview lobby update notice", ref previewUpdate))
            this.PreviewPluginUpdate = previewUpdate;
        if (this.previewCatalogPath != this.config.LanguagePackPath) this.LoadDevBanners();
        if (this.previewRequested)
        {
            this.previewRequested = false;
            this.ShowDevBanner();
        }
        this.UpdateDevPreview();
        this.UpdatePreviewBackground();
        if (this.previewBackgroundStatus is { } backgroundStatus) ImGui.TextWrapped(backgroundStatus);
        ImGui.TextWrapped("Original textures come from the game. Translated textures come from the active language pack.");
        var selected = this.previewBanners.FirstOrDefault(row => row.Id == this.previewId);
        ImGui.TextWrapped(this.previewTextureOnly ? "Texture preview at standard size." : selected?.NativeScene switch
        {
            { TextureSizePreview: true } => "In-game texture preview at standard size.",
            { Equivalent: true } => "Native preview using an equivalent game layout.",
            not null => "Native scene: the game controls size, position, and animation.",
            _ => "Texture preview at standard size. Native presentation has not been identified.",
        });
        if (this.previewScene is not null)
            ImGui.TextWrapped(this.requiredNativeImages.Length > 0 && this.requiredNativeImages.All(this.nativeSceneSeen.Contains)
                ? "Comparison textures verified in native nodes."
                : "Waiting for the game to draw the scene textures.");
        if (PluginUi.Button("Reload list")) this.LoadDevBanners();
        ImGui.SameLine();
        ImGui.TextUnformatted($"{this.previewBanners.Length} banners");
        if (this.previewCatalogLoad is { IsCompleted: false }) ImGui.TextUnformatted("Loading game catalog...");
        PluginUi.TextField("Search", ref this.previewFilter, 200);
        ImGui.InputInt("Texture ID", ref this.previewId);
        PluginUi.Checkbox("Texture preview", ref this.previewTextureOnly);
        using (ImRaii.Disabled(selected is null))
            if (PluginUi.Button("Show again")) this.previewRequested = true;
        ImGui.SameLine();
        if (PluginUi.Button("Stop preview")) this.ReleaseDevTexture();
        if (this.previewCatalogError != null) ImGui.TextWrapped(this.previewCatalogError);
        if (this.previewNeedsShow) ImGui.TextUnformatted("Loading texture...");
        this.DrawDirectBannerPreview();
        using var list = ImRaii.Child("##devBanners");
        if (!list) return;
        using var table = ImRaii.Table("##devBannerComparison", 4,
            ImGuiTableFlags.SizingStretchSame | ImGuiTableFlags.RowBg);
        if (!table) return;
        ImGui.TableSetupColumn("ID", ImGuiTableColumnFlags.WidthFixed, 75);
        ImGui.TableSetupColumn("Preview type", ImGuiTableColumnFlags.WidthFixed, 155);
        ImGui.TableSetupColumn("Original");
        ImGui.TableSetupColumn("Translation");
        ImGui.TableHeadersRow();
        foreach (var row in this.previewBanners)
        {
            var label = $"{row.Id} {row.OriginalName} {row.Name}";
            if (this.previewFilter.Length > 0 && CultureInfo.InvariantCulture.CompareInfo.IndexOf(label,
                    this.previewFilter, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) < 0) continue;
            var original = string.IsNullOrWhiteSpace(row.OriginalName) ? "Uncataloged text" : row.OriginalName;
            original = original.Replace(" / ", "\n", StringComparison.Ordinal);
            var translation = row.Name.Replace(" / ", "\n", StringComparison.Ordinal);
            var captionHeight = Math.Max(ImGui.CalcTextSize(original).Y, ImGui.CalcTextSize(translation).Y);
            var captionSize = new Vector2(0, captionHeight);
            ImGui.TableNextRow(ImGuiTableRowFlags.None, captionHeight);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.Id.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.NativeScene is not { } native ? "Texture preview"
                : native.TextureSizePreview ? "In-game texture preview"
                : native.Equivalent ? "Native preview"
                : native.Layout is { } layout ? $"ULD: {layout.UldName}" : $"ScreenInfo: {native.Mode}");
            ImGui.TableNextColumn();
            if (PluginUi.Selectable($"{original}##original{row.Id}", this.previewId == row.Id && this.previewOriginal, captionSize))
            {
                this.previewId = row.Id;
                this.previewOriginal = true;
                this.previewRequested = true;
            }
            ImGui.TableNextColumn();
            if (row.KeepsOriginal)
            {
                if (PluginUi.Selectable($"Original retained##retained{row.Id}", this.previewId == row.Id && this.previewOriginal, captionSize))
                {
                    this.previewId = row.Id;
                    this.previewOriginal = true;
                    this.previewRequested = true;
                }
                continue;
            }
            if (!row.HasTranslation)
            {
                ImGui.TextUnformatted("N/A");
                continue;
            }
            if (PluginUi.Selectable($"{translation}##translated{row.Id}", this.previewId == row.Id && !this.previewOriginal, captionSize))
            {
                this.previewId = row.Id;
                this.previewOriginal = false;
                this.previewRequested = true;
            }
        }
    }
}
