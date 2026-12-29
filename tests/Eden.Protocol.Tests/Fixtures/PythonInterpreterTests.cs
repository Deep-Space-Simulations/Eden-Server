namespace Eden.Protocol.Tests.Fixtures;

public sealed class PythonInterpreterTests
{
    [Theory]
    [InlineData("3.11 64")]
    [InlineData("3.13 64")]
    public void AcceptsSupportedInterpreters(string output) => PythonInterpreter.Validate("python", 0, output);

    [Theory]
    [InlineData(0, "3.10 64", "3.10")]
    [InlineData(0, "3.13 32", "32-bit")]
    [InlineData(0, "Python", "unexpected response")]
    [InlineData(9009, "Python", "9009")]
    public void ReportsIncompatibleInterpreters(int exitCode, string output, string reason)
    {
        var error = Assert.Throws<InvalidOperationException>(() => PythonInterpreter.Validate("python", exitCode, output));
        Assert.Contains(reason, error.Message);
        Assert.Contains("64-bit Python 3.11", error.Message);
        Assert.Contains("EDEN_TEST_PYTHON", error.Message);
    }

    [Fact]
    public async Task MissingExecutableReportsHowToSelectPython()
    {
        string missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "python");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PythonInterpreter.CheckAsync(missing));
        Assert.Contains(missing, error.Message);
        Assert.Contains("EDEN_TEST_PYTHON", error.Message);
    }
}
