namespace Eden.Gameplay.Flight;

public sealed record EmergencyWarpCourse(
    SpacePosition Origin,
    SpacePosition Destination,
    long StartedAt,
    double WarpSpeed,
    double ExitSpeed
)
{
    // The automatic escape goes one AU off grid from the disconnect point.
    public const double EscapeDistance = 149_597_870_700;

    public WarpCourse Course(int startStamp = 0) => new(Origin, Destination, startStamp, WarpSpeed, 0);

    public double Elapsed(long now) => Math.Max(0, now - StartedAt) / (double)TimeSpan.TicksPerSecond;

    public (SpacePosition Position, SpacePosition Velocity, bool Exited) Sample(long now)
    {
        if (now <= StartedAt)
        {
            return (Origin, SpacePosition.Zero, false);
        }
        var sample = Course().SampleElapsed(Elapsed(now), ExitSpeed);
        return sample.Exited ? (Destination, SpacePosition.Zero, true) : sample;
    }
}

public sealed record EmergencyWarpResume(SpacePosition Position, SpacePosition? ReturnPoint);

public interface IEmergencyWarpTicks
{
    void Advance();
}
