namespace Demotrack.Tests.Core;

public sealed class BrokenTests
{
    [Xunit.Fact]
    public void Fails() => Xunit.Assert.True(false);
}
