using System.Text;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.Shell;

namespace GubalLibrary;

internal sealed unsafe class BilingualActionCommands : IDisposable
{
    private readonly INativeHook<ShellCommandModule.Delegates.ExecuteCommandInner>? hook;
    private readonly Func<IEnumerable<(string English, string Localized)>> names;
    private readonly Func<bool> enabled;
    private readonly IPackInstallLog log;
    private Dictionary<string, string?>? aliases;
    private bool failed;

    public BilingualActionCommands(INativeHooks hooks, Func<IEnumerable<(string English, string Localized)>> names,
        Func<bool> enabled, IPackInstallLog log)
    {
        this.names = names;
        this.enabled = enabled;
        this.log = log;
        try
        {
            var address = ShellCommandModule.Addresses.ExecuteCommandInner.Value;
            if (address == 0) return;
            this.hook = hooks.Create<ShellCommandModule.Delegates.ExecuteCommandInner>(address, this.Execute);
            this.hook.Enable();
        }
        catch (Exception error)
        {
            this.hook?.Dispose();
            this.hook = null;
            log.Warning(error, "English action aliases are unavailable.");
        }
    }

    public void Dispose() => this.hook?.Dispose();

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
                if (this.Translate(command->AsSpan()) is { } bytes)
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

    private byte[]? Translate(ReadOnlySpan<byte> command)
    {
        var separator = command.IndexOfAny((byte)' ', (byte)'\t');
        if (separator is not (3 or 7)) return null;
        var verb = Encoding.ASCII.GetString(command[..separator]);
        if (!verb.Equals("/ac", StringComparison.OrdinalIgnoreCase)
            && !verb.Equals("/action", StringComparison.OrdinalIgnoreCase)) return null;

        var start = separator;
        while (start < command.Length && IsSpace(command[start])) start++;
        if (start == command.Length) return null;
        var quoted = command[start] == (byte)'"';
        var nameStart = quoted ? start + 1 : start;
        var end = nameStart;
        while (end < command.Length && (quoted ? command[end] != (byte)'"' : !IsSpace(command[end])))
        {
            if (command[end] < 0x20) return null;
            end++;
        }
        if (end == nameStart || (quoted && end == command.Length)) return null;
        var suffix = quoted ? end + 1 : end;
        if (suffix < command.Length && !IsSpace(command[suffix])) return null;

        var name = Encoding.UTF8.GetString(command[nameStart..end]);
        var choices = this.aliases ??= this.BuildAliases();
        if (!choices.TryGetValue(name, out var localized) || localized is null) return null;

        var result = new byte[start + 2 + Encoding.UTF8.GetByteCount(localized) + command.Length - suffix + 1];
        command[..start].CopyTo(result);
        result[start] = (byte)'"';
        var length = Encoding.UTF8.GetBytes(localized, result.AsSpan(start + 1));
        result[start + 1 + length] = (byte)'"';
        command[suffix..].CopyTo(result.AsSpan(start + 2 + length));
        return result;
    }

    private Dictionary<string, string?> BuildAliases()
    {
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var localizedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (english, localized) in this.names())
        {
            if (localized.Length == 0) continue;
            localizedNames.Add(localized);
            if (english.Length == 0 || localized.Any(char.IsControl) || localized.Contains('"')) continue;
            if (!result.TryAdd(english, localized) && !string.Equals(result[english], localized, StringComparison.Ordinal))
                result[english] = null;
        }
        // Give the native name priority and skip aliases with conflicting translations.
        foreach (var localized in localizedNames) result.Remove(localized);
        return result;
    }

    private static bool IsSpace(byte value) => value is (byte)' ' or (byte)'\t';
}
