using FastCSharp.RabbitCommon;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

public static class RabbitConfigServiceExtension
{
    /// <summary>
    /// Registers the RabbitMQ configuration shared by publishers and subscribers. There is one per application: 
    /// the first call sets it. You don't need to call it, registering a publisher or a subscriber does it.
    /// </summary>
    public static void AddRabbitConfig(this IServiceCollection services, IConfiguration configuration, string sectionName = nameof(RabbitConfig))
    {
        services.TryAddSingleton<IOptions<RabbitConfig>>(_ => 
            Options.Options.Create((configuration.GetSection(sectionName).Get<RabbitConfig>() ?? new()).Validate()));
        services.TryAddSingleton(sp => new RabbitConnector(
            sp.GetRequiredService<IOptions<RabbitConfig>>(), sp, sp.GetRequiredService<ILogger<RabbitConnector>>()));
    }
}
