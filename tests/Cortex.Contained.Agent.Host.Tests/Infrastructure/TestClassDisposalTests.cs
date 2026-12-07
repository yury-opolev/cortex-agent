namespace Cortex.Contained.Agent.Host.Tests.Infrastructure;

public sealed class TestClassDisposalTests
{
    [Fact]
    public void AsyncDisposableTestClasses_AlsoImplementIAsyncLifetime_SoXunitDisposesThem()
    {
        Assert.Empty(XunitDisposalGuard.UndisposedTestClasses(typeof(TestClassDisposalTests).Assembly));
    }
}
