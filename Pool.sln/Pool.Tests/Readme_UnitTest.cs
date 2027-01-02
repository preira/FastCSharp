using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace FastCSharp.Pool.Tests;

/// <summary>
/// The example of the README about how to use the pool, with its configuration, so that it always compiles and does what it says.
/// To change it, change both: a test compares them.
/// </summary>
public class Readme_UnitTest
{
    // Lends a connection. Never gives the value to the caller, who could use it after returning it.
    public class Connection(TcpClient client) : Individual<TcpClient>(client)
    {
        public async Task SendAsync(object owner, byte[] data)
        {
            try
            {
                await GetValue(owner).GetStream().WriteAsync(data);
            }
            catch (IOException)
            {
                // The pool closes it, instead of lending it again.
                IsStalled = true;
                throw;
            }
        }
    }

    public class Printer(IAsyncPool<Connection> pool)
    {
        public async Task PrintAsync(byte[] data)
        {
            // Returned to the pool at the end of the method.
            await using var connection = await pool.BorrowAsync(this);
            await connection.SendAsync(this, data);
        }
    }

    // The application around the example, which is compiled in the tests of all the READMEs, in Integration.Tests.
    private static readonly string[] application =
    [
        "using FastCSharp.Pool;",
        "var builder = Host.CreateApplicationBuilder(args);",
        "using var host = builder.Build();",
        "await host.Services.GetRequiredService<Printer>().PrintAsync(\"Hello\"u8.ToArray());"
    ];

    private static string Block(string language)
    {
        var section = File.ReadAllText("README.md").Split("## Usage")[1].Split("\n## ")[0];
        return Regex.Match(section, $"```{language}\\s*\\n(.*?)```", RegexOptions.Singleline, TimeSpan.FromSeconds(5)).Groups[1].Value;
    }

    [Fact]
    public void TheReadmeHasThisCode()
    {
        static IEnumerable<string> Lines(string text) => text.Split('\n').Select(l => l.Trim()).Where(l => l != "");
        var here = Lines(File.ReadAllText("Readme_UnitTest.cs")).ToHashSet();
        var readme = Lines(Block("csharp")).Except(application).ToList();
        Assert.NotEmpty(readme);
        Assert.All(readme, line => Assert.Contains(line, here));
    }

    [Fact]
    public async Task PrintsReusingTheConnection()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var builder = new
        {
            Services = new ServiceCollection().AddLogging(),
            Configuration = new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(Block("json"))))
                // This server, instead of the one of the README.
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Printer:Host"] = "127.0.0.1",
                    ["Printer:Port"] = ((IPEndPoint)server.LocalEndpoint).Port.ToString()
                }).Build()
        };
        builder.Services.AddSingleton<Printer>();
        builder.Services.AddSingleton<IAsyncPool<Connection>>(services => new AsyncPool<Connection, TcpClient>(
            async () =>
            {
                var client = new TcpClient();
                await client.ConnectAsync(builder.Configuration["Printer:Host"]!, builder.Configuration.GetValue<int>("Printer:Port"));
                return new Connection(client);
            },
            services.GetRequiredService<ILoggerFactory>(),
            builder.Configuration.GetSection("Printer:Pool").Get<PoolConfig>()));
        NetworkStream received;
        await using (var services = builder.Services.BuildServiceProvider())
        {
            var printer = services.GetRequiredService<Printer>();
            await printer.PrintAsync([1, 2]);
            await printer.PrintAsync([3]);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            received = (await server.AcceptTcpClientAsync(timeout.Token)).GetStream();
            var data = new byte[3];
            await received.ReadExactlyAsync(data, timeout.Token);
            Assert.Equal([1, 2, 3], data);
            Assert.False(server.Pending());
            Assert.Equal("Printer", (await services.GetRequiredService<IAsyncPool<Connection>>().ReportHealthStatusAsync()).Name);
        }
        // Closed with the application.
        Assert.Equal(-1, received.ReadByte());
    }
}
