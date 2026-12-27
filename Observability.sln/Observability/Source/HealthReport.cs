using System.Collections.Immutable;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace FastCSharp.Observability;

public class HealthReport : IHealthReport
{
    // For logs: without it, names such as RabbitSubscriber`1 and accented letters would be hard to read.
    private static readonly JsonWriterOptions jsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly Dictionary<string, IHealthReport> dependencies = new();
    public ImmutableDictionary<string, IHealthReport> Dependencies => dependencies.ToImmutableDictionary(x => x.Key, x => x.Value);

    public string Name { get; set; }

    public HealthStatus Status { get; set; }

    public string? Description { get; set; }

    public HealthReport(string name, HealthStatus status, string? description = null)
    {
        Name = name;
        Status = status;
        Description = description;
    }

    /// <summary>
    /// Adds the report of a dependency. It doesn't change the status of this one: whether it can work without the dependency is up to it.
    /// If there already is one with the same name, a number is added to its key, such as in "name (2)".
    /// </summary>
    public void AddDependency(IHealthReport dependency)
    {
        var key = dependency.Name;
        for (var i = 2; !dependencies.TryAdd(key, dependency); i++) key = $"{dependency.Name} ({i})";
    }

    /// <summary>
    /// The whole tree of reports, in JSON.
    /// </summary>
    public override string ToString() => ToJson(writer => WriteReport(writer, this));

    /// <summary>
    /// Returns "Healthy" if this report and all the ones below it are healthy. Otherwise, returns a JSON without the descriptions, 
    /// nor what is below the dependencies that are healthy.
    /// </summary>
    public string Summarize() => IsAllHealthy(this) ? HealthStatus.Healthy.ToString() : ToJson(writer => WriteSummary(writer, this));

    private static void WriteReport(Utf8JsonWriter writer, IHealthReport report)
    {
        writer.WriteStartObject();
        writer.WriteString("name", report.Name);
        writer.WriteString("status", report.Status.ToString());
        writer.WriteString("description", report.Description ?? "");
        writer.WriteStartArray("dependencies");
        foreach (var dependency in DependenciesOf(report)) WriteReport(writer, dependency);
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteSummary(Utf8JsonWriter writer, IHealthReport report)
    {
        writer.WriteStartObject();
        writer.WriteString("name", report.Name);
        writer.WriteString("status", report.Status.ToString());
        if (!IsAllHealthy(report))
        {
            var below = DependenciesOf(report);
            writer.WriteString("dependencies-count", below.Count.ToString());
            writer.WriteStartArray("dependencies");
            foreach (var dependency in below) WriteSummary(writer, dependency);
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
    }

    private static bool IsAllHealthy(IHealthReport report) => 
        report.Status == HealthStatus.Healthy && DependenciesOf(report).All(IsAllHealthy);

    // By the order they were added, which the immutable dictionary doesn't keep.
    private static IReadOnlyCollection<IHealthReport> DependenciesOf(IHealthReport report) => 
        report is HealthReport known ? known.dependencies.Values : report.Dependencies.Values.ToList();

    private static string ToJson(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, jsonOptions)) write(writer);
        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
