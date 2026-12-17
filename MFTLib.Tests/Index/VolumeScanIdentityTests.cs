using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>What makes two opens share one volume scan, and the registry's refusal to detach a view from another's scan.</summary>
[TestClass]
public sealed class VolumeScanIdentityTests
{
    static readonly BlockStore SharedStore = FileBlockStore.Instance;
    static readonly MftIndexSource SharedSource = SyntheticIndexSource.Create(new SyntheticMftProducer(_ => []));
    static readonly VolumeScanKey BaseKey = new(SharedSource, SharedStore, new VolumeKey('T'), 7, Path.GetTempPath(),
        new CacheTag("TEST", 1));

    [TestMethod]
    public void Key_IsEqualOnlyWhenEveryPartIsTheSame()
    {
        var same = BaseKey with { };
        VolumeScanKey[] differing =
        [
            BaseKey with { Source = SyntheticIndexSource.Create(new SyntheticMftProducer(_ => [])) },
            BaseKey with { Source = null },
            BaseKey with { Store = new MemoryBlockStore(new FakeTimeProvider()) },
            BaseKey with { Volume = new VolumeKey('U') },
            BaseKey with { VolumeSerial = 8 },
            BaseKey with { CacheDirectory = Path.Combine(Path.GetTempPath(), "other") },
            BaseKey with { CacheDirectory = null },
            BaseKey with { CacheTag = new CacheTag("TEST", 2) }
        ];

        Assert.AreEqual(BaseKey, same);
        Assert.AreEqual(BaseKey.GetHashCode(), same.GetHashCode());
        foreach (var other in differing)
        {
            Assert.AreNotEqual(BaseKey, other);
        }
    }

    [TestMethod]
    public void Key_ComparesCacheDirectoriesUnderThePlatformsCasePolicy()
    {
        var upper = BaseKey with { CacheDirectory = Path.Combine(Path.GetTempPath(), "Cache") };
        var lower = BaseKey with { CacheDirectory = Path.Combine(Path.GetTempPath(), "cache") };

        Assert.AreEqual(OperatingSystem.IsWindows(), upper.Equals(lower));
        Assert.AreEqual(OperatingSystem.IsWindows(), upper.GetHashCode() == lower.GetHashCode());
    }

    [TestMethod]
    public async Task Detach_OfAViewFromADifferentScanOfTheSameKey_IsRefusedAndLeavesTheRegistrationLive()
    {
        using var fixture = new SharedScanFixture();
        var registry = new VolumeScanRegistry();
        var key = BaseKey with { Source = fixture.Source };
        var creation = CreateCreation(fixture);
        var registered = registry.Attach(key, previous => new FileIndex.VolumeScan(creation, key, previous));
        var stranger = new FileIndex.VolumeScan(creation, key, Task.CompletedTask);
        try
        {
            Assert.AreSame(registered, registry.Attach(key, _ => throw new InvalidOperationException("must reuse")));
            Assert.ThrowsExactly<InvalidOperationException>(() => registry.Detach(key, stranger));

            Assert.IsTrue(registry.IsLive(key));
            Assert.AreEqual(1, registry.LiveScanCount);
            Assert.IsFalse(registry.Detach(key, registered), "one view still holds the scan");
            Assert.IsTrue(registry.Detach(key, registered), "the last view ends the registration");
            Assert.IsFalse(registry.IsLive(key));
        }
        finally
        {
            await registered.DisposeAsync();
            await stranger.DisposeAsync();
        }
    }

    static FileIndex.VolumeScanCreation CreateCreation(SharedScanFixture fixture)
    {
        var options = fixture.Options(fixture.Volume);
        var resolved = RootResolution.Resolve(RootKind.PrepareOpenOptions(options));
        return new FileIndex.VolumeScanCreation(resolved, options,
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(fixture.CacheDirectoryPath)), new FileIndex.IndexHooks());
    }
}
