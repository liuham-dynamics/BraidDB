using NUnit.Framework;

namespace BraidDB.Tests;

public sealed class PublicApiTests
{
    [Test]
    public void BraidOptionsDefaultsMatchAdr010()
    {
        var options = new BraidOptions();

        Assert.That(options.Durability, Is.EqualTo(DurabilityMode.Full));
        Assert.That(options.MaxBatchTxns, Is.EqualTo(64));
        Assert.That(options.MaxBatchBytes, Is.EqualTo(1024 * 1024));
        Assert.That(options.MaxBatchDelayMs, Is.EqualTo(1));
        Assert.That(options.CheckpointThresholdBytes, Is.EqualTo(16L * 1024 * 1024));
        Assert.That(options.BusyTimeoutMs, Is.EqualTo(5000));
        Assert.That(options.MaxExpansionDepth, Is.EqualTo(16));
        Assert.That(options.TimeProvider, Is.SameAs(TimeProvider.System));
    }

    [Test]
    public void BraidExceptionRejectsEmptyCode()
    {
        Assert.Throws<ArgumentException>(() => _ = new BraidException(" ", "message"));
    }
}
