using FastCSharp.Exceptions;
using FastCSharp.RabbitCommon;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for adding the RabbitMQ configuration to the service collection.
/// </summary>
public static class RabbitConfigServiceExtension
{
    /// <summary>
    /// Registers the RabbitMQ configuration shared by publishers and subscribers. There is one per application: 
    /// the first call sets it. You don't need to call it, registering a publisher or a subscriber does it.
    /// It is checked when the host starts, or when it is first used if there is no host.
    /// </summary>
    /// <exception cref="IncorrectInitializationException">Another section was already registered.</exception>
    public static IServiceCollection AddRabbitConfig(this IServiceCollection services, IConfiguration configuration, string sectionName = nameof(RabbitConfig))
    {
        var registered = services.Select(s => s.ServiceType == typeof(Section) ? s.ImplementationInstance as Section : null).FirstOrDefault(s => s != null);
        if (registered != null)
        {
            // Otherwise this one would be ignored.
            if (!registered.Name.Equals(sectionName, StringComparison.OrdinalIgnoreCase)) throw new IncorrectInitializationException(
                $"The RabbitMQ configuration was already registered with the section '{registered.Name}', and '{sectionName}' would be ignored. " +
                "There is one per application: put all the publishers and subscribers in the same section.");
            return services;
        }
        services.AddSingleton(new Section(sectionName));

        services.TryAddSingleton<IOptions<RabbitConfig>>(_ => 
            Options.Options.Create(RabbitConfigReader.Read(configuration, sectionName)));
        services.TryAddSingleton(sp => new RabbitConnector(
            sp.GetRequiredService<IOptions<RabbitConfig>>(), sp, sp.GetRequiredService<ILogger<RabbitConnector>>()));
        // Reading it throws if it is wrong. These options have no settings: they are only a way to run a check when the host starts.
        services.AddOptions<object>($"Check of {nameof(RabbitConfig)}").Validate<IOptions<RabbitConfig>>((_, config) => config.Value != null).ValidateOnStart();
        return services;
    }

    private sealed record Section(string Name);
}
