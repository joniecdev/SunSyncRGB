namespace SunSyncRGB.Shared.Ipc;

/// <summary>
/// Hard limits applied to the line-delimited JSON protocol spoken over the local Named Pipes.
/// </summary>
public static class IpcLimits
{
    /// <summary>
    /// Maximum size (in UTF-8 bytes, excluding the terminating '\n') of a single request line accepted by the
    /// service. Longer lines are rejected before any JSON deserialization takes place and the connection is closed.
    /// </summary>
    public const int MaxRequestLineBytes = 4096;

    /// <summary>
    /// Maximum size of a single response / event line accepted by the Tray (status snapshots contain profile lists).
    /// </summary>
    public const int MaxResponseLineBytes = 1024 * 1024;

    /// <summary>
    /// A command-pipe client that does not deliver a complete request line within this time is disconnected,
    /// so idle local clients cannot exhaust the pipe instances.
    /// </summary>
    public static readonly TimeSpan CommandClientIdleTimeout = TimeSpan.FromSeconds(15);
}
