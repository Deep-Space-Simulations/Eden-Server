using Eden.Data.Catalog;
using Eden.Gameplay.Agents;
using Eden.Gameplay.Flight;
using Eden.World.Catalog;

namespace Eden.World.Agents;

// Build 3662168 Explorer training geometry and localized guide dialogue.
internal static class ExplorerTour
{
    internal const int DungeonId = 4082;
    internal const long GuideAnchorId = 961275;
    private const long GuideAgentId = 3015787;
    private const int GuideShipTypeId = 32348;

    internal static MissionAgentMessage? Message(int roomId) =>
        roomId switch
        {
            22052 => new(GuideAgentId, 124536), // Lobby
            22053 => new(GuideAgentId, 124439), // Supply Area
            22056 => new(GuideAgentId, 124396), // Data Area
            22055 => new(GuideAgentId, 124395), // Relic Area
            22057 => new(GuideAgentId, 124397), // Gas Area
            22073 => new(GuideAgentId, 124488), // Data Site Scanning
            22071 => new(GuideAgentId, 124404), // Relic Site Scanning
            22074 => new(GuideAgentId, 124755), // Gas Site Scanning, passkey
            22077 => new(GuideAgentId, 124756), // Gas Site Scanning, proof
            _ => null,
        };

    internal static StaticSpaceObject Guide(CatalogDbContext catalog, SpacePosition position)
    {
        var type = catalog.RequireItem(GuideShipTypeId);
        var npc = catalog.Require(CatalogData.Client.Npccharacters, GuideAgentId);
        return new(
            GuideAnchorId,
            type.Id,
            type.GroupId,
            type.CategoryId,
            checked((int)npc.CorporationID!.Value),
            position,
            (float)(type.Radius ?? 0)
        )
        {
            AgentId = GuideAgentId,
            Name = catalog.Require(CatalogData.Client.LocalizationFsdEnUs, npc.NameID!.Value).Text,
            IsGlobal = false,
            Solid = false,
        };
    }
}
