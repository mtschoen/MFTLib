using System.Text.RegularExpressions;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     A failure while reading one directory entry names the entry path and keeps its inner exception.
/// </summary>
public sealed partial class EnumerationProducerTests
{
    [TestMethod]
    public void DirectoryRead_UnexpectedPerEntryBufferFailure_WrapsWithEntryPathAndInnerException()
    {
        const string badName = "bad";
        var source = new SingleEntryDirectorySource(_treeRoot, badName, isDirectory: true);
        var options = new EnumerationProducerOptions
        {
            DirectorySource = source,
            RootDirectory = _treeRoot,
            Root = new VolumeKey('T'),
            DirectoryWalk = DirectoryWalkOptions.Admit(new DirectoryWalkOptions
            {
                PrunedDirectoryNamePatterns = [new ThrowingPattern()]
            })
        };
        var reader = new EnumerationDirectoryReader(options);

        var thrown = Assert.ThrowsExactly<InvalidOperationException>(
            () => reader.Read(new EnumerationDirectoryWork(_treeRoot, 0), CancellationToken.None));

        var expectedPath = Path.Join(_treeRoot, badName);
        Assert.Contains(expectedPath, thrown.Message);
        Assert.IsInstanceOfType<ArgumentException>(thrown.InnerException);
    }

    [TestMethod]
    public async Task OpenAsync_UnexpectedPerEntryBufferFailure_ReportsProducerFailedWithEntryPath()
    {
        const string badName = "bad";
        var source = new SingleEntryDirectorySource(_treeRoot, badName, isDirectory: true);
        var options = Fixture.Options(producer: ProducerSelection.WalkOnly) with
        {
            DirectorySource = source,
            DirectoryWalk = new DirectoryWalkOptions
            {
                PrunedDirectoryNamePatterns = [new ThrowingPattern()]
            }
        };

        await using var index = await FileIndex.OpenAsync(options, TestContext.CancellationToken);

        Assert.AreEqual(RootState.Failed, index.Status.State);
        Assert.IsNotNull(index.Status.Failure);
        Assert.AreEqual(RootFailureKind.ProducerFailed, index.Status.Failure.Kind);
        Assert.Contains(Path.Join(_treeRoot, badName), index.Status.Failure.Message);
    }

    [TestMethod]
    public void ShouldWrapEntryFailure_ExcludesCancellationAndSkippedSubtreeExceptions()
    {
        Assert.IsFalse(EnumerationDirectoryReader.ShouldWrapEntryFailure(new OperationCanceledException()));
        Assert.IsFalse(EnumerationDirectoryReader.ShouldWrapEntryFailure(new UnauthorizedAccessException()));
        Assert.IsFalse(EnumerationDirectoryReader.ShouldWrapEntryFailure(new DirectoryNotFoundException()));
        Assert.IsFalse(EnumerationDirectoryReader.ShouldWrapEntryFailure(new IOException()));

        Assert.IsTrue(EnumerationDirectoryReader.ShouldWrapEntryFailure(new ArgumentException("bad")));
        Assert.IsTrue(EnumerationDirectoryReader.ShouldWrapEntryFailure(new InvalidOperationException("bad")));
        Assert.IsTrue(EnumerationDirectoryReader.ShouldWrapEntryFailure(new FormatException("bad")));
    }

    [TestMethod]
    public void WrapEntryFailure_NamesEntryPathOrFallsBackToDirectoryPathWhenEntryNameIsEmpty()
    {
        var inner = new ArgumentException("bad entry");
        var withName = EnumerationDirectoryReader.WrapEntryFailure(_treeRoot, "child.txt", inner);
        Assert.Contains(Path.Join(_treeRoot, "child.txt"), withName.Message);
        Assert.Contains("bad entry", withName.Message);
        Assert.AreSame(inner, withName.InnerException);

        var withoutName = EnumerationDirectoryReader.WrapEntryFailure(_treeRoot, ReadOnlySpan<char>.Empty, inner);
        Assert.Contains(_treeRoot, withoutName.Message);
        Assert.Contains("bad entry", withoutName.Message);
        Assert.AreSame(inner, withoutName.InnerException);
    }

    /// <summary>A pruning pattern whose match throws, as a consumer's pattern can (a match timeout, for example).</summary>
    sealed class ThrowingPattern : Regex
    {
        public ThrowingPattern()
        {
            pattern = "throws";
            capsize = 1;
            factory = new ThrowingFactory();
        }

        sealed class ThrowingFactory : RegexRunnerFactory
        {
            protected override RegexRunner CreateInstance() => throw new ArgumentException("the pattern failed");
        }
    }

    sealed class SingleEntryDirectorySource(string rootDirectory, string entryName, bool isDirectory) : IDirectorySource
    {
        public void Read<TConsumer>(string path, TConsumer consumer) where TConsumer : struct, IDirectoryEntryConsumer
        {
            consumer.BeforeAdvance();
            if (DirectoryPathPolicy.Comparer.Equals(path, rootDirectory))
            {
                var attributes = isDirectory ? FileAttributes.Directory : FileAttributes.Normal;
                consumer.Accept(new DirectoryEntry(entryName, isDirectory, attributes, 0,
                    new DateTimeOffset(MemoryDirectoryTree.DefaultLastWriteTimeUtc)));
                consumer.BeforeAdvance();
            }
        }

        public bool TryReadDirectory(string path, out FileAttributes attributes, out DateTime? lastWriteTimeUtc)
        {
            attributes = FileAttributes.Directory;
            lastWriteTimeUtc = MemoryDirectoryTree.DefaultLastWriteTimeUtc;
            return true;
        }
    }
}
