using Eden.Gameplay.Agents;
using Eden.Protocol.PilotSessions;
using Eden.Protocol.Serialization;
using Eden.Protocol.Tests.Fixtures;
using Eden.World.Runtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eden.Protocol.Tests.Agents;

public sealed class CareerAgentConversationTests
{
    [Theory]
    [InlineData(MissionAction.Decline, MissionState.Declined)]
    [InlineData(MissionAction.Quit, MissionState.Quit)]
    public void KetandiaCanBeContactedAfterAbandoningHerChain(MissionAction abandon, MissionState state)
    {
        const long agentId = 3019446;
        using MissionFixture fixture = new(
            live: true,
            configure: catalog => PassiveCatalogFixture.LoadCareerMissions(catalog.Database.GetDbConnection().DataSource)
        );
        var agent = fixture.Services.GetRequiredService<INpcDirectory>().Agent(agentId)!;
        Assert.Equal(AgentType.Career, agent.Type);
        using (var action = LiveWorld.Find(fixture.Db.Path)!.Economy.Begin(new(pilots: [MissionFixture.PilotId])))
        {
            action.Pilots.Find(MissionFixture.PilotId)!.ActiveShip.StationId = agent.StationId!.Value;
            action.Commit();
        }

        string service = $"@agent:{agentId}";
        PilotCallResult Act(long? token) => fixture.Call(service, "DoAction", [token]);
        object?[] Dialogue(PilotCallResult reply) => BlueRead.Tuple(BlueRead.Tuple(MissionFixture.Reply(reply), 2)[0], 2);

        long request = (long)MissionAction.Request;
        var initial = Dialogue(Act(null));
        var requestButton = Assert.Single(Assert.IsType<List<object?>>(initial[1]));
        Assert.Equal(request, BlueRead.Tuple(requestButton, 2)[0]);
        Assert.NotEmpty(Assert.IsType<List<object?>>(Dialogue(Act(request))[1]));
        var offer = Assert.Single(fixture.Missions.Journal(MissionFixture.PilotId));
        long token = offer.Id * MissionRules.ActionStride;
        if (abandon == MissionAction.Quit)
        {
            Assert.IsType<PilotCallResult.Success>(Act(token + (long)MissionAction.Accept));
        }
        Assert.IsType<PilotCallResult.Success>(Act(token + (long)abandon));

        // OldMissionController passes the conversation's mission ID to the standings preview, even when it is None.
        var reopened = Dialogue(Act(null));
        Assert.Empty(Assert.IsType<List<object?>>(reopened[1]));
        Assert.Null(BlueRead.Tuple(reopened[0], 2)[1]);
        Assert.Empty(BlueRead.Fields(MissionFixture.Reply(fixture.Call(service, "GetStandingGainsForMission", [null]))));
        Assert.IsType<PilotCallResult.Failure>(fixture.Call(service, "GetStandingGainsForMission", []));
        Assert.IsType<PilotCallResult.Failure>(fixture.Call(service, "GetStandingGainsForMission", [long.MaxValue]));
        Assert.IsType<PilotCallResult.Failure>(Act(token + (long)MissionAction.Accept));
        Assert.Empty(fixture.Missions.Journal(MissionFixture.PilotId));
        Assert.Equal(state, fixture.Missions.Current(MissionFixture.PilotId, agentId)!.State);
    }
}
