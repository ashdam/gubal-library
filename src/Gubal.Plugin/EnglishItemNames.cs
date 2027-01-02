using CheapLoc;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Gui.ContextMenu;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Enums;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace GubalLibrary;

internal sealed unsafe class EnglishItemNames : IDisposable
{
    private readonly IContextMenu contextMenu;
    private readonly IAddonLifecycle lifecycle;
    private readonly IFramework framework;
    private readonly IGameGui gameGui;
    private readonly IPluginLog log;
    private readonly ItemNames names;
    private readonly EnglishItemTooltip tooltip;
    private readonly EnglishActionTooltip actionTooltip;
    private readonly Hook<AgentItemDetail.Delegates.OnItemHovered>? hoverHook;
    private bool disposed;

    public EnglishItemNames(Configuration config, IDataManager data, IGameGui gameGui,
        IAddonLifecycle lifecycle, IFramework framework, IGameInteropProvider interop,
        IContextMenu contextMenu, IPluginLog log)
    {
        this.gameGui = gameGui;
        this.contextMenu = contextMenu;
        this.lifecycle = lifecycle;
        this.framework = framework;
        this.log = log;
        this.names = new ItemNames(data.GameData.DataPath.FullName);
        this.names.Preload(new DalamudGameLog(log));
        this.tooltip = new EnglishItemTooltip(this.names, () => config.ShowEnglishItemNames,
            () => config.ServeLanguagePack, new DalamudGameLog(log));
        this.actionTooltip = new EnglishActionTooltip(this.names,
            kind => config.ServeLanguagePack && (kind == DetailKind.Trait
                ? config.ShowEnglishTraitNames : config.ShowEnglishActionNames), new DalamudGameLog(log));
        lifecycle.RegisterListener(AddonEvent.PreDraw, "ItemDetail", this.Prepare);
        lifecycle.RegisterListener(AddonEvent.PreUpdate, "ItemDetail", this.Restore);
        lifecycle.RegisterListener(AddonEvent.PreFinalize, "ItemDetail", this.Finalize);
        lifecycle.RegisterListener(AddonEvent.PreDraw, "ActionDetail", this.PrepareAction);
        lifecycle.RegisterListener(AddonEvent.PreUpdate, "ActionDetail", this.RestoreAction);
        lifecycle.RegisterListener(AddonEvent.PreFinalize, "ActionDetail", this.FinalizeAction);
        contextMenu.OnMenuOpened += this.OnMenuOpened;
        try
        {
            this.hoverHook = interop.HookFromAddress<AgentItemDetail.Delegates.OnItemHovered>(
                AgentItemDetail.Addresses.OnItemHovered.Value, this.OnItemHovered);
            this.hoverHook.Enable();
        }
        catch (Exception error)
        {
            this.hoverHook?.Dispose();
            this.hoverHook = null;
            log.Warning(error, "Original glamour names are unavailable.");
        }
    }

    public void Dispose()
    {
        if (this.disposed) return;
        this.disposed = true;
        this.contextMenu.OnMenuOpened -= this.OnMenuOpened;
        this.hoverHook?.Dispose();
        this.lifecycle.UnregisterListener(this.Prepare, this.Restore, this.Finalize,
            this.PrepareAction, this.RestoreAction, this.FinalizeAction);
        if (this.framework.IsInFrameworkUpdateThread) this.Cleanup();
        else _ = this.framework.RunOnFrameworkThread(this.Cleanup);
    }

    private void Cleanup()
    {
        this.tooltip.Release((AddonItemDetail*)this.gameGui.GetAddonByName("ItemDetail").Address);
        this.actionTooltip.Release((AtkUnitBase*)this.gameGui.GetAddonByName("ActionDetail").Address);
        this.names.Dispose();
    }

    private void OnMenuOpened(IMenuOpenedArgs args)
    {
        if (this.disposed || args.Target is not MenuTargetInventory inventory
            || inventory.TargetItem is not { } item || item.ItemId == 0) return;
        try
        {
            var name = this.OriginalName(item.ItemId);
            if (name.Length == 0) return;
            args.AddMenuItem(new MenuItem
            {
                Name = Loc.Localize("Items.CopyEnglishName", "Copy English name"),
                PrefixChar = 'G',
                Priority = int.MaxValue,
                OnClicked = _ => ImGui.SetClipboardText(name),
            });
        }
        catch (Exception error)
        {
            this.log.Error(error, "Could not add the original item name to the context menu.");
        }
    }

    private bool OnItemHovered(AgentItemDetail* agent, InventoryItem** outItem,
        InventoryType* container, short* slot, uint itemId, uint rowIdOrIndex, InventoryItem* item)
    {
        var result = this.hoverHook!.Original(agent, outItem, container, slot, itemId, rowIdOrIndex, item);
        this.tooltip.RecordHover(result && outItem != null ? *outItem : null);
        return result;
    }

    internal string OriginalName(uint rawId) => this.names.OriginalName(rawId);
    internal bool AreNamesReady => this.names.IsReady;

    internal IEnumerable<CommandName> CommandNames(IDataManager data, CommandNameKind kind)
    {
        HashSet<uint>? blue = null;
        HashSet<uint>? general = null;
        return kind switch
        {
            CommandNameKind.Action => Actions(row => !row.IsPvP && (row.IsPlayerAction || GeneralActions().Contains(row.RowId)))
                .Concat(Crafting()).Concat(Pairs<GeneralAction>(row => row.Name.ExtractText())),
            CommandNameKind.Pvp => Actions(row => row.IsPvP),
            CommandNameKind.Blue => Actions(row => BlueActions().Contains(row.RowId)),
            CommandNameKind.Recast => Actions(row => row.IsPlayerAction || row.IsPvP).Concat(Crafting())
                .Concat(Pairs<GeneralAction>(row => row.Name.ExtractText())),
            CommandNameKind.General => Pairs<GeneralAction>(row => row.Name.ExtractText()),
            CommandNameKind.Pet => Pairs<PetAction>(row => row.Name.ExtractText()),
            CommandNameKind.Companion => Pairs<BuddyAction>(row => row.Name.ExtractText()),
            CommandNameKind.Item => data.GetExcelSheet<Item>()
                .Select(row => new CommandName(this.names.OriginalName(row.RowId), row.Name.ExtractText())),
            CommandNameKind.Mount => Pairs<Mount>(row => row.Singular.ExtractText()),
            CommandNameKind.Minion => Pairs<Companion>(row => row.Singular.ExtractText()),
            CommandNameKind.Emote => Pairs<Emote>(row => row.Name.ExtractText()),
            CommandNameKind.ClassJob => Pairs<ClassJob>(row => row.Name.ExtractText())
                .Concat(Pairs<ClassJob>(row => row.Abbreviation.ExtractText())),
            CommandNameKind.EnemySign => Pairs<Marker>(row => row.Name.ExtractText()),
            CommandNameKind.Waymark => Pairs<FieldMarker>(row => row.Name.ExtractText()),
            CommandNameKind.QuickChat => Pairs<QuickChat>(row => row.NameAction.ExtractText()),
            _ => [],
        };

        IEnumerable<CommandName> Actions(Func<Lumina.Excel.Sheets.Action, bool> filter) =>
            data.GetExcelSheet<Lumina.Excel.Sheets.Action>().Where(filter)
                .Select(row => new CommandName(this.names.OriginalActionName(row.RowId, crafting: false),
                    row.Name.ExtractText(), row.ClassJob.RowId));

        IEnumerable<CommandName> Crafting() =>
            data.GetExcelSheet<CraftAction>()
                .Select(row => new CommandName(this.names.OriginalActionName(row.RowId, crafting: true),
                    row.Name.ExtractText(), row.ClassJob.RowId));

        HashSet<uint> BlueActions() => blue ??= data.GetExcelSheet<AozAction>()
            .Select(row => row.Action.RowId).ToHashSet();

        HashSet<uint> GeneralActions() => general ??= data.GetExcelSheet<GeneralAction>()
            .Select(row => row.Action.RowId).Where(id => id != 0).ToHashSet();

        IEnumerable<CommandName> Pairs<T>(Func<T, string> name) where T : struct, IExcelRow<T>
        {
            var original = this.names.Original.GetExcelSheet<T>(Lumina.Data.Language.English);
            if (original is null) yield break;
            foreach (var row in data.GetExcelSheet<T>())
                if (original.GetRowOrDefault(row.RowId) is { } english)
                    yield return new CommandName(name(english), name(row));
        }
    }

    private void Prepare(AddonEvent _, AddonArgs args) => this.tooltip.Prepare((AddonItemDetail*)args.Addon.Address);
    private void Restore(AddonEvent _, AddonArgs args) => this.tooltip.Restore();
    private void Finalize(AddonEvent _, AddonArgs args) => this.tooltip.Release((AddonItemDetail*)args.Addon.Address);
    private void PrepareAction(AddonEvent _, AddonArgs args) => this.actionTooltip.Prepare((AtkUnitBase*)args.Addon.Address);
    private void RestoreAction(AddonEvent _, AddonArgs args) => this.actionTooltip.Restore();
    private void FinalizeAction(AddonEvent _, AddonArgs args) => this.actionTooltip.Release((AtkUnitBase*)args.Addon.Address);
}
