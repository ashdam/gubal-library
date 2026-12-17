using System.Text.Json;

namespace GubalLibrary;

internal sealed partial class ConfigWindow
{
    private Dictionary<int, PreviewScene> ReadNativeScenes()
    {
        var path = Path.Combine(this.previewCatalogPath!, "dev", "banner-native-scenes.json");
        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        if (doc.RootElement.GetProperty("version").GetInt32() != 2)
            throw new InvalidDataException("Unsupported native banner catalog version.");
        if (doc.RootElement.GetProperty("gameVersion").GetString() != this.RunningGame())
            throw new InvalidDataException("The native banner catalog does not match the running game. Rebuild the catalog and pack.");
        if (this.previewData?.Language != Dalamud.Game.ClientLanguage.English)
            throw new InvalidDataException("Native banner previews require the English game client.");
        var result = new Dictionary<int, PreviewScene>();
        foreach (var row in doc.RootElement.GetProperty("scenes").EnumerateArray())
        {
            var id = row.GetProperty("textureId").GetInt32();
            var mode = row.GetProperty("mode").GetInt32();
            var index = row.GetProperty("index").GetInt32();
            var images = row.GetProperty("images").EnumerateArray().Select(value => value.GetInt32()).ToArray();
            var requests = row.GetProperty("requestImages").EnumerateArray().Select(value => value.GetInt32()).ToArray();
            var variant = row.TryGetProperty("variant", out var variantField) ? variantField.GetInt32() : 0;
            var soundEffect = row.TryGetProperty("soundEffect", out var soundField) ? soundField.GetUInt16() : -1;
            uint Required(string name)
            {
                var value = row.GetProperty(name).GetUInt32();
                return value > 0 ? value : throw new InvalidDataException($"Invalid {name} for native banner {id}.");
            }
            uint[] ReadImageNodeIds()
            {
                var image = Required("imageNodeId");
                if (!row.TryGetProperty("additionalImageNodeIds", out var additional)) return [image];
                var ids = additional.EnumerateArray().Select(value => value.GetUInt32()).Prepend(image).ToArray();
                if (ids.Length is < 2 or > 8 || ids.Contains(0u) || ids.Distinct().Count() != ids.Length)
                    throw new InvalidDataException($"Invalid image nodes for native banner {id}.");
                return ids;
            }
            NativeCounter? ReadCounter()
            {
                if (!row.TryGetProperty("counter", out var value)) return null;
                var counter = new NativeCounter(value.GetProperty("componentNodeId").GetUInt32(),
                    value.GetProperty("valueNodeId").GetUInt32(), value.GetProperty("value").GetInt32(),
                    value.GetProperty("timelineLabel").GetUInt16());
                if (counter is not { ComponentNodeId: > 0, ValueNodeId: > 0, Value: >= 0, TimelineLabel: > 0 })
                    throw new InvalidDataException($"Invalid counter for native banner {id}.");
                return counter;
            }
            var scene = row.GetProperty("type").GetString() switch
            {
                "nativeLayout" => new PreviewScene(Layout: new NativeLayout(
                    row.GetProperty("uldName").GetString()!, Required("nodeId"), ReadImageNodeIds(),
                    row.GetProperty("timelineLabel").GetUInt16(),
                    row.TryGetProperty("contentNodeId", out _) ? Required("contentNodeId") : null, ReadCounter())),
                "screenImage" => new PreviewScene(ScreenImageId: Required("rowId")),
                "ktgCountdown" => new PreviewScene(KtgCountdown: true),
                "cutScreenImage" => new PreviewScene(CutScreenImageId: Required("rowId")),
                "streak" when variant is >= 0 and <= 2 => new PreviewScene(Streak: checked((int)Required("value")), StreakVariant: variant),
                "maneuverStreak" when variant is 0 or 1 => new PreviewScene(ManeuverStreak: checked((int)Required("value")), StreakVariant: variant),
                "companyRank" when Required("companyId") is >= 1 and <= 3 => new PreviewScene(CompanyId: Required("companyId")),
                "directImage" when row.GetProperty("displayType").GetInt32() is >= 0 and <= 3 =>
                    new PreviewScene(ImageId: (uint)id, DisplayType: row.GetProperty("displayType").GetInt32(), SoundEffect: soundEffect,
                        TextureSizePreview: row.TryGetProperty("textureSizePreview", out var textureSize) && textureSize.GetBoolean()),
                "locationTitle" => new PreviewScene(TerritoryId: Required("territoryId"),
                    LocationImageId: row.TryGetProperty("replacementTitleId", out _) ? Required("replacementTitleId") : 0,
                    SourceTitleId: row.TryGetProperty("sourceTitleId", out _) ? Required("sourceTitleId") : 0),
                _ => throw new InvalidDataException($"Unsupported native banner type for {id}."),
            };
            if (id is < 120000 or >= 130000
                || (scene.Layout is null ? mode is < 0 or > 77 || index is < 0 or >= 69 : mode != -1 || index != -1)
                || images.Length is < 1 or > 8 || requests.Length is < 1 or > 8 || !images.Contains(id)
                || images.Concat(requests).Any(image => image is < 120000 or >= 130000)
                || scene.TextureSizePreview && (images.Length != 1 || requests.Length != 1)
                || !result.TryAdd(id, scene with { Mode = mode, Index = index, Images = images, RequestImages = requests }))
                throw new InvalidDataException($"Invalid or duplicate native banner configuration: {id}.");
        }
        return result;
    }
}
