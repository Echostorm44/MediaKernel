using System;
using System.IO;

namespace MediaKernel.Core.Metadata;

/// <summary>Cleanup for the temporary a writer builds beside the file it is replacing.</summary>
internal static class TemporaryFile
{
    /// <summary>
    /// Deletes <paramref name="path"/> if it can, and says nothing if it cannot.
    /// </summary>
    /// <remarks>
    /// For use in a <c>catch</c> or <c>finally</c>, where an exception from the delete would
    /// replace the one explaining why the write failed. A virus scanner or an indexer holding the
    /// temporary is enough to cause that. The caller's file is intact either way, so a leftover
    /// temporary is the lesser problem.
    /// </remarks>
    public static void TryDelete(string path)
    {
        try
        {
            // No File.Exists check: deleting a file that is not there is not an error.
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
