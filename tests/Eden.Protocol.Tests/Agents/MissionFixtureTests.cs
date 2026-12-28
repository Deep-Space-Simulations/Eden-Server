using Eden.Gameplay.Agents;
using Microsoft.Extensions.DependencyInjection;

namespace Eden.Protocol.Tests.Agents;

public sealed class MissionFixtureTests
{
    [Fact]
    public void PreparedMissionsKeepAgentOverridesClocksAndAcceptedOffersPrivate()
    {
        using MissionFixture combat = new(configure: catalog =>
            MissionFixture.Agent(catalog, MissionFixture.AgentId, AgentType.Basic, 1, MissionRules.SecurityDivision)
        );
        using MissionFixture courier = new();
        Assert.NotEqual(combat.Db.Path, courier.Db.Path);
        Assert.Same(combat.Clock, combat.Services.GetRequiredService<TimeProvider>());
        Assert.Same(courier.Clock, courier.Services.GetRequiredService<TimeProvider>());
        long start = courier.Clock.Now;
        combat.Clock.Seconds += 60;
        Assert.Equal(start, courier.Clock.Now);
        Assert.Equal(start + TimeSpan.TicksPerMinute, combat.Clock.Now);

        var accepted = combat.Accept(combat.Request());
        Assert.Equal(MissionKind.Combat, accepted.Kind);
        Assert.Single(combat.Missions.Tracking(MissionFixture.PilotId));
        Assert.Empty(courier.Missions.Tracking(MissionFixture.PilotId));
        Assert.Equal(MissionKind.Courier, courier.Request().Kind);
    }
}
