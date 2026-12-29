namespace Eden.Infrastructure.Diagnostics;

public static class BotCombatTrace
{
    private static HashSet<long>? s_pilots;
    internal static ServerLog Log { get; } = new(false);

    public static bool Enabled(long pilot) => s_pilots?.Contains(pilot) == true;

    internal static FileStream? Open()
    {
        var path = Environment.GetEnvironmentVariable("EDEN_BOT_COMBAT_LOG");
        var ids = Environment.GetEnvironmentVariable("EDEN_BOT_COMBAT_PILOTS");
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(ids))
        {
            return null;
        }
        try
        {
            HashSet<long> pilots = [];
            foreach (string value in ids.Split(',', StringSplitOptions.TrimEntries))
            {
                if (!long.TryParse(value, out long id) || id <= 0)
                {
                    ServerLog.Console.Warning("Invalid EDEN_BOT_COMBAT_PILOTS. Combat tracing is disabled.");
                    return null;
                }
                pilots.Add(id);
            }
            var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            s_pilots = pilots;
            return stream;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ServerLog.Console.Warning($"Combat tracing is disabled ({error.GetType().Name}).");
            return null;
        }
    }

    public static void Write(long pilot, string message) => Log.Trace($"pilot={pilot} {message}");
}
