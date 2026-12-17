namespace MFTLib.Index;

/// <summary>Where a journal change happened: the row's name, and its full path when the ancestry reaches the root.</summary>
/// <param name="Path">The full path, or null when the parent chain could not be walked up to the root.</param>
/// <param name="Name">The row's own name.</param>
readonly record struct ChangeSite(string? Path, string Name);
