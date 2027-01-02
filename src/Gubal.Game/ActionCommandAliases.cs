using System.Text;
using Lumina.Excel.Sheets;
using Lumina.Text.Payloads;
using Lumina.Text.ReadOnly;

namespace GubalLibrary;

internal enum CommandNameKind
{
    Action, Pvp, Blue, General, Pet, Companion, Recast,
    Item, Mount, Minion, Emote, ClassJob, EnemySign, Waymark, QuickChat,
}

internal readonly record struct CommandName(string English, string Localized, uint Job = 0);

internal enum TextCommandId : uint
{
    Unknown = 0,
    BlueSpellbook = 9,
    MacroIcon = 207,
    Recast = 208,
    Hotbar = 315,
    CrossHotbar = 316,
    PvpHotbar = 325,
    PvpCrossHotbar = 326,
}

internal readonly record struct TextCommandInfo(TextCommandId Id, sbyte First, sbyte Second, sbyte Third);

internal sealed class ActionCommandAliases(
    Func<IEnumerable<TextCommand>> commands, Func<CommandNameKind, IEnumerable<CommandName>> names,
    Func<uint> currentJob, IPackInstallLog log)
{
    private Dictionary<string, TextCommandInfo>? commandInfo;
    private readonly Dictionary<CommandNameKind, Dictionary<string, string?>> aliases = [];
    private readonly Dictionary<CommandNameKind, CommandName[]> entries = [];

    public byte[]? Translate(ReadOnlySpan<byte> command, bool iconsOnly = false)
    {
        var start = SkipSpaces(command, 0);
        var verbEnd = WordEnd(command, start);
        var info = this.GetCommandInfo(command[start..verbEnd]);
        var verb = info.Id;
        var icon = verb == TextCommandId.MacroIcon;
        if (iconsOnly && !icon) return null;

        var nameStart = SkipSpaces(command, verbEnd);
        var kind = verb == TextCommandId.Recast ? CommandNameKind.Recast : (CommandNameKind?)null;
        var subcommand = verb is TextCommandId.Hotbar or TextCommandId.CrossHotbar
            or TextCommandId.PvpHotbar or TextCommandId.PvpCrossHotbar or TextCommandId.BlueSpellbook;
        if (subcommand)
        {
            var subEnd = WordEnd(command, nameStart);
            var sub = Encoding.ASCII.GetString(command[nameStart..subEnd]).ToLowerInvariant();
            nameStart = SkipSpaces(command, subEnd);
            kind = verb switch
            {
                TextCommandId.BlueSpellbook => sub == "set" ? CommandNameKind.Blue : null,
                _ => Category(sub, verb is TextCommandId.PvpHotbar or TextCommandId.PvpCrossHotbar),
            };
        }

        byte[]? changed = !icon && !subcommand && verb != TextCommandId.Recast
            ? this.TranslateArguments(command, nameStart, info)
            : null;
        if ((kind is not null || icon) && TryReadName(command, nameStart, out var name, out var suffix))
        {
            if (icon)
            {
                var categoryStart = SkipSpaces(command, suffix);
                var categoryEnd = WordEnd(command, categoryStart);
                var category = Encoding.ASCII.GetString(command[categoryStart..categoryEnd]).ToLowerInvariant();
                kind = category.Length == 0 || IsWait(command[categoryStart..])
                    ? CommandNameKind.Action : Category(category, false);
            }
            if (kind is { } family && this.Resolve(family, name) is { } localized)
                changed = Replace(command, nameStart, suffix, localized);
        }
        if (iconsOnly) return changed;
        return this.TranslateRecasts(changed is null ? command : changed.AsSpan(0, changed.Length - 1)) ?? changed;
    }

    private TextCommandInfo GetCommandInfo(ReadOnlySpan<byte> command)
    {
        if (command.IsEmpty || command[0] != (byte)'/') return default;
        if (this.commandInfo is null)
        {
            var ids = new Dictionary<string, TextCommandInfo>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var row in commands())
                {
                    var info = new TextCommandInfo((TextCommandId)row.RowId, row.Unknown3, row.Unknown4, row.Unknown5);
                    foreach (var name in new[] { row.Command.ExtractText(), row.ShortCommand.ExtractText(),
                        row.Alias.ExtractText(), row.ShortAlias.ExtractText() })
                    {
                        if (!name.StartsWith('/')) continue;
                        if (!ids.TryAdd(name, info) && ids[name] != info)
                            ids[name] = default;
                    }
                }
            }
            catch (Exception error)
            {
                ids.Clear();
                log.Warning(error, "Could not load text command IDs.");
            }
            this.commandInfo = ids;
        }
        return this.commandInfo.GetValueOrDefault(Encoding.UTF8.GetString(command));
    }

    private byte[]? TranslateArguments(ReadOnlySpan<byte> command, int start, TextCommandInfo info)
    {
        var first = ArgumentKind(info.First);
        var second = ArgumentKind(info.Second);
        var third = ArgumentKind(info.Third);
        if (first is null && second is null && third is null) return null;

        List<(int Start, int End, string Name)>? replacements = null;
        for (var index = 0; index < 3; index++)
        {
            var kind = index switch { 0 => first, 1 => second, _ => third };
            if (kind is null && start < command.Length && command[start] == (byte)'<')
            {
                var close = command[start..].IndexOf((byte)'>');
                if (close < 0) break;
                start = SkipSpaces(command, start + close + 1);
                continue;
            }
            if (!TryReadName(command, start, out var name, out var end)) break;
            if (kind is { } family && this.Resolve(family, name) is { } localized)
            {
                replacements ??= [];
                replacements.Add((start, end, localized));
            }
            start = SkipSpaces(command, end);
        }
        if (replacements is null) return null;

        byte[]? result = null;
        for (var i = replacements.Count - 1; i >= 0; i--)
        {
            var replacement = replacements[i];
            result = Replace(result is null ? command : result.AsSpan(0, result.Length - 1),
                replacement.Start, replacement.End, replacement.Name);
        }
        return result;
    }

    // TextCommand columns Unknown3 through Unknown5 specify the argument name types.
    private static CommandNameKind? ArgumentKind(sbyte type) => type switch
    {
        3 => CommandNameKind.Action,
        5 => CommandNameKind.Pet,
        6 => CommandNameKind.Companion,
        8 => CommandNameKind.Minion,
        9 => CommandNameKind.Mount,
        10 => CommandNameKind.General,
        16 => CommandNameKind.Pvp,
        17 => CommandNameKind.QuickChat,
        18 => CommandNameKind.Blue,
        _ => null,
    };

    private string? Resolve(CommandNameKind kind, string name)
    {
        if (!this.aliases.TryGetValue(kind, out var map))
        {
            map = new(StringComparer.OrdinalIgnoreCase);
            var native = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var entries = names(kind).ToArray();
                this.entries.Add(kind, entries);
                foreach (var (english, localized, _) in entries)
                {
                    if (localized.Length == 0) continue;
                    native.Add(localized);
                    if (english.Length == 0 || !IsUsable(localized)) continue;
                    if (!map.TryAdd(english, localized) && !string.Equals(map[english], localized, StringComparison.Ordinal))
                        map[english] = null;
                }
            }
            catch (Exception error)
            {
                map.Clear();
                this.entries[kind] = [];
                log.Warning(error, "Could not load English command names for {Kind}.", kind);
            }
            // Preserve native names. Resolve ambiguous aliases using the current job.
            foreach (var localized in native) map.Remove(localized);
            this.aliases.Add(kind, map);
        }
        if (!map.TryGetValue(name, out var translated)) return null;
        if (translated is not null) return translated;
        var job = currentJob();
        if (job == 0) return null;
        var candidates = this.entries[kind].Where(entry => entry.Job == job
                && string.Equals(entry.English, name, StringComparison.OrdinalIgnoreCase) && IsUsable(entry.Localized))
            .Select(entry => entry.Localized).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    private static bool IsUsable(string name) =>
        name.Length > 0 && !name.Any(char.IsControl) && !name.Contains('"');

    private byte[]? TranslateRecasts(ReadOnlySpan<byte> command)
    {
        if (command.IndexOf("<recast."u8) < 0) return null;
        using var output = new MemoryStream();
        var changed = false;
        var offset = 0;
        foreach (var payload in new ReadOnlySeStringSpan(command))
        {
            var bytes = command.Slice(offset, payload.EnvelopeByteLength);
            offset += bytes.Length;
            if (payload.Type == ReadOnlySePayloadType.Text)
            {
                while (bytes.IndexOf("<recast."u8) is >= 0 and var begin)
                {
                    var nameStart = begin + "<recast."u8.Length;
                    var end = bytes[nameStart..].IndexOf((byte)'>');
                    if (end < 0) break;
                    end += nameStart;
                    var name = Encoding.UTF8.GetString(bytes[nameStart..end]);
                    var localized = this.Resolve(CommandNameKind.Recast, name);
                    if (localized is not null && !localized.Contains('<') && !localized.Contains('>'))
                    {
                        output.Write(bytes[..nameStart]);
                        output.Write(Encoding.UTF8.GetBytes(localized));
                        output.WriteByte((byte)'>');
                        changed = true;
                    }
                    else output.Write(bytes[..(end + 1)]);
                    bytes = bytes[(end + 1)..];
                }
            }
            output.Write(bytes);
        }
        if (!changed || offset != command.Length) return null;
        output.WriteByte(0);
        return output.ToArray();
    }

    private static CommandNameKind? Category(string category, bool pvp) => category switch
    {
        "action" or "set" => pvp ? CommandNameKind.Pvp : CommandNameKind.Action,
        "pvpaction" => CommandNameKind.Pvp,
        "blueaction" => CommandNameKind.Blue,
        "general" => CommandNameKind.General,
        "pet" => CommandNameKind.Pet,
        "companion" or "buddy" => CommandNameKind.Companion,
        "item" => CommandNameKind.Item,
        "mount" => CommandNameKind.Mount,
        "minion" => CommandNameKind.Minion,
        "emote" => CommandNameKind.Emote,
        "classjob" => CommandNameKind.ClassJob,
        "enemysign" => CommandNameKind.EnemySign,
        "waymark" => CommandNameKind.Waymark,
        "quickchat" => CommandNameKind.QuickChat,
        _ => null,
    };

    private static bool TryReadName(ReadOnlySpan<byte> command, int start, out string name, out int suffix)
    {
        name = string.Empty;
        suffix = start;
        if (start >= command.Length) return false;
        var quoted = command[start] == (byte)'"';
        var begin = quoted ? start + 1 : start;
        var end = begin;
        while (end < command.Length && (quoted ? command[end] != (byte)'"'
            : !IsSpace(command[end]) && !IsModifier(command[end..])))
        {
            if (command[end] < 0x20) return false;
            end++;
        }
        if (end == begin || (quoted && end == command.Length)) return false;
        suffix = quoted ? end + 1 : end;
        if (suffix < command.Length && !IsSpace(command[suffix]) && !IsModifier(command[suffix..])) return false;
        name = Encoding.UTF8.GetString(command[begin..end]);
        return true;
    }

    private static byte[] Replace(ReadOnlySpan<byte> command, int start, int end, string localized)
    {
        var result = new byte[start + 2 + Encoding.UTF8.GetByteCount(localized) + command.Length - end + 1];
        command[..start].CopyTo(result);
        result[start++] = (byte)'"';
        start += Encoding.UTF8.GetBytes(localized, result.AsSpan(start));
        result[start++] = (byte)'"';
        command[end..].CopyTo(result.AsSpan(start));
        return result;
    }

    private static int SkipSpaces(ReadOnlySpan<byte> command, int start)
    {
        while (start < command.Length && IsSpace(command[start])) start++;
        return start;
    }

    private static int WordEnd(ReadOnlySpan<byte> command, int start)
    {
        while (start < command.Length && !IsSpace(command[start]) && !IsWait(command[start..])) start++;
        return start;
    }

    private static bool IsSpace(byte value) => value is (byte)' ' or (byte)'\t';

    private static bool IsWait(ReadOnlySpan<byte> suffix) =>
        suffix.StartsWith("<wait."u8) || (suffix.Length >= 2 && suffix[0] == 0x02 && suffix[1] == (byte)MacroCode.Wait);

    private static bool IsModifier(ReadOnlySpan<byte> suffix) =>
        IsWait(suffix) || (suffix.Length > 2 && suffix[0] == (byte)'<' && suffix.IndexOf((byte)'>') > 1);
}
