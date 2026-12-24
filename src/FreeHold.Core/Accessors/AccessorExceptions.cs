namespace FreeHold.Core.Accessors;

/// <summary>The data store failed. After a write, it is unknown whether the change was saved.</summary>
public sealed class DataStoreException(string message, Exception innerException)
    : Exception(message, innerException);

/// <summary>There is no room left to store file content.</summary>
public sealed class StorageFullException(Exception? innerException = null)
    : Exception("The file storage is full.", innerException);
