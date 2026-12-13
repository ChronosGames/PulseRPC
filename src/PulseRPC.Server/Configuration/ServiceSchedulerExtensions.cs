using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PulseRPC.Server.Health;

namespace PulseRPC.Server.Configuration;

/// <summary>
/// Extension methods for registering the service health monitor.
/// </summary>
public static class ServiceSchedulerExtensions
{
    /// <summary>
    /// Add ServiceHealthMonitor to the service collection with default configuration.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddServiceHealthMonitor(this IServiceCollection services)
    {
        return AddServiceHealthMonitor(services, _ => { });
    }

    /// <summary>
    /// Add ServiceHealthMonitor to the service collection with custom configuration.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configureOptions">Action to configure health monitor options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddServiceHealthMonitor(
        this IServiceCollection services,
        Action<BasicHealthMonitorOptions> configureOptions)
    {
        if (services == null)
            throw new ArgumentNullException(nameof(services));

        // Register configuration
        var options = new BasicHealthMonitorOptions();
        configureOptions?.Invoke(options);

        services.AddSingleton(options);

        // Register health monitor as singleton
        services.AddSingleton<ServiceHealthMonitor>(sp =>
        {
            var healthOptions = sp.GetRequiredService<BasicHealthMonitorOptions>();
            var logger = sp.GetService<ILogger<ServiceHealthMonitor>>();
            return new ServiceHealthMonitor(healthOptions, logger);
        });

        return services;
    }

    /// <summary>
    /// Add ServiceHealthMonitor with configuration from IConfiguration.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The configuration section containing health monitor settings.</param>
    /// <param name="sectionName">The configuration section name (default: "HealthMonitor").</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddServiceHealthMonitor(
        this IServiceCollection services,
        IConfiguration configuration,
        string sectionName = "HealthMonitor")
    {
        if (services == null)
            throw new ArgumentNullException(nameof(services));

        if (configuration == null)
            throw new ArgumentNullException(nameof(configuration));

        return AddServiceHealthMonitor(services, options =>
        {
            var section = configuration.GetSection(sectionName);
            if (section.Exists())
            {
                section.Bind(options);
            }
        });
    }
}
