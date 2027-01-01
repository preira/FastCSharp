using System.Text.Json;

namespace FastCSharp.Observability.Tests
{
    public class HealthReportTest
    {
        [Fact]
        public void Constructor_SetsProperties()
        {
            var report = new FastHealthReport("service", FastHealthStatus.Healthy, "desc");
            Assert.Equal("service", report.Name);
            Assert.Equal(FastHealthStatus.Healthy, report.Status);
            Assert.Equal("desc", report.Description);
            Assert.Empty(report.Dependencies);
        }

        [Fact]
        public void AddDependency_AddsDependency()
        {
            var main = new FastHealthReport("main", FastHealthStatus.Healthy);
            var dep = new FastHealthReport("dep", FastHealthStatus.Degraded, "problem");
            main.AddDependency(dep);
            Assert.Single(main.Dependencies);
            Assert.True(main.Dependencies.ContainsKey("dep"));
            Assert.Equal(dep, main.Dependencies["dep"]);
        }

        private static FastHealthReport Report(string name, FastHealthStatus status, string? description, params FastHealthReport[] dependencies)
        {
            var report = new FastHealthReport(name, status, description);
            foreach (var dependency in dependencies) report.AddDependency(dependency);
            return report;
        }

        [Fact]
        public void AddDependency_AcceptsTheSameNameTwice()
        {
            var first = new FastHealthReport("RabbitSubscriber`1", FastHealthStatus.Healthy);
            var second = new FastHealthReport("RabbitSubscriber`1", FastHealthStatus.Unhealthy);
            var main = Report("main", FastHealthStatus.Healthy, null, first, second);
            Assert.Same(first, main.Dependencies["RabbitSubscriber`1"]);
            Assert.Same(second, main.Dependencies["RabbitSubscriber`1 (2)"]);
        }

        [Fact]
        public void AddDependency_NumbersEachRepeatedName()
        {
            var main = Report("main", FastHealthStatus.Healthy, null, Report("a", FastHealthStatus.Healthy, null), Report("a", FastHealthStatus.Healthy, null), Report("a", FastHealthStatus.Healthy, null));
            Assert.Equal(["a", "a (2)", "a (3)"], main.Dependencies.Keys.Order());
        }

        [Fact]
        public void Summarize_OnlyDescribesWhatIsNotHealthy()
        {
            var main = Report("main", FastHealthStatus.Degraded, null, Report("fine", FastHealthStatus.Healthy, "all good"), Report("queue", FastHealthStatus.Unhealthy, "no queue"));
            var summary = main.Summarize();
            Assert.DoesNotContain("all good", summary);
            Assert.Contains("no queue", summary);
            Assert.DoesNotContain("\"description\":\"\"", summary);
        }

        [Fact]
        public void ToString_IsAJsonWithTheWholeTree()
        {
            var main = Report("main", FastHealthStatus.Healthy, null,
                Report("first", FastHealthStatus.Healthy, "fila \"orders\" não existe\n"),
                Report("second", FastHealthStatus.Degraded, "problem", Report("third", FastHealthStatus.Unhealthy, "down")));

            var json = JsonDocument.Parse(main.ToString()).RootElement;
            Assert.Equal("main", json.GetProperty("name").GetString());
            Assert.Equal("Healthy", json.GetProperty("status").GetString());
            Assert.Equal("", json.GetProperty("description").GetString());
            var dependencies = json.GetProperty("dependencies");
            Assert.Equal("fila \"orders\" não existe\n", dependencies[0].GetProperty("description").GetString());
            Assert.Equal("Degraded", dependencies[1].GetProperty("status").GetString());
            Assert.Equal("down", dependencies[1].GetProperty("dependencies")[0].GetProperty("description").GetString());
        }

        [Fact]
        public void Summarize_ReturnsHealthyIfAllHealthy()
        {
            var main = Report("main", FastHealthStatus.Healthy, null, Report("dep", FastHealthStatus.Healthy, null, Report("below", FastHealthStatus.Healthy, null)));
            Assert.Equal("Healthy", main.Summarize());
        }

        [Fact]
        public void Summarize_NoticesAProblemAnywhereInTheTree()
        {
            var main = Report("main", FastHealthStatus.Healthy, null, 
                Report("fine", FastHealthStatus.Healthy, null),
                Report("publisher", FastHealthStatus.Healthy, null, Report("pool", FastHealthStatus.Unhealthy, "down")));

            Assert.Equal("""
                {"name":"main","status":"Healthy","dependencies-count":"2","dependencies":[{"name":"fine","status":"Healthy"},{"name":"publisher","status":"Healthy","dependencies-count":"1","dependencies":[{"name":"pool","status":"Unhealthy","description":"down","dependencies-count":"0","dependencies":[]}]}]}
                """, main.Summarize());
        }
    }

    public class EmptyHealthReporterTest
    {
        [Fact]
        public async Task ReportHealthStatusAsync_ReturnsHealthyReport()
        {
            var reporter = new EmptyHealthReporter("Name", "Message");
            var report = await reporter.ReportHealthStatusAsync();
            Assert.NotNull(report);
            Assert.Equal("Name", report.Name);
            Assert.Equal(FastHealthStatus.Inexistent, report.Status);
        }
    }
}