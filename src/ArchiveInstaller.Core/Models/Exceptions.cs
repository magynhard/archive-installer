namespace ArchiveInstaller.Core;

public class ArchiveError(string message, Exception? inner = null) : Exception(message, inner);

public sealed class UnsafeArchiveError(string message) : ArchiveError(message);

public sealed class PrivilegedError(string message, bool cancelled = false, Exception? inner = null)
    : Exception(message, inner)
{
    public bool Cancelled { get; } = cancelled;
}

public sealed class UpdateError(string message, Exception? inner = null) : Exception(message, inner);
