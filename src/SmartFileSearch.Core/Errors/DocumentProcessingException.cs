namespace SmartFileSearch.Core.Errors;

/// <summary>Represents an expected document or index failure described by <see cref="Code"/>.</summary>
/// <remarks>Callers use the code for recovery and localized messages. Cancellation uses <see cref="OperationCanceledException"/>.</remarks>
public sealed class DocumentProcessingException : Exception
{
    /// <summary>Creates a failure with its classification, diagnostic message, and optional details.</summary>
    public DocumentProcessingException(
        DocumentErrorCode code, string message, Exception? innerException = null, long? requiredBytes = null)
        : base(message, innerException)
    {
        Code = code;
        RequiredBytes = requiredBytes;
    }

    /// <summary>The classification of the failure.</summary>
    public DocumentErrorCode Code { get; }

    /// <summary>The required storage for <see cref="DocumentErrorCode.InsufficientDiskSpace"/>, when known.</summary>
    public long? RequiredBytes { get; }
}
