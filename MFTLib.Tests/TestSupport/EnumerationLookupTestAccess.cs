using MFTLib.Index;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     Resolves an entry by full path with a linear scan of the first root's rows, so a test can look an
///     entry up without going through the lookup engine.
/// </summary>
static class EnumerationLookupTestAccess
{
    public static FileEntry? FindByPath(RootBlock[] snapshot, string fullPath)
    {
        var block = snapshot[0].Block;
        for (var rowIndex = 0u; rowIndex < block.Header.RowCount; rowIndex++)
        {
            var entry = FileEntry.Create(snapshot[0], rowIndex);
            if (string.Equals(entry.Path, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }

        return null;
    }
}
