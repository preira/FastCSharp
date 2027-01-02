using System.Collections.Immutable;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace FastCSharp.Observability;

/// <summary>
/// The health of a component, and of what it depends on.
/// </summary>
public class FastHealthReport : IHealthReport
{
    // For logs: without it, names such as RabbitSubscriber<Order> and accented letters would be hard to read.
    private static readonly JsonWriterOptions jsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly Dictionary<string, IHealthReport> dependencies = new();
    /// <inheritdoc/>
    public ImmutableDictionary<string, IHealthReport> Dependencies => dependencies.ToImmutableDictionary(x => x.Key, x => x.Value);

    /// <inheritdoc/>
    public string Name { get; set; }

    /// <inheritdoc/>
    public FastHealthStatus Status { get; set; }

    /// <inheritdoc/>
    public string? Description { get; set; }

    /// <summary>Creates a report without dependencies. Add them with AddDependency.</summary>
    /// <param name="name">What the report is about.</param>
    /// <param name="status">The status of the component itself, whatever the ones of its dependencies.</param>
    /// <param name="description">The reason for the status.</param>
    public FastHealthReport(string name, FastHealthStatus status, string? description = null)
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
        var number = 1;
        while (!dependencies.TryAdd(key, dependency))
        {
            number++;
            key = $"{dependency.Name} ({number})";
        }
    }

    /// <summary>
    /// The whole tree of reports, in JSON.
    /// </summary>
    public override string ToString() => ToJson(writer => WriteReport(writer, this));

    /// <summary>
    /// Returns "Healthy" if this report and all the ones below it are healthy. Otherwise, returns a JSON with the descriptions only 
    /// of the ones that aren't, and without what is below the dependencies that are healthy. Descriptions may have names of queues and error messages.
    /// </summary>
    public string Summarize() => IsAllHealthy(this) ? FastHealthStatus.Healthy.ToString() : ToJson(writer => WriteSummary(writer, this));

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
        if (report.Status != FastHealthStatus.Healthy && !string.IsNullOrEmpty(report.Description)) writer.WriteString("description", report.Description);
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
        report.Status == FastHealthStatus.Healthy && DependenciesOf(report).All(IsAllHealthy);

    // By the order they were added, which the immutable dictionary doesn't keep.
    private static IReadOnlyCollection<IHealthReport> DependenciesOf(IHealthReport report) => 
        report is FastHealthReport known ? known.dependencies.Values : report.Dependencies.Values.ToList();

    private static string ToJson(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, jsonOptions)) write(writer);
        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
