using System.Diagnostics.CodeAnalysis;

namespace MFTLib.Index;

/// <summary>
///     <see cref="FileEntry.OpenStream" /> was asked for the file bytes of a directory: the index records the entry as
///     a directory, or the path of a walked entry names a directory now. It derives from <see cref="IOException" />,
///     so a handler for that type handles it. The message includes the entry's <see cref="FileEntry.ToString" />
///     text, and <see cref="Exception.InnerException" /> holds the operating system's refusal when one was made.
/// </summary>
[SuppressMessage("Roslynator", "RCS1194",
    Justification = "Only the library raises it, always with a message that names the entry; " +
                    "the standard overloads would construct one that names none.")]
public sealed class EntryIsDirectoryException : IOException
{
    /// <summary>Records one refused stream over a directory.</summary>
    /// <param name="message">The entry and why it has no file to stream.</param>
    /// <param name="innerException">The operating system's refusal, or null when nothing was opened.</param>
    internal EntryIsDirectoryException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
