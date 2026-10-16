using System.Security.Claims;
using PulseRPC.Authentication;

namespace PulseRPC.Server.Contexts;

/// <summary>
/// 跨请求共享的调用者身份。请求上下文没有显式设置身份属性时回退到它，
/// 让 <see cref="ClaimsPrincipal"/>、权限/角色集合和认证上下文只在首次访问时物化一次，
/// 而不是每个请求、每一跳都重新构建。
/// </summary>
internal interface IDeferredIdentity
{
    ClaimsPrincipal? User { get; }
    IAuthenticationContext? AuthenticationContext { get; }
    IReadOnlySet<string> Permissions { get; }
    IReadOnlySet<string> Roles { get; }
    IReadOnlyDictionary<string, string> Claims { get; }
}
