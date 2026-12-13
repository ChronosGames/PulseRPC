using System;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using PulseRPC.Server.Contexts;
using PulseRPC.Server.Security;
using Xunit;

namespace PulseRPC.Server.Tests;

public class ClientFacingGateTests
{
    [Fact]
    public void Enforce_WhenEnforcementDisabled_AllowsExternalUserCallEvenIfNotClientFacing()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();
        using (PulseContext.SetContext(CreateContext(CallSourceType.ExternalUser)))
        {
            var act = () => ClientFacingGate.Enforce(provider, isClientFacing: false, protocolId: 0x1234, methodDisplayName: "IFoo.Bar");

            act.Should().NotThrow();
        }
    }

    [Fact]
    public void Enforce_WhenEnabled_AndClientFacing_AllowsExternalUserCall()
    {
        using var provider = CreateEnabledProvider();
        using (PulseContext.SetContext(CreateContext(CallSourceType.ExternalUser)))
        {
            var act = () => ClientFacingGate.Enforce(provider, isClientFacing: true, protocolId: 0x1234, methodDisplayName: "IFoo.Bar");

            act.Should().NotThrow();
        }
    }

    [Fact]
    public void Enforce_WhenEnabled_AndNotClientFacing_AndExternalUser_Throws()
    {
        using var provider = CreateEnabledProvider();
        using (PulseContext.SetContext(CreateContext(CallSourceType.ExternalUser)))
        {
            var act = () => ClientFacingGate.Enforce(provider, isClientFacing: false, protocolId: 0x1234, methodDisplayName: "IFoo.Bar");

            var exception = act.Should().Throw<ClientFacingAccessDeniedException>().Which;
            exception.ProtocolId.Should().Be((ushort)0x1234);
            exception.MethodDisplayName.Should().Be("IFoo.Bar");
            exception.Message.Should().Contain("IFoo.Bar").And.Contain("0x1234");
        }
    }

    [Theory]
    [InlineData(CallSourceType.InternalService)]
    [InlineData(CallSourceType.SystemTimer)]
    [InlineData(CallSourceType.AdminConsole)]
    public void Enforce_WhenEnabled_AndNotClientFacing_AndNotExternalUser_Allows(CallSourceType sourceType)
    {
        using var provider = CreateEnabledProvider();
        using (PulseContext.SetContext(CreateContext(sourceType)))
        {
            var act = () => ClientFacingGate.Enforce(provider, isClientFacing: false, protocolId: 0x1234, methodDisplayName: "IFoo.Bar");

            act.Should().NotThrow();
        }
    }

    [Fact]
    public void Enforce_WhenEnabled_AndNotClientFacing_AndNoAmbientContext_Allows()
    {
        // 没有请求上下文（例如测试直接调用、或非经由传输管线的内部调用）时，视为不受门闸约束，
        // 与 PermissionValidator 对「无认证上下文」的处理保持一致的保守放行策略。
        PulseContext.Current.Should().BeNull();

        using var provider = CreateEnabledProvider();
        var act = () => ClientFacingGate.Enforce(provider, isClientFacing: false, protocolId: 0x1234, methodDisplayName: "IFoo.Bar");

        act.Should().NotThrow();
    }

    [Fact]
    public void HostPolicyScope_MustNestRestoreAndOverrideSharedProviderPolicy()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IClientFacingGatePolicy>(new ClientFacingGatePolicy(false));
        using var rootProvider = services.BuildServiceProvider();
        var enabledProvider = new ClientFacingGateServiceProvider(
            rootProvider,
            new ClientFacingGatePolicy(enforcementEnabled: true));
        var disabledProvider = new ClientFacingGateServiceProvider(
            rootProvider,
            new ClientFacingGatePolicy(enforcementEnabled: false));
        using var context = PulseContext.SetContext(CreateContext(CallSourceType.ExternalUser));

        Action enforceRoot = () => ClientFacingGate.Enforce(
            rootProvider,
            isClientFacing: false,
            protocolId: 0x1234,
            methodDisplayName: "IFoo.Bar");

        enforceRoot.Should().NotThrow();

        using (ClientFacingGate.EnterHostPolicyScope(enabledProvider))
        {
            enforceRoot.Should().Throw<ClientFacingAccessDeniedException>();

            var explicitDisabled = () => ClientFacingGate.Enforce(
                disabledProvider,
                isClientFacing: false,
                protocolId: 0x1234,
                methodDisplayName: "IFoo.Bar");
            explicitDisabled.Should().Throw<ClientFacingAccessDeniedException>(
                "活动宿主策略不能被共享或嵌套 provider 降级");

            using (ClientFacingGate.EnterHostPolicyScope(disabledProvider))
            {
                enforceRoot.Should().NotThrow();

                var explicitEnabled = () => ClientFacingGate.Enforce(
                    enabledProvider,
                    isClientFacing: false,
                    protocolId: 0x1234,
                    methodDisplayName: "IFoo.Bar");
                explicitEnabled.Should().NotThrow(
                    "活动的 disabled 宿主策略应覆盖其它 provider 的配置");
            }

            enforceRoot.Should().Throw<ClientFacingAccessDeniedException>();
        }

        enforceRoot.Should().NotThrow();
    }

    [Fact]
    public async Task CompletedHostPolicyScope_MustNotLeakIntoCapturedBackgroundContext()
    {
        using var rootProvider = new ServiceCollection().BuildServiceProvider();
        var enabledProvider = new ClientFacingGateServiceProvider(
            rootProvider,
            new ClientFacingGatePolicy(enforcementEnabled: true));
        using var context = PulseContext.SetContext(CreateContext(CallSourceType.ExternalUser));
        var releaseBackground = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        Task<bool> backgroundDenied;
        using (ClientFacingGate.EnterHostPolicyScope(enabledProvider))
        {
            backgroundDenied = Task.Run(async () =>
            {
                await releaseBackground.Task;
                try
                {
                    ClientFacingGate.Enforce(
                        rootProvider,
                        isClientFacing: false,
                        protocolId: 0x1234,
                        methodDisplayName: "IFoo.Bar");
                    return false;
                }
                catch (ClientFacingAccessDeniedException)
                {
                    return true;
                }
            });
        }

        releaseBackground.TrySetResult(true);
        (await backgroundDenied).Should().BeFalse(
            "已结束 dispatch 捕获的 ExecutionContext 不得继续携带宿主策略");
    }

    private static ServiceProvider CreateEnabledProvider()
        => new ServiceCollection()
            .AddSingleton<IClientFacingGatePolicy>(new ClientFacingGatePolicy(true))
            .BuildServiceProvider();

    private static PulseContextData CreateContext(CallSourceType sourceType)
    {
        return sourceType switch
        {
            CallSourceType.ExternalUser => PulseContextData.CreateUserContext(userId: "user-1"),
            CallSourceType.InternalService => PulseContextData.CreateServiceContext(serviceType: "Svc", serviceId: "svc-1"),
            CallSourceType.SystemTimer => PulseContextData.CreateSystemContext(),
            _ => new PulseContextData { SourceType = sourceType, CallerId = "admin-1" }
        };
    }
}
