using System.Security.Claims;
using PulseRPC.Authentication;
using PulseRPC.Clustering;
using PulseRPC.Server.Contexts;
using PulseRPC.Server.Security;

namespace PulseRPC.Server.Clustering;

/// <summary>
/// 跨请求共享的调用者身份：按连接（本地认证模板）或按一次节点转发（上游快照）创建一次，
/// 之后的请求上下文只引用它。身份对象在首次访问时物化，向下游转发时复用已有快照。
/// </summary>
internal sealed class CallerIdentity : IDeferredIdentity
{
    private static readonly IReadOnlyDictionary<string, string> EmptyClaims = new Dictionary<string, string>();
    private static readonly IReadOnlySet<string> EmptySet = new HashSet<string>();

    private readonly NodeCallerContextSnapshot? _received;
    private readonly string? _authenticationConnectionId;
    private readonly object _gate = new();
    private bool _restored;
    private ClaimsPrincipal? _user;
    private AuthenticationContext? _authentication;
    private IReadOnlyDictionary<string, string> _claims = EmptyClaims;
    private IReadOnlySet<string>? _permissions;
    private IReadOnlySet<string>? _roles;
    private NodeCallerContextSnapshot? _forward;
    private (ClaimsPrincipal? User, string? UserId, string CallerId, IReadOnlySet<string> Permissions, IReadOnlySet<string> Roles, DateTime? ExpiresAt) _forwardSource;

    private CallerIdentity(NodeCallerContextSnapshot? received, string? authenticationConnectionId)
    {
        _received = received;
        _authenticationConnectionId = authenticationConnectionId;
    }

    /// <summary>本地认证连接：身份属性由上下文模板直接持有，这里只缓存转发快照。</summary>
    public static CallerIdentity Local() => new(null, null);

    /// <summary>上游节点转发来的调用者：按需恢复 <see cref="ClaimsPrincipal"/> 与认证上下文。</summary>
    public static CallerIdentity FromSnapshot(NodeCallerContextSnapshot received, string? authenticationConnectionId)
        => new(received ?? throw new ArgumentNullException(nameof(received)), authenticationConnectionId);

    public ClaimsPrincipal? User { get { EnsureRestored(); return _user; } }

    public IAuthenticationContext? AuthenticationContext { get { EnsureRestored(); return _authentication; } }

    public IReadOnlyDictionary<string, string> Claims { get { EnsureRestored(); return _claims; } }

    public IReadOnlySet<string> Permissions => _permissions ??= ToSet(_received?.Permissions);

    public IReadOnlySet<string> Roles => _roles ??= ToSet(_received?.Roles);

    /// <summary>
    /// 发往下游节点的调用者快照。上游快照原样复用；本地身份只捕获一次，
    /// 同一模板派生的请求共享同一组身份对象，任一被覆盖时重新捕获。
    /// </summary>
    public NodeCallerContextSnapshot GetForwardSnapshot(IPulseContext context)
    {
        if (_received is not null) return _received;
        var source = (context.User, context.UserId, context.CallerId, context.Permissions, context.Roles, context.ExpiresAt);
        lock (_gate)
        {
            if (_forward is null || !ReferenceEquals(_forwardSource.User, source.User) ||
                !string.Equals(_forwardSource.UserId, source.UserId, StringComparison.Ordinal) ||
                !string.Equals(_forwardSource.CallerId, source.CallerId, StringComparison.Ordinal) ||
                !ReferenceEquals(_forwardSource.Permissions, source.Permissions) ||
                !ReferenceEquals(_forwardSource.Roles, source.Roles) ||
                _forwardSource.ExpiresAt != source.ExpiresAt)
            {
                _forward = TransportBackedNodeLink.CaptureCaller(context);
                _forwardSource = source;
            }
            return _forward;
        }
    }

    private void EnsureRestored()
    {
        if (Volatile.Read(ref _restored)) return;
        lock (_gate)
        {
            if (_restored) return;
            if (_received is { } caller)
            {
                var identities = caller.Identities.Select(ClusterInternalHub.RestoreIdentity).ToArray();
                var principal = identities.Length == 0 ? null : new ClaimsPrincipal(identities);
                if (!string.IsNullOrEmpty(caller.UserId))
                {
                    var name = principal?.Identity?.Name;
                    if (string.IsNullOrEmpty(name))
                        name = string.IsNullOrEmpty(caller.CallerId) ? caller.UserId : caller.CallerId;
                    var authentication = new AuthenticationContext(_authenticationConnectionId ?? $"forwarded:{caller.CallerId}");
                    authentication.SetClientAuthentication(caller.UserId, name!, token: null, principal: principal);
                    _authentication = authentication;
                }

                var claims = new Dictionary<string, string>(StringComparer.Ordinal);
                if (principal is not null)
                {
                    foreach (var claim in principal.Claims)
                    {
                        if (claim.Type != ClaimTypes.Role) claims[claim.Type] = claim.Value;
                    }
                }
                _user = principal;
                _claims = claims;
            }
            Volatile.Write(ref _restored, true);
        }
    }

    private static IReadOnlySet<string> ToSet(string[]? values)
        => values is { Length: > 0 } ? new HashSet<string>(values, StringComparer.Ordinal) : EmptySet;
}
