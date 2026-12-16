namespace MFTLib.Index;

/// <summary>Options an open has validated and completed, with the root they name: never null, whichever source supplies it.</summary>
readonly record struct PreparedOpen(FileIndexOptions Options, RootKey Root);
