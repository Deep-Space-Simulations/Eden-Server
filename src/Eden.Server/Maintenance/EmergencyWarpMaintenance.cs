using Eden.Gameplay.Flight;
using Eden.Infrastructure.Diagnostics;
using Eden.Infrastructure.Operations;
using Eden.Infrastructure.Registration;

namespace Eden.Server.Maintenance;

[Injectable(InjectionType.Singleton)]
internal sealed class EmergencyWarpMaintenance(IEmergencyWarpTicks warps, TimeProvider clock, IPilotOperationScope operations) : IDisposable
{
    private PeriodicTimer? _timer;
    private Task _loop = Task.CompletedTask;

    internal void Start()
    {
        _timer ??= new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        _loop = Run(_timer);
    }

    private async Task Run(PeriodicTimer timer)
    {
        while (await timer.WaitForNextTickAsync().ConfigureAwait(false))
        {
            try
            {
                using var operation = operations.Begin();
                warps.Advance();
            }
            catch (Exception error)
            {
                ServerLog.Console.Error($"Emergency warp update failed and will retry: {error}");
            }
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _loop.GetAwaiter().GetResult();
    }
}
