namespace FreeHold.Core.Accessors;

/// <summary>The data store failed. After a write, it is unknown whether the change was saved.</summary>
public sealed class DataStoreException(string message, Exception innerException)
    : Exception(message, innerException);

/// <summary>There is no room left to store file content.</summary>
public sealed class StorageFullException(Exception? innerException = null)
    : Exception("The file storage is full.", innerException);

/// <summary>A folder cannot be used: a file has the name of one of its parts, or one of them is a link.</summary>
public sealed class FolderUnavailableException() : Exception("The folder cannot be used.");

/// <summary>Another call is already receiving this upload, and it does not stand where this one continues.</summary>
public sealed class UploadInProgressException() : Exception("The upload is already being received.");

/// <summary>An upload was continued from a place other than where it stopped.</summary>
public sealed class OffsetMismatchException(long received) : Exception("The upload does not continue from there.")
{
    /// <summary>How much of the file has been received.</summary>
    public long Received { get; } = received;
}

/// <summary>An upload was given up: it stopped arriving, or a newer call took it over.</summary>
public sealed class UploadStalledException() : Exception("The upload stopped arriving.");

/// <summary>The database refused a change because the account lacks the right to make it.</summary>
public sealed class DatabaseAccessDeniedException(Exception innerException)
    : Exception("The database account may not change the tables.", innerException);
