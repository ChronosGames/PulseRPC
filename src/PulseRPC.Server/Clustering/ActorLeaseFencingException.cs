using System;

namespace PulseRPC.Server.Clustering;

/// <summary>A request rejected by Actor lease fencing before business dispatch.</summary>
internal sealed class ActorLeaseFencingException : InvalidOperationException
{
    internal ActorLeaseFencingException(string message)
        : base(message)
    {
    }
}
