using System.Reflection;
using MFTLib.Index;
#if QUERY_TEST_INSTRUMENTATION
using MFTLib.Tests.Index;
#endif
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

[TestClass]
public sealed class QueryInstrumentationTests
{
    const string ExpectationEnvironmentVariable = "MFTLIB_EXPECT_QUERY_TESTS";

    public TestContext TestContext { get; set; } = null!;

    static string RecordedLibraryPath
    {
        get
        {
            var recorded = typeof(QueryInstrumentationTests).Assembly
                .GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(attribute => attribute.Key == "MFTLib.UninstrumentedOutput")?.Value;
            if (string.IsNullOrEmpty(recorded) || !File.Exists(recorded))
            {
                Assert.Fail($"Expected MFTLib.UninstrumentedOutput metadata to name an existing assembly, got '{recorded ?? "<null>"}'.");
            }

            return recorded;
        }
    }

    [TestMethod]
    [TestCategory("QueryInstrumentation")]
    public void QueryInstrumentationSentinel_MatchesExpectedBuildFlavour()
    {
        var expectation = Environment.GetEnvironmentVariable(ExpectationEnvironmentVariable);
        if (string.IsNullOrEmpty(expectation) || string.Equals(expectation, "0", StringComparison.Ordinal))
        {
#if QUERY_TEST_INSTRUMENTATION
            Assert.Fail(
                $"QUERY_TEST_INSTRUMENTATION is defined, but {ExpectationEnvironmentVariable} is '{expectation ?? "<unset>"}'.");
#else
            QueryInstrumentationMetadata.AssertClean(File.ReadAllBytes(typeof(FileIndex).Assembly.Location));
            QueryInstrumentationMetadata.AssertClean(File.ReadAllBytes(RecordedLibraryPath));
#endif
            return;
        }

        if (!string.Equals(expectation, "1", StringComparison.Ordinal))
        {
            Assert.Fail(
                $"{ExpectationEnvironmentVariable} must be unset, '0' or '1', got '{expectation}'.");
        }

#if !QUERY_TEST_INSTRUMENTATION
        Assert.Fail(
            $"{ExpectationEnvironmentVariable} is '1', but QUERY_TEST_INSTRUMENTATION is not defined.");
#else
        var moment = new DateTime(2026, 9, 2, 0, 0, 0, DateTimeKind.Utc);
        using var builder = new SyntheticBlockBuilder();
        var root = builder.AddRoot();
        var directory = builder.AddRow("dir", root, RowFlags.InUse | RowFlags.Directory, 0, moment, 0);
        var file = builder.AddRow("alpha.txt", directory, RowFlags.InUse, 1, moment, 0);
        builder.AddRow("ALPHA.txt", directory, RowFlags.InUse, 1, moment, 0);
        builder.Complete(moment);

        using var block = builder.OpenForReading(out var validation);
        Assert.IsNull(validation);
        Assert.IsNotNull(block);

        var regionBefore = block.NameRegionAccessCount;
        Assert.AreEqual("alpha.txt", NamePool.ReadRowName(block, file).ToString());
        Assert.IsGreaterThan(regionBefore, block.NameRegionAccessCount);

        var linksBefore = block.ChainLinkVisitCount;
        var callbacks = 0;
        Assert.IsTrue(NamePool.TryFindOrdinal(block, "alpha.txt", TestContext.CancellationToken, out _,
            checkpointObserver: () => callbacks++));
        Assert.IsGreaterThan(linksBefore, block.ChainLinkVisitCount);
        Assert.IsGreaterThan(0, callbacks);

        using var membership = new SubtreeMembership(block, root);
        var parentReadsBefore = membership.ParentReads;
        Assert.IsTrue(membership.Contains(file));
        Assert.IsGreaterThan(parentReadsBefore, membership.ParentReads);

        foreach (var path in new[] { typeof(FileIndex).Assembly.Location, RecordedLibraryPath })
        {
            var rejection = Assert.ThrowsExactly<InvalidDataException>(() =>
                QueryInstrumentationMetadata.AssertClean(File.ReadAllBytes(path)));
            StringAssert.Contains(rejection.Message, "MFTLib.dll contains query test instrumentation");
            StringAssert.Contains(rejection.Message, "_nameRegionAccessCount");
            StringAssert.Contains(rejection.Message, "_chainLinkVisitCount");
            StringAssert.Contains(rejection.Message, "_parentReads");
            StringAssert.Contains(rejection.Message, "CountNameRegionAccess");
            StringAssert.Contains(rejection.Message, "CountChainLinkVisit");
            StringAssert.Contains(rejection.Message, "System.Action");
        }
#endif
    }

#if !QUERY_TEST_INSTRUMENTATION
    [TestMethod]
    public void ShippingLibrary_ContainsNoQueryTestInstrumentation_AndReaderRejectsInvalidImages()
    {
        QueryInstrumentationMetadata.AssertClean(File.ReadAllBytes(RecordedLibraryPath));

        var emptyRejection = Assert.ThrowsExactly<InvalidDataException>(() =>
            QueryInstrumentationMetadata.AssertClean([]));
        StringAssert.Contains(emptyRejection.Message, "Invalid MFTLib metadata image");

        var wrongIdentity = Assert.ThrowsExactly<InvalidDataException>(() =>
            QueryInstrumentationMetadata.AssertClean(File.ReadAllBytes(typeof(QueryInstrumentationTests).Assembly.Location)));
        StringAssert.Contains(wrongIdentity.Message, "expected assembly identity 'MFTLib'");
    }
#endif
}
