using System.Globalization;
using Eden.Gameplay.Loot;
using Eden.Infrastructure.Registration;
using Eden.Protocol.PilotSessions;

namespace Eden.Protocol.Development;

[Injectable]
internal sealed class DeveloperFetchCommands(IPilotDeveloperWrecks wrecks)
{
    internal PilotCallResult Fetch(PilotCallContext context, string[] command)
    {
        if (command is not ["/fetch", var value])
        {
            throw new InvalidDataException("Use /fetch [wreckID].");
        }

        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var wreckId) || wreckId <= 0)
        {
            throw new InvalidDataException("Invalid wreck ID. Use /fetch [wreckID].");
        }

        if (!context.Flight.InBallpark)
        {
            throw new InvalidDataException("You must be in a ballpark to use /fetch.");
        }

        if (context.Pilot.Position is not { } shipPosition)
        {
            throw new InvalidDataException("You must be in space to use /fetch.");
        }

        var wreck = context.Flight.VisibleWrecks.FirstOrDefault(w => w.Id == wreckId);
        if (wreck is null || wreck.GroupId != WreckDefinitions.Group)
        {
            return PilotCallResult.None;
        }

        wrecks.Fetch(new(context.Pilot.PilotId, context.Pilot.ShipId, context.Pilot.SystemId, wreckId, shipPosition));
        context.Flight.RefreshWrecks();
        Console.WriteLine($"DeveloperFetch: Fetching wreck {wreckId} for pilot {context.Pilot.Name} in ship {context.Pilot.ShipId}.");
        return PilotCallResult.None;
    }
}
