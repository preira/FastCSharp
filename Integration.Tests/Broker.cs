using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Xunit;

namespace FastCSharp.Integration.Tests;

public sealed class IntegrationFactAttribute : FactAttribute
{
    public IntegrationFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("RABBITMQ_INTEGRATION_TESTS") != "1")
        {
            Skip = "Needs a RabbitMQ broker. See the README.";
        }
    }
}

public sealed class IntegrationTheoryAttribute : TheoryAttribute
{
    public IntegrationTheoryAttribute() => Skip = new IntegrationFactAttribute().Skip;
}

/// <summary>
/// Keeps what is logged by the application.
/// </summary>
public sealed class LogCollector : ILoggerProvider, ILogger
{
    public ConcurrentQueue<string> Warnings { get; } = new();
    public ConcurrentQueue<string> Information { get; } = new();
    public ConcurrentQueue<string> Errors { get; } = new();
    public ILogger CreateLogger(string categoryName) => this;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel is LogLevel.Error or LogLevel.Warning or LogLevel.Information;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (logLevel == LogLevel.Error) Errors.Enqueue($"{DateTime.UtcNow:HH:mm:ss.fff} {formatter(state, exception)} {exception}");
        else if (IsEnabled(logLevel)) (logLevel == LogLevel.Warning ? Warnings : Information).Enqueue(formatter(state, exception));
    }
    public void Dispose() { /* nothing to dispose */ }
}

/// <summary>
/// Prepares the broker started by broker.sh, using its management API.
/// </summary>
public static class Broker
{
    public const string Sales = "it-sales";
    public const string Billing = "it-billing";
    private static readonly Dictionary<string, object> QuorumQueue = new() { ["x-queue-type"] = "quorum" };
    // The management API may close an idle connection just when it is about to be reused.
    private static readonly HttpClient http = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.Zero }) { BaseAddress = new("http://127.0.0.1:45673/api/") };

    static Broker()
    {
        http.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String("guest:guest"u8));
    }

    /// <summary>
    /// Creates the same topic exchange and queue in both virtual hosts, bound with the routing key "new".
    /// </summary>
    public static async Task DeclareAsync(string name)
    {
        foreach (var vhost in new[] { Sales, Billing })
        {
            await Send(HttpMethod.Put, $"vhosts/{vhost}");
            await Send(HttpMethod.Put, $"permissions/{vhost}/guest", new { configure = ".*", write = ".*", read = ".*" });
            await Send(HttpMethod.Put, $"exchanges/{vhost}/{name}.ex", new { type = "topic", durable = true });
            await Send(HttpMethod.Delete, $"queues/{vhost}/{name}.q", mayFail: true);
            await Send(HttpMethod.Put, $"queues/{vhost}/{name}.q", new { durable = true, arguments = QuorumQueue });
            await Send(HttpMethod.Post, $"bindings/{vhost}/e/{name}.ex/q/{name}.q", new { routing_key = "new" });
            await Send(HttpMethod.Post, $"bindings/{vhost}/e/{name}.ex/q/{name}.q", new { routing_key = $"{name}.q" });
        }
    }

    public static Task DeleteExchangeAsync(string name) => Send(HttpMethod.Delete, $"exchanges/{Sales}/{name}.ex");

    /// <summary>
    /// Creates another queue with the same binding as the one with this name.
    /// </summary>
    public static async Task DeclareTwinQueueAsync(string name)
    {
        await Send(HttpMethod.Put, $"queues/{Sales}/{name}.twin", new { durable = true, arguments = QuorumQueue });
        await Send(HttpMethod.Post, $"bindings/{Sales}/e/{name}.ex/q/{name}.twin", new { routing_key = $"{name}.q" });
    }

    /// <summary>
    /// Creates a queue that refuses all the messages, and is the only one that gets the ones with the routing key "nobody".
    /// </summary>
    public static async Task DeclareFullQueueAsync(string name)
    {
        await Send(HttpMethod.Put, $"queues/{Sales}/{name}.full", new { durable = true, arguments = new Dictionary<string, object> { ["x-max-length"] = 0, ["x-overflow"] = "reject-publish" } });
        await Send(HttpMethod.Post, $"bindings/{Sales}/e/{name}.ex/q/{name}.full", new { routing_key = "nobody" });
    }

    public static Task DeleteTwinQueueAsync(string name) => Send(HttpMethod.Delete, $"queues/{Sales}/{name}.twin");

    public static Task DeleteQueueAsync(string name) => Send(HttpMethod.Delete, $"queues/{Sales}/{name}.q");

    /// <summary>
    /// Creates a virtual host that doesn't accept more connections.
    /// </summary>
    public static async Task<string> DeclareFullVirtualHostAsync()
    {
        const string vhost = "it-full";
        await Send(HttpMethod.Put, $"vhosts/{vhost}");
        await Send(HttpMethod.Put, $"permissions/{vhost}/guest", new { configure = ".*", write = ".*", read = ".*" });
        await Send(HttpMethod.Put, $"vhost-limits/{vhost}/max-connections", new { value = 0 });
        return vhost;
    }

    /// <summary>
    /// Creates the user, or changes its password.
    /// </summary>
    public static async Task DeclareUserAsync(string name, string password)
    {
        await Send(HttpMethod.Put, $"users/{name}", new { password, tags = "" });
        await Send(HttpMethod.Put, $"permissions/{Sales}/{name}", new { configure = ".*", write = ".*", read = ".*" });
    }

    public static Task PublishRawAsync(string name, string payload, string? contentType = null) => Send(HttpMethod.Post, $"exchanges/{Sales}/{name}.ex/publish", 
        new { properties = contentType == null ? (object)new { } : new { content_type = contentType }, routing_key = "new", payload, payload_encoding = "string" });

    public static async Task<string[]> ConnectionsAsync(string clientName)
    {
        var connections = await http.GetFromJsonAsync<JsonArray>("connections");
        return connections!
            .Where(c => c?["client_properties"]?["connection_name"]?.GetValue<string>().StartsWith(clientName) == true)
            .Select(c => c!["name"]!.GetValue<string>()).ToArray();
    }

    public static async Task<int> ChannelsAsync(string clientName) => (await ChannelsPerConnectionAsync(clientName)).Sum();

    public static async Task<int[]> ChannelsPerConnectionAsync(string clientName)
    {
        var connections = await http.GetFromJsonAsync<JsonArray>("connections");
        return connections!
            .Where(c => c?["client_properties"]?["connection_name"]?.GetValue<string>().StartsWith(clientName) == true)
            .Select(c => c!["channels"]?.GetValue<int>() ?? 0).ToArray();
    }

    /// <summary>
    /// Takes all the messages from the queue. Returns their Id and the trace in their headers.
    /// </summary>
    public static async Task<List<(int Id, string Parent)>> TracesAsync(string name)
    {
        await using var connection = await new ConnectionFactory { HostName = "127.0.0.1", Port = 45672, VirtualHost = Sales }.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();
        List<(int, string)> traces = new();
        while (await channel.BasicGetAsync($"{name}.q", autoAck: true) is { } message)
        {
            var parent = message.BasicProperties.Headers?["traceparent"];
            traces.Add((JsonDocument.Parse(message.Body).RootElement.GetProperty("Id").GetInt32(), parent is byte[] bytes ? Encoding.UTF8.GetString(bytes) : $"{parent}"));
        }
        return traces;
    }

    public static async Task CloseConnectionsAsync(string clientName)
    {
        await Eventually(async () => (await ConnectionsAsync(clientName)).Length > 0, "the connection is listed");
        foreach (var name in await ConnectionsAsync(clientName))
        {
            await Send(HttpMethod.Delete, $"connections/{Uri.EscapeDataString(name)}");
        }
    }

    /// <summary>
    /// Messages in the queue, both ready and delivered but not acknowledged.
    /// </summary>
    public static async Task<int> MessagesAsync(string name, string vhost = Sales) =>
        (await http.GetFromJsonAsync<JsonObject>($"queues/{vhost}/{name}.q"))?["messages"]?.GetValue<int>() ?? -1;

    public static async Task Eventually(Func<Task<bool>> condition, string what, int seconds = 15)
    {
        for (var limit = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < limit; await Task.Delay(200))
        {
            if (await condition()) return;
        }
        Assert.Fail($"Timed out waiting until {what}.");
    }

    private static async Task Send(HttpMethod method, string path, object? body = null, bool mayFail = false)
    {
        using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body ?? new { }) };
        using var response = await http.SendAsync(request);
        if (!mayFail) Assert.True(response.IsSuccessStatusCode, $"{method} {path}: {response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    public static IConfiguration Configuration(string name, string auth = "\"UserName\": \"guest\", \"Password\": \"guest\"", string extra = "", string queueExtra = "")
    {
        var destinations = (string key) => $$"""
            { "{{key}}": { "Exchange": "{{name}}.ex", "RoutingKey": "new" }, "{{key}}_NOBODY": { "Exchange": "{{name}}.ex", "RoutingKey": "nobody" }, "{{key}}_QUEUE": { "Exchange": "{{name}}.ex", "Queue": "{{name}}.q" } }
            """;
        var pool = """{ "MinSize": 1, "MaxSize": 2, "DefaultWaitTimeout": "00:00:05" }""";
        var json = $$"""
        {
          "RabbitConfig": {
            "Connections": { "MAIN": { "Hosts": [ { "HostName": "127.0.0.1", "Port": 45672 } ], {{auth}} } },
            "Publishers": [
              { "Connection": "MAIN", "VHost": "{{Sales}}", "ClientName": "{{name}}-pub", "Pool": {{pool}}, "Destinations": {{destinations("SALES")}} },
              { "Connection": "MAIN", "VHost": "{{Billing}}", "ClientName": "{{name}}-pub", "Pool": {{pool}}, "Destinations": {{destinations("BILLING")}} }
            ],
            "Subscribers": [
              { "Connection": "MAIN", "VHost": "{{Sales}}", "ClientName": "{{name}}-sub", "Queues": { "SALES_Q": { "Name": "{{name}}.q", "PrefetchCount": 1 {{queueExtra}} } } },
              { "Connection": "MAIN", "VHost": "{{Billing}}", "ClientName": "{{name}}-sub", "Queues": { "BILLING_Q": { "Name": "{{name}}.q", "PrefetchCount": 10 } } }
            ]
          }
          {{extra}}
        }
        """;
        return new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build();
    }
}

/// <summary>
/// Listens to the warnings and errors that the broker writes to its log.
/// </summary>
public sealed class BrokerWarnings(IConnection connection) : IAsyncDisposable
{
    public ConcurrentQueue<string> Messages { get; } = new();

    public static async Task<BrokerWarnings> ListenAsync()
    {
        var factory = new ConnectionFactory { HostName = "127.0.0.1", Port = 45672 };
        var listener = new BrokerWarnings(await factory.CreateConnectionAsync("broker-warnings"));
        var channel = await listener.connection.CreateChannelAsync();
        var queue = (await channel.QueueDeclareAsync()).QueueName;
        await channel.QueueBindAsync(queue, "amq.rabbitmq.log", "#");
        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += (_, message) =>
        {
            listener.Messages.Enqueue(Encoding.UTF8.GetString(message.Body.Span));
            return Task.CompletedTask;
        };
        await channel.BasicConsumeAsync(queue, autoAck: true, consumer);
        return listener;
    }

    private readonly IConnection connection = connection;
    public ValueTask DisposeAsync() => connection.DisposeAsync();
}

/// <summary>
/// Issues real tokens, signed with the key that broker.sh configured in the broker.
/// </summary>
public sealed class TokenProvider(TimeSpan validity) : ICredentialsProvider
{
    private static readonly string keyFile = Path.Combine(Path.GetDirectoryName(SourceFile())!, ".broker", "private.pem");
    public int Issued;
    public string Name => "test-token";

    public Task<Credentials> GetCredentialsAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref Issued);
        var now = DateTimeOffset.UtcNow;
        var content = Encode(new { alg = "RS256", typ = "JWT", kid = "test" }) + "." + Encode(new
        {
            sub = "integration-tests",
            aud = "rabbitmq",
            iat = now.ToUnixTimeSeconds(),
            exp = now.Add(validity).ToUnixTimeSeconds(),
            scope = "rabbitmq.read:*/*/* rabbitmq.write:*/*/* rabbitmq.configure:*/*/*"
        });
        using var rsa = RSA.Create();
        rsa.ImportFromPem(File.ReadAllText(keyFile));
        var signature = rsa.SignData(Encoding.ASCII.GetBytes(content), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return Task.FromResult(new Credentials(Name, "", $"{content}.{Base64Url(signature)}", validity));
    }

    private static string Encode(object value) => Base64Url(JsonSerializer.SerializeToUtf8Bytes(value));
    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static string SourceFile([CallerFilePath] string path = "") => path;
}
