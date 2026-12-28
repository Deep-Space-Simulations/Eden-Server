using System.Collections.Frozen;
using Eden.Data.Catalog;
using Eden.Gameplay.Agents;
using Eden.World.Catalog;

namespace Eden.World.Agents;

internal static class MissionRoomTransmissions
{
    internal static MissionRoomTransmission? Bind(CatalogDbContext catalog, ClientDungeonsRoomsValue room)
    {
        if (room is not { MessageHeaderID: > 0 and var headerId, MessageTextID: > 0 and var textId })
        {
            return null;
        }

        string? icon = room.MessageIcon is { Length: > 0 } value && char.IsAsciiDigit(value[0]) ? value : null;
        string? english = catalog.Read(CatalogData.Client.LocalizationFsdEnUs, headerId)?.Text;
        if (english?.StartsWith("[d]", StringComparison.Ordinal) != true)
        {
            return new(headerId, textId, icon);
        }

        // The build 3662168 client defers [d] headers until its next warp-finished callback.
        // These events are already dispatched after arrival, so send the translated title without that marker.
        var headers = new Dictionary<string, string?>
        {
            ["EN"] = english,
            ["DE"] = catalog.Read(CatalogData.Client.LocalizationFsdDe, headerId)?.Text,
            ["ES"] = catalog.Read(CatalogData.Client.LocalizationFsdEs, headerId)?.Text,
            ["FR"] = catalog.Read(CatalogData.Client.LocalizationFsdFr, headerId)?.Text,
            ["IT"] = catalog.Read(CatalogData.Client.LocalizationFsdIt, headerId)?.Text,
            ["JA"] = catalog.Read(CatalogData.Client.LocalizationFsdJa, headerId)?.Text,
            ["KO"] = catalog.Read(CatalogData.Client.LocalizationFsdKo, headerId)?.Text,
            ["RU"] = catalog.Read(CatalogData.Client.LocalizationFsdRu, headerId)?.Text,
            ["ZH"] = catalog.Read(CatalogData.Client.LocalizationFsdZh, headerId)?.Text,
        };
        return new(
            headerId,
            textId,
            icon,
            headers
                .Where(entry => !string.IsNullOrWhiteSpace(entry.Value))
                .ToFrozenDictionary(entry => entry.Key, entry => ImmediateTitle(entry.Value!), StringComparer.Ordinal)
        );
    }

    private static string ImmediateTitle(string text) => text.StartsWith("[d]", StringComparison.Ordinal) ? text[3..].TrimStart() : text;
}
