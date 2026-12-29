using System.Globalization;

namespace Eden.Protocol.Tests.Fixtures;

internal sealed class TestCulture : IDisposable
{
    private readonly CultureInfo _original = CultureInfo.CurrentCulture;

    public TestCulture(string name) => CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);

    public void Dispose() => CultureInfo.CurrentCulture = _original;
}
