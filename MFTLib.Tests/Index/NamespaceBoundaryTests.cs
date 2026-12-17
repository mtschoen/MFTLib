using ArchUnitNET.Domain;
using ArchUnitNET.Fluent.Syntax.Elements.Types;
using ArchUnitNET.Loader;
using MFTLib.Index;
using MFTLib.Tests.NativeInterop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static ArchUnitNET.Fluent.ArchRuleDefinition;

namespace MFTLib.Tests.Index;

/// <summary>
///     MFTLib#118. The packed index is substrate-neutral by design: the block format, queries,
///     snapshots, mutation and the enumeration producer must not reach into the MFT, broker,
///     elevation or interop code. That is a namespace boundary, and because this repository uses
///     a flat <c>MFTLib</c> namespace, <c>namespace MFTLib.Index</c> resolves every one of those
///     types with no <c>using</c> at all, so the boundary can be crossed by accident and no
///     import-based lint can see it. This test reads the built assembly's IL instead.
/// </summary>
/// <remarks>
///     Known and accepted gap: a <c>const</c> inlined from a forbidden type leaves no IL
///     reference, so this rule cannot see it. Everything else (fields, parameters, return types,
///     locals, method calls, attributes, generic arguments) does leave one.
/// </remarks>
[TestClass]
public class NamespaceBoundaryTests
{
    // ResideInNamespaceMatching uses anchored regexes to select only these exact namespaces.
    // One forbidden namespace pattern keeps every allowlist exclusion under the same And chain.
    const string IndexNamespacePattern = @"^MFTLib\.Index$";
    const string ForbiddenNamespacePattern = @"^MFTLib(\.Interop|\.NativeInterop)?$";
    const string SharedInteropNamespace = "MFTLib.NativeInterop";

    static readonly System.Reflection.Assembly ProductionAssembly = typeof(FileIndex).Assembly;

    // Loaded once. The production-only rules restrict their subject types to ProductionAssembly, so the
    // fixture types the test assembly adds are visible only to the negative controls.
    static readonly Architecture ProductionAndFixtureArchitecture =
        new ArchLoader().LoadAssembly(ProductionAssembly)
            .LoadAssembly(typeof(NamespaceBoundaryTests).Assembly).Build();

    /// <summary>
    ///     The journal value types the index legitimately consumes, by full name, one reason each.
    ///     Growing this list is a review decision, not a mechanical edit: every addition widens
    ///     what the index is allowed to know about.
    /// </summary>
    static TypesShouldConjunctionWithDescription BoundaryRule(bool productionOnly)
    {
        var forbidden = Types().That()
            .ResideInNamespaceMatching(ForbiddenNamespacePattern)
            .And().DoNotResideInNamespace(SharedInteropNamespace)
            // ArchUnitNET 0.13.4: DoNotHaveFullName(string) excludes one exact full type name.
            // The journal batch a JournalMutator applies is a value type, not a substrate. It
            // carries no volume handle and no native dependency.
            .And().DoNotHaveFullName("MFTLib.UsnJournalEntry")
            // The journal cursor (identifier plus next USN) that crosses between the index,
            // block header, watch targets, and journal batches; a plain value record with no handle.
            .And().DoNotHaveFullName("MFTLib.UsnJournalCursor")
            // The journal sizing the index reports but does not own; a plain value record of two longs.
            .And().DoNotHaveFullName("MFTLib.UsnJournalSettings")
            // The reason flags on a journal entry. A plain [Flags] enum of uint.
            .And().DoNotHaveFullName("MFTLib.UsnReason");

        var subjects = Types().That().ResideInNamespaceMatching(IndexNamespacePattern);
        return (productionOnly ? subjects.And().ResideInAssembly(ProductionAssembly) : subjects)
            .Should().NotDependOnAny(forbidden)
            .Because("the packed index is substrate-neutral and may only use the explicitly shared " +
                     "native boundary, and must not reach into the MFT, broker, elevation or unshared interop code");
    }

    /// <summary>Checks the namespace boundary against the production assembly alone.</summary>
    [TestMethod]
    public void MFTLibIndex_DoesNotDependOnTheFlatNamespaceOrInterop()
    {
        var rule = BoundaryRule(productionOnly: true);
        if (rule.HasNoViolations(ProductionAndFixtureArchitecture))
        {
            return;
        }

        Assert.Fail(string.Join(Environment.NewLine,
            rule.Evaluate(ProductionAndFixtureArchitecture).Select(result => result.Description)));
    }

    /// <summary>
    ///     The negative control MFTLib#118 makes mandatory. The same rule object, evaluated over an
    ///     architecture that also holds <see cref="NamespaceBoundaryViolationFixture" />, must
    ///     report a violation and must name that fixture. If this ever passes for a different
    ///     reason, the fixture and forbidden type assertions prevent an unrelated violation from
    ///     satisfying the control.
    /// </summary>
    [TestMethod]
    public void TheBoundaryRule_ReportsADeliberateViolation()
    {
        var rule = BoundaryRule(productionOnly: false);

        Assert.IsFalse(rule.HasNoViolations(ProductionAndFixtureArchitecture),
            "the rule must report the deliberate violation in NamespaceBoundaryViolationFixture");

        var descriptions = string.Join(Environment.NewLine,
            rule.Evaluate(ProductionAndFixtureArchitecture).Select(result => result.Description));
        Assert.Contains(nameof(NamespaceBoundaryViolationFixture), descriptions);
        Assert.Contains("MftRecord", descriptions);
    }

    static TypesShouldConjunctionWithDescription NativeInteropBoundaryRule(bool productionOnly)
    {
        var subjects = Types().That().ResideInNamespace(SharedInteropNamespace)
            .Or().ResideInNamespace("MFTLib.Tests.NativeInterop");
        return (productionOnly ? InProduction(subjects) : subjects)
            .Should().NotDependOnAny(Types().That().ResideInNamespaceMatching(IndexNamespacePattern))
            .Because("native interop is shared by the index and must not depend on it");
    }

    [TestMethod]
    public void NativeInterop_DoesNotDependOnIndex()
    {
        var rule = NativeInteropBoundaryRule(productionOnly: true);
        if (!rule.HasNoViolations(ProductionAndFixtureArchitecture))
        {
            Assert.Fail(string.Join(Environment.NewLine,
                rule.Evaluate(ProductionAndFixtureArchitecture).Select(result => result.Description)));
        }
    }

    [TestMethod]
    public void NativeInteropBoundary_ReportsTheDeliberateIndexReference()
    {
        var rule = NativeInteropBoundaryRule(productionOnly: false);
        var descriptions = string.Join(Environment.NewLine,
            rule.Evaluate(ProductionAndFixtureArchitecture).Select(result => result.Description));
        Assert.Contains(nameof(NativeInteropBoundaryViolationFixture), descriptions);
        Assert.Contains(nameof(VolumeKey), descriptions);
    }

    static GivenTypesConjunction OwnedTypes(params string[] names)
    {
        var selection = Types().That().HaveFullNameContaining("MFTLib." + names[0]);
        foreach (var name in names.Skip(1))
        {
            selection = selection.Or().HaveFullNameContaining("MFTLib." + name);
        }
        return selection;
    }

    static GivenTypesConjunction SourceTypes() => OwnedTypes(
        "DirectProgress", "FreedRowTrust", "LocalMftBlockProducer",
        "MftBlockRowWriter", "MftBlockScan", "BlockStamp",
        "MftDumpBlockProducer", "MftDumpRecordValidation",
        "MftRecordBatchSource",
        "MftBlockCapacity", "ParseThreadAllocator", "ParseThreadRegistration",
        "IVolumeAccess", "LiveVolumeAccess", "ISourceOperationReporter", "BlockWriteProgress",
        "BlockScanPhase", "BlockWriteReporting", "BlockWriteResult",
        "MftBlockProgressAdapter", "MftBlockValidation", "MftBlockProducerPipeline",
        "Index.SourcesBoundaryViolationFixture");

    static GivenTypesConjunction BrokerTypes() => OwnedTypes(
        "Broker", "IBroker", "JournalBrokerHost", "HostPipeWriter",
        "ChannelOperationKind", "ChannelOperationState", "ClientDisconnectedException",
        "RealBlockSectionWriter", "IBlockSectionWriter",
        "DefaultElevatedEntryRunner", "ElevatedEntryPoint",
        "NamedPipeBrokerPipeFactory");

    static GivenTypesConjunction InProduction(GivenTypesConjunction types) =>
        Types().That().Are(types).And().ResideInAssembly(ProductionAssembly);

    static TypesShouldConjunctionWithDescription SourceBoundaryRule(bool productionOnly) =>
        (productionOnly ? InProduction(SourceTypes()) : Types().That().Are(SourceTypes())).Should().NotDependOnAny(BrokerTypes())
            .Because("source-owned scan plumbing must not depend on broker-owned types");

    [TestMethod]
    public void Sources_DoNotDependOnBrokerOwnedTypes()
    {
        Assert.IsNotEmpty(InProduction(SourceTypes()).GetObjects(ProductionAndFixtureArchitecture),
            "SourceTypes must match production types.");
        Assert.IsNotEmpty(InProduction(BrokerTypes()).GetObjects(ProductionAndFixtureArchitecture),
            "BrokerTypes must match production types.");
        var rule = SourceBoundaryRule(productionOnly: true);
        Assert.IsTrue(rule.HasNoViolations(ProductionAndFixtureArchitecture),
            string.Join(Environment.NewLine,
                rule.Evaluate(ProductionAndFixtureArchitecture).Select(result => result.Description)));
    }

    [TestMethod]
    public void SourceBoundary_ReportsTheDeliberateBrokerReference()
    {
        Assert.IsNotEmpty(InProduction(SourceTypes()).GetObjects(ProductionAndFixtureArchitecture),
            "SourceTypes must match production types.");
        Assert.IsNotEmpty(InProduction(BrokerTypes()).GetObjects(ProductionAndFixtureArchitecture),
            "BrokerTypes must match production types.");
        var rule = SourceBoundaryRule(productionOnly: false);
        Assert.IsFalse(rule.HasNoViolations(ProductionAndFixtureArchitecture));
        var descriptions = string.Join(Environment.NewLine,
            rule.Evaluate(ProductionAndFixtureArchitecture).Select(result => result.Description));
        Assert.Contains("SourcesBoundaryViolationFixture", descriptions);
        Assert.Contains("BrokerMftBlockProducer", descriptions);
    }
}
