namespace PulseRPC.Server;

/// <summary>
/// Service state enumeration.
/// </summary>
public enum ServiceState : byte
{
    /// <summary>
    /// Registered but not active.
    /// </summary>
    Registered = 1,

    /// <summary>
    /// Accepting requests.
    /// </summary>
    Active = 2,

    /// <summary>
    /// Temporarily disabled.
    /// </summary>
    Paused = 3,

    /// <summary>
    /// Removed from registry.
    /// </summary>
    Unregistered = 4
}
