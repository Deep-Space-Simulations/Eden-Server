namespace Eden.Protocol.Serialization;

internal sealed record BlueDateTime(long FileTime) : BlueModel
{
    public override object ToBlue()
    {
        // Python's naive datetime constructor takes ten bytes with the year and microseconds in big-endian order.
        var time = DateTime.FromFileTimeUtc(FileTime);
        int microsecond = (int)(time.Ticks % TimeSpan.TicksPerSecond / TimeSpan.TicksPerMicrosecond);
        byte[] state =
        [
            (byte)(time.Year >> 8),
            (byte)(time.Year & 0xff),
            (byte)time.Month,
            (byte)time.Day,
            (byte)time.Hour,
            (byte)time.Minute,
            (byte)time.Second,
            (byte)(microsecond >> 16),
            (byte)((microsecond >> 8) & 0xff),
            (byte)(microsecond & 0xff),
        ];
        return new BlueConstructor("datetime.datetime", [state]);
    }
}
