using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Client.UI.Shell;
using FFXIVClientStructs.FFXIV.Component.Shell;
using Lumina.Excel.Sheets;

namespace GubalLibrary;

internal sealed unsafe class BilingualActionCommands : IDisposable
{
    private readonly INativeHook<ShellCommandModule.Delegates.ExecuteCommandInner>? hook;
    private readonly INativeHook<RaptureShellModule.Delegates.ExecuteMacro>? macroHook;
    private readonly INativeHook<RaptureShellModule.Delegates.TryGetMacroIconCommand>? iconHook;
    private readonly ActionCommandAliases aliases;
    private readonly Func<bool> enabled;
    private readonly IPackInstallLog log;
    private bool failed;

    public BilingualActionCommands(INativeHooks hooks, Func<IEnumerable<TextCommand>> commands,
        Func<CommandNameKind, IEnumerable<CommandName>> names,
        Func<uint> currentJob, Func<bool> enabled, IPackInstallLog log)
    {
        this.aliases = new ActionCommandAliases(commands, names, currentJob, log);
        this.enabled = enabled;
        this.log = log;
        try
        {
            var address = ShellCommandModule.Addresses.ExecuteCommandInner.Value;
            if (address != 0)
            {
                this.hook = hooks.Create<ShellCommandModule.Delegates.ExecuteCommandInner>(address, this.Execute);
                this.hook.Enable();
            }
        }
        catch (Exception error)
        {
            this.hook?.Dispose();
            this.hook = null;
            log.Warning(error, "English action aliases are unavailable.");
        }
        try
        {
            var address = RaptureShellModule.Addresses.ExecuteMacro.Value;
            if (address != 0)
            {
                this.macroHook = hooks.Create<RaptureShellModule.Delegates.ExecuteMacro>(address, this.ExecuteMacro);
                this.macroHook.Enable();
            }
        }
        catch (Exception error)
        {
            this.macroHook?.Dispose();
            this.macroHook = null;
            log.Warning(error, "English action aliases in macros are unavailable.");
        }
        try
        {
            var address = RaptureShellModule.Addresses.TryGetMacroIconCommand.Value;
            if (address != 0)
            {
                this.iconHook = hooks.Create<RaptureShellModule.Delegates.TryGetMacroIconCommand>(address, this.GetMacroIcon);
                this.iconHook.Enable();
            }
        }
        catch (Exception error)
        {
            this.iconHook?.Dispose();
            this.iconHook = null;
            log.Warning(error, "English action aliases in macro icons are unavailable.");
        }
    }

    public void Dispose()
    {
        this.iconHook?.Dispose();
        this.macroHook?.Dispose();
        this.hook?.Dispose();
    }

    private delegate TResult MacroCall<TResult>(RaptureMacroModule.Macro* macro);

    private void ExecuteMacro(RaptureShellModule* shell, RaptureMacroModule.Macro* macro)
    {
        this.WithTranslatedMacro(macro, iconsOnly: false, candidate =>
        {
            this.macroHook!.Original(shell, candidate);
            return true;
        });
    }

    private bool GetMacroIcon(RaptureShellModule* shell, RaptureMacroModule.Macro* macro, void* results) =>
        this.WithTranslatedMacro(macro, iconsOnly: true, candidate => this.iconHook!.Original(shell, candidate, results));

    private TResult WithTranslatedMacro<TResult>(RaptureMacroModule.Macro* macro, bool iconsOnly, MacroCall<TResult> original)
    {
        if (macro == null || this.failed || !this.enabled()) return original(macro);
        var copy = default(RaptureMacroModule.Macro);
        var nameConstructed = false;
        var constructedLines = 0;
        var translated = false;
        try
        {
            try
            {
                byte[]?[]? replacements = null;
                for (var i = 0; i < macro->Lines.Length; i++)
                {
                    if (this.aliases.Translate(macro->Lines[i].AsSpan(), iconsOnly) is not { } replacement) continue;
                    replacements ??= new byte[]?[macro->Lines.Length];
                    replacements[i] = replacement;
                }
                if (replacements is not null)
                {
                    translated = true;
                    copy.IconId = macro->IconId;
                    copy.MacroIconRowId = macro->MacroIconRowId;
                    copy.Name.Ctor();
                    nameConstructed = true;
                    copy.Name.Copy(&macro->Name);
                    for (var i = 0; i < replacements.Length; i++)
                    {
                        ref var line = ref copy.Lines[i];
                        line.Ctor();
                        constructedLines++;
                        if (replacements[i] is { } bytes)
                        {
                            fixed (byte* text = bytes) line.SetString(text);
                        }
                        else
                        {
                            fixed (Utf8String* source = &macro->Lines[i]) line.Copy(source);
                        }
                    }
                }
            }
            catch (Exception error)
            {
                this.failed = true;
                translated = false;
                this.log.Warning(error, "Could not apply English action aliases to the macro.");
            }
            // Macro execution copies the input, and icon lookup consumes it before returning.
            return original(translated ? &copy : macro);
        }
        finally
        {
            for (var i = 0; i < constructedLines; i++) copy.Lines[i].Dtor();
            if (nameConstructed) copy.Name.Dtor();
        }
    }

    private void Execute(ShellCommandModule* shell, Utf8String* command, UIModule* ui)
    {
        var original = this.hook!.Original;
        if (command == null || this.failed || !this.enabled())
        {
            original(shell, command, ui);
            return;
        }

        var replacement = default(Utf8String);
        var constructed = false;
        try
        {
            try
            {
                if (this.aliases.Translate(command->AsSpan()) is { } bytes)
                {
                    replacement.Ctor();
                    constructed = true;
                    fixed (byte* text = bytes) replacement.SetString(text);
                }
            }
            catch (Exception error)
            {
                this.failed = true;
                this.log.Warning(error, "Could not apply English action aliases.");
                original(shell, command, ui);
                return;
            }
            original(shell, constructed ? &replacement : command, ui);
        }
        finally
        {
            if (constructed) replacement.Dtor();
        }
    }
}
