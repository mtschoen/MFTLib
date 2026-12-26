using MFTLib.Index;
using MFTLib.Tests.Index;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     A temporary tree of real folders whose names Windows normalization rewrites (<c>dir </c>, <c>x.</c>), each next to
///     the sibling an ordinary path would open instead. Every folder it adds holds <c>file.txt</c>, whose content is the
///     folder's own relative path, so a read says which folder it reached.
/// </summary>
sealed class LiteralFolderTree : IDisposable
{
    const string ExtendedPrefix = @"\\?\";
    internal const string FileName = "file.txt";

    readonly TempDirectory _temporary = new("mftlib-literal");
    readonly List<string> _links = [];

    public LiteralFolderTree(params string[] folders)
    {
        Parent = _temporary.Path;
        try
        {
            Parent = PlatformFinalPath.Resolve(_temporary.Path).Path ?? _temporary.Path;
            foreach (var folder in folders)
            {
                Directory.CreateDirectory(Extended(folder));
                File.WriteAllText(Extended(folder + @"\" + FileName), folder);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>The tree's own folder, an ordinary path.</summary>
    public string Parent { get; }

    /// <summary>The path rows render for <paramref name="relative" />.</summary>
    public string Rendered(string relative) => Parent + @"\" + relative;

    /// <summary>The path that names exactly <paramref name="relative" /> on the host.</summary>
    public string Extended(string relative) => ExtendedPrefix + Rendered(relative);

    /// <summary>Adds a junction; the trailing separator keeps a final space in its target.</summary>
    public void Link(string link, string target)
    {
        FileIndexRootResolutionTests.CreateLink(Rendered(link), Rendered(target) + @"\");
        _links.Add(Rendered(link));
    }

    public void Dispose()
    {
        try
        {
            // A recursive delete through the extended-length form refuses a junction, so each link goes first.
            _links.ForEach(Directory.Delete);
        }
        finally
        {
            try
            {
                // Only the extended-length form deletes these names.
                Directory.Delete(ExtendedPrefix + _temporary.Path, recursive: true);
            }
            finally
            {
                _temporary.Dispose();
            }
        }
    }
}
