using FastCSharp.Exceptions;
using Microsoft.Extensions.Configuration;
using RabbitMQ.Client;

namespace FastCSharp.RabbitCommon;

/// <summary>
/// Reads the configuration, which must not have settings that would be ignored, such as a misspelled one or one with an invalid value.
/// </summary>
internal static class RabbitConfigReader
{
    public static RabbitConfig Read(IConfiguration configuration, string sectionName)
    {
        var section = configuration.GetSection(sectionName);
        RejectUnknownSettings(section, typeof(RabbitConfig));
        RabbitConfig config;
        try
        {
            // Otherwise, an invalid value would remove the whole publisher, queue or connection where it is.
            config = section.Get<RabbitConfig>(options => options.ErrorOnUnknownConfiguration = true) ?? new();
        }
        catch (InvalidOperationException e)
        {
            // The outer ones don't tell which value it is.
            Exception cause = e;
            while (cause.InnerException is InvalidOperationException inner) cause = inner;
            throw Error($"{cause.Message} {RabbitConfig.DurationFormat}", e);
        }
        foreach (var (name, connection) in config.Connections) ReadHosts(connection, section.GetSection($"{nameof(RabbitConfig.Connections)}:{name}"));
        return config.Validate();
    }

    private static void RejectUnknownSettings(IConfigurationSection section, Type type)
    {
        var children = section.GetChildren().ToList();
        // The application owns what is in Options.
        if (children.Count == 0 || type == typeof(IConfigurationSection)) return;
        if (type == typeof(string)) throw Error($"'{section.Path}' must be a single value, such as a name, and not a section.");
        if (type.IsGenericType)
        {
            // The values of a dictionary, or the elements of a list.
            foreach (var child in children) RejectUnknownSettings(child, type.GetGenericArguments()[^1]);
            return;
        }

        var known = type.GetProperties().ToDictionary(p => p.Name, p => p.PropertyType, StringComparer.OrdinalIgnoreCase);
        var unknown = children.Where(c => !known.ContainsKey(c.Key)).Select(c => $"'{c.Path}'").ToList();
        if (unknown.Count > 0)
        {
            throw Error($"Unknown setting {string.Join(", ", unknown)}. Check the spelling: the settings of '{section.Path}' are {string.Join(", ", known.Keys)}.");
        }
        foreach (var child in children) RejectUnknownSettings(child, known[child.Key]);
    }

    /// <summary>
    /// What is missing in the hosts must not have the default values of the client: localhost, and the port without TLS.
    /// </summary>
    private static void ReadHosts(RabbitConnectionConfig connection, IConfigurationSection section)
    {
        const string ssl = nameof(RabbitConnectionConfig.Ssl);
        CompleteSsl(connection.Ssl, section.GetSection(ssl), connection.HostName);
        var hosts = section.GetSection(nameof(RabbitConnectionConfig.Hosts)).GetChildren().ToList();
        var nameless = hosts.Find(h => string.IsNullOrWhiteSpace(h[nameof(AmqpTcpEndpoint.HostName)]));
        if (nameless != null) throw Error($"'{nameless.Path}' has no HostName.");

        for (var i = 0; i < hosts.Count; i++)
        {
            var host = connection.Hosts![i];
            var own = hosts[i].GetSection(ssl);
            var chosen = own.Exists() ? own : section.GetSection(ssl);
            // Each host needs its own, because of the name of the server.
            host.Ssl = chosen.Get<SslOption>() ?? new();
            CompleteSsl(host.Ssl, chosen, host.HostName);
            if (hosts[i][nameof(host.Port)] == null) host.Port = AmqpTcpEndpoint.UseDefaultPort;
        }
    }

    private static void CompleteSsl(SslOption? ssl, IConfigurationSection section, string? hostName)
    {
        if (ssl == null || !section.Exists()) return;
        if (section[nameof(ssl.Enabled)] == null) throw Error($"'{section.Path}' must have Enabled, true to use TLS or false not to.");
        if (string.IsNullOrEmpty(ssl.ServerName)) ssl.ServerName = hostName ?? "";
    }

    private static IncorrectInitializationException Error(string message, Exception? inner = null) => 
        new($"{nameof(RabbitConfig)}: {message}", inner);
}
