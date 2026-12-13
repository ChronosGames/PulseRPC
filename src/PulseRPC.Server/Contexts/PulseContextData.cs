using System.Diagnostics;
using System.Security.Claims;
using PulseRPC.Authentication;
using PulseRPC.Server.Health; using PulseRPC.Server.Processing; using PulseRPC.Server.Channels; using PulseRPC.Server.Services; using PulseRPC.Server.Services.Scheduling;
using PulseRPC.Shared;

namespace PulseRPC.Server.Contexts;

/// <summary>
/// Request context data that combines RPC, authentication, and transport information
/// into a single source of truth for all request context information.
/// </summary>
public sealed record class PulseContextData : IPulseContext
{
    private readonly CancellationTokenSource? _cts;
    private bool _disposed;

    private static readonly IReadOnlyDictionary<string, string> EmptyMetadata =
        new Dictionary<string, string>();

    private static readonly IReadOnlySet<string> EmptySet =
        new HashSet<string>();

    // ═══════════════════════════════════════════════════════════════════════════
    // RPC Information
    // ═══════════════════════════════════════════════════════════════════════════

    /// <inheritdoc/>
    public Guid RequestId { get; init; }

    /// <inheritdoc/>
    public string? ConnectionId { get; init; }

    /// <inheritdoc/>
    public string ServiceName { get; init; } = string.Empty;

    /// <inheritdoc/>
    public string ServiceKey { get; init; } = string.Empty;

    /// <inheritdoc/>
    public string MethodName { get; init; } = string.Empty;

    /// <inheritdoc/>
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = EmptyMetadata;

    /// <inheritdoc/>
    public CancellationToken CancellationToken { get; init; }

    /// <inheritdoc/>
    public long StartTimestamp { get; init; }

    /// <inheritdoc/>
    public ActivityContext TraceContext { get; init; }

    /// <inheritdoc/>
    public ClaimsPrincipal? User { get => _user ?? Identity?.User; init => _user = value; }
    private ClaimsPrincipal? _user;

    /// <summary>
    /// 跨请求共享的身份来源：按连接模板或按一次节点转发创建一次，`with` 复制出的请求上下文共享它，
    /// 未显式设置的身份属性在首次访问时才物化。
    /// </summary>
    internal IDeferredIdentity? Identity { get; init; }

    /// <inheritdoc/>
    public bool IsCancelled => CancellationToken.IsCancellationRequested;

    // ═══════════════════════════════════════════════════════════════════════════
    // Identity Information (from IServiceRequestContext)
    // ═══════════════════════════════════════════════════════════════════════════

    /// <inheritdoc/>
    public CallSourceType SourceType { get; init; } = CallSourceType.ExternalUser;

    /// <inheritdoc/>
    public string CallerId { get; init; } = string.Empty;

    /// <inheritdoc/>
    public string? UserId { get; init; }

    /// <inheritdoc/>
    public string SessionId { get => _sessionId ??= Guid.NewGuid().ToString("N"); init => _sessionId = value; }
    private string? _sessionId;

    /// <inheritdoc/>
    public string? Token { get; init; }

    /// <inheritdoc/>
    public IReadOnlySet<string> Permissions { get => _permissions ?? Identity?.Permissions ?? EmptySet; init => _permissions = value; }
    private IReadOnlySet<string>? _permissions;

    /// <inheritdoc/>
    public IReadOnlySet<string> Roles { get => _roles ?? Identity?.Roles ?? EmptySet; init => _roles = value; }
    private IReadOnlySet<string>? _roles;

    /// <inheritdoc/>
    public IReadOnlyDictionary<string, string> Claims { get => _claims ?? Identity?.Claims ?? EmptyMetadata; init => _claims = value; }
    private IReadOnlyDictionary<string, string>? _claims;

    /// <inheritdoc/>
    public string? IpAddress { get; init; }

    /// <inheritdoc/>
    public DateTime AuthenticatedAt { get; init; } = DateTime.UtcNow;

    /// <inheritdoc/>
    public DateTime? ExpiresAt { get; init; }

    /// <inheritdoc/>
    public IAuthenticationContext? AuthenticationContext { get => _authenticationContext ?? Identity?.AuthenticationContext; init => _authenticationContext = value; }
    private IAuthenticationContext? _authenticationContext;

    /// <inheritdoc/>
    public bool IsExpired => ExpiresAt.HasValue && DateTime.UtcNow > ExpiresAt.Value;

    // ═══════════════════════════════════════════════════════════════════════════
    // Transport Information
    // ═══════════════════════════════════════════════════════════════════════════

    /// <inheritdoc/>
    public IServerTransport? Transport { get; init; }

    /// <inheritdoc/>
    public string? ClientAddress => Transport?.RemoteEndPoint?.ToString() ?? IpAddress;

    // ═══════════════════════════════════════════════════════════════════════════
    // Custom Properties
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Custom properties dictionary for storing additional context data.
    /// 按需创建；从模板 `with` 复制出的请求上下文在首次写入前不会共享同一个字典。
    /// </summary>
    public IDictionary<string, object?> Properties => _properties ??= new Dictionary<string, object?>();
    private Dictionary<string, object?>? _properties;

    // ═══════════════════════════════════════════════════════════════════════════
    // Constructor
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Creates a new PulseContextData instance.
    /// </summary>
    public PulseContextData()
    {
    }

    /// <summary>
    /// Creates a new PulseContextData instance with a CancellationTokenSource for timeout management.
    /// </summary>
    private PulseContextData(CancellationTokenSource? cts)
    {
        _cts = cts;
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // Methods
    // ═══════════════════════════════════════════════════════════════════════════

    /// <inheritdoc/>
    public TimeSpan GetElapsedTime()
    {
        if (StartTimestamp == 0)
            return TimeSpan.Zero;

        var elapsed = Stopwatch.GetTimestamp() - StartTimestamp;
        return TimeSpan.FromTicks((long)(elapsed * (TimeSpan.TicksPerSecond / (double)Stopwatch.Frequency)));
    }

    /// <inheritdoc/>
    public string? GetHeader(string name)
    {
        return Metadata.TryGetValue(name, out var value) ? value : null;
    }

    /// <inheritdoc/>
    public bool HasPermission(string permission)
    {
        return Permissions.Contains(permission);
    }

    /// <inheritdoc/>
    public bool HasRole(string role)
    {
        return Roles.Contains(role);
    }

    /// <inheritdoc/>
    public bool HasAnyPermission(params string[] permissions)
    {
        return permissions.Any(p => Permissions.Contains(p));
    }

    /// <inheritdoc/>
    public bool HasAllPermissions(params string[] permissions)
    {
        return permissions.All(p => Permissions.Contains(p));
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed) return;

        _cts?.Dispose();
        _disposed = true;
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // Factory Methods
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Creates a new PulseContextData from an RPC message and transport.
    /// </summary>
    /// <param name="message">The RPC message</param>
    /// <param name="transport">The server transport</param>
    /// <param name="authContext">Optional authentication context</param>
    /// <param name="timeout">Request timeout</param>
    /// <param name="activity">Optional distributed tracing activity</param>
    /// <returns>A new PulseContextData instance</returns>
    public static PulseContextData Create(
        RpcMessage message,
        IServerTransport? transport,
        IAuthenticationContext? authContext,
        TimeSpan timeout,
        Activity? activity = null)
    {
        var cts = new CancellationTokenSource(timeout);

        var permissions = new HashSet<string>();
        var roles = new HashSet<string>();
        var claims = new Dictionary<string, string>();

        // Extract permissions from auth context
        if (authContext?.Scopes != null)
        {
            foreach (var scope in authContext.Scopes)
            {
                permissions.Add(scope);
            }
        }

        // Extract roles from principal
        if (authContext?.Principal != null)
        {
            foreach (var claim in authContext.Principal.Claims)
            {
                if (claim.Type == ClaimTypes.Role)
                {
                    roles.Add(claim.Value);
                }
                else
                {
                    claims[claim.Type] = claim.Value;
                }
            }
        }

        return new PulseContextData(cts)
        {
            // RPC info
            RequestId = message.RequestId,
            ConnectionId = transport?.Id,
            ServiceName = message.ServiceName,
            MethodName = message.MethodName,
            Metadata = message.Metadata ?? EmptyMetadata,
            CancellationToken = cts.Token,
            StartTimestamp = Stopwatch.GetTimestamp(),
            TraceContext = activity?.Context ?? default,
            User = authContext?.Principal,

            // Identity info
            SourceType = ResolveCallSource(authContext),
            CallerId = authContext?.Identity ?? transport?.Id ?? "Unknown",
            UserId = IsAuthenticatedClient(authContext) ? authContext!.Identity : null,
            Token = authContext?.Token,
            Permissions = permissions,
            Roles = roles,
            Claims = claims,
            IpAddress = transport?.RemoteEndPoint?.ToString(),
            AuthenticatedAt = authContext?.AuthenticationTime ?? DateTime.UtcNow,
            ExpiresAt = ResolveAuthenticationExpiry(authContext),
            AuthenticationContext = authContext,

            // Transport
            Transport = transport
        };
    }

    /// <summary>
    /// Creates a user context for authenticated users.
    /// </summary>
    public static PulseContextData CreateUserContext(
        string userId,
        string? connectionId = null,
        IReadOnlySet<string>? permissions = null,
        IReadOnlySet<string>? roles = null,
        string? token = null,
        DateTime? expiresAt = null,
        IServerTransport? transport = null)
    {
        return new PulseContextData
        {
            SourceType = CallSourceType.ExternalUser,
            UserId = userId,
            CallerId = userId,
            ConnectionId = connectionId ?? transport?.Id,
            Permissions = permissions ?? EmptySet,
            Roles = roles ?? EmptySet,
            Token = token,
            ExpiresAt = expiresAt,
            Transport = transport,
            StartTimestamp = Stopwatch.GetTimestamp()
        };
    }

    /// <summary>
    /// Creates a service context for service-to-service calls.
    /// </summary>
    public static PulseContextData CreateServiceContext(
        string serviceType,
        string serviceId,
        string? token = null,
        IServerTransport? transport = null)
    {
        return new PulseContextData
        {
            SourceType = CallSourceType.InternalService,
            CallerId = $"{serviceType}:{serviceId}",
            Token = token,
            Permissions = new HashSet<string> { "*" },
            Roles = new HashSet<string> { "Service" },
            Transport = transport,
            StartTimestamp = Stopwatch.GetTimestamp()
        };
    }

    /// <summary>
    /// Creates a system context for timer tasks and system operations.
    /// </summary>
    public static PulseContextData CreateSystemContext(string taskName = "SystemTask")
    {
        return new PulseContextData
        {
            SourceType = CallSourceType.SystemTimer,
            CallerId = $"System:{taskName}",
            StartTimestamp = Stopwatch.GetTimestamp()
        };
    }

    /// <summary>
    /// Creates a context from an authentication context.
    /// </summary>
    public static PulseContextData FromAuthenticationContext(
        IAuthenticationContext authContext,
        IServerTransport? transport = null)
    {
        var permissions = new HashSet<string>();
        var roles = new HashSet<string>();
        var claims = new Dictionary<string, string>(StringComparer.Ordinal);

        if (authContext.Scopes != null)
        {
            foreach (var scope in authContext.Scopes)
            {
                permissions.Add(scope);
            }
        }

        if (authContext.Principal != null)
        {
            foreach (var claim in authContext.Principal.Claims)
            {
                if (claim.Type == ClaimTypes.Role)
                {
                    roles.Add(claim.Value);
                }
                else
                {
                    claims[claim.Type] = claim.Value;
                }
            }
        }

        return new PulseContextData
        {
            SourceType = ResolveCallSource(authContext),
            CallerId = authContext.Identity ?? "Unknown",
            UserId = IsAuthenticatedClient(authContext) ? authContext.Identity : null,
            Token = authContext.Token,
            AuthenticatedAt = authContext.AuthenticationTime ?? DateTime.UtcNow,
            ExpiresAt = ResolveAuthenticationExpiry(authContext),
            AuthenticationContext = authContext,
            Permissions = permissions,
            Roles = roles,
            Claims = claims,
            User = authContext.Principal,
            Transport = transport,
            ConnectionId = transport?.Id,
            StartTimestamp = Stopwatch.GetTimestamp()
        };
    }

    /// <summary>
    /// 为尚未认证的网络客户端创建最小权限上下文。匿名网络流量仍属于外部调用，
    /// 绝不能退化为拥有内部服务通配权限的上下文。
    /// </summary>
    internal static PulseContextData CreateAnonymousClientContext(
        string? connectionId,
        IServerTransport? transport,
        CancellationToken cancellationToken)
        => new()
        {
            SourceType = CallSourceType.ExternalUser,
            CallerId = connectionId ?? transport?.Id ?? "Anonymous",
            ConnectionId = connectionId ?? transport?.Id,
            CancellationToken = cancellationToken,
            Transport = transport,
            StartTimestamp = Stopwatch.GetTimestamp(),
        };

    private static DateTime? ResolveAuthenticationExpiry(IAuthenticationContext? authContext)
    {
        // Only inspect claims already validated by the host's authentication provider;
        // never decode or trust the raw token here. Preserve non-expiring legacy sessions.
        if (!IsAuthenticatedClient(authContext)) return null;
        DateTime? expires = null;
        foreach (var claim in authContext!.Principal?.FindAll("exp") ?? Enumerable.Empty<Claim>())
        {
            if (!long.TryParse(claim.Value, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var seconds)) return DateTime.MinValue;
            DateTime value;
            try { value = DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime; }
            catch (ArgumentOutOfRangeException) { return DateTime.MinValue; }
            if (expires is null || value < expires.Value) expires = value;
        }
        return expires;
    }

    private static CallSourceType ResolveCallSource(IAuthenticationContext? authContext)
        => authContext?.IsAuthenticated == true
           && authContext.Type is AuthenticationType.Service or AuthenticationType.Internal
            ? CallSourceType.InternalService
            : CallSourceType.ExternalUser;

    private static bool IsAuthenticatedClient(IAuthenticationContext? authContext)
        => authContext?.IsAuthenticated == true && authContext.Type == AuthenticationType.Client;
}
