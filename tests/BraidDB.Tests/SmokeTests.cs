using NUnit.Framework;

namespace BraidDB.Tests;

public sealed class SmokeTests
{
    [Test]
    public void CoreAssemblyLoadsWithExpectedName()
    {
        var assemblyName = typeof(BraidException).Assembly.GetName().Name;

        Assert.That(assemblyName, Is.EqualTo("BraidDB"));
    }

    [Test]
    public void BraidExceptionPreservesCodeAndMessage()
    {
        var exception = new BraidException("BRAID-TEST-001", "Diagnostic message.");

        Assert.That(exception.Code, Is.EqualTo("BRAID-TEST-001"));
        Assert.That(exception.Message, Is.EqualTo("Diagnostic message."));
    }
}
