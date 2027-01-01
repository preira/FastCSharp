using System.Text.Json;

namespace FastCSharp.Observability.Tests
{
    public class HealthReportTest
    {
        [Fact]
        public void Constructor_SetsProperties()
        {
            var report = new HealthReport("service", HealthStatus.Healthy, "desc");
            Assert.Equal("service", report.Name);
            Assert.Equal(HealthStatus.Healthy, report.Status);
            Assert.Equal("desc", report.Description);
            Assert.Empty(report.Dependencies);
        }

        [Fact]
        public void AddDependency_AddsDependency()
        {
            var main = new HealthReport("main", HealthStatus.Healthy);
            var dep = new HealthReport("dep", HealthStatus.Degraded, "problem");
            main.AddDependency(dep);
            Assert.Single(main.Dependencies);
            Assert.True(main.Dependencies.ContainsKey("dep"));
            Assert.Equal(dep, main.Dependencies["dep"]);
        }

        private static HealthReport Report(string name, HealthStatus status, string? description, params HealthReport[] dependencies)
        {
            var report = new HealthReport(name, status, description);
            foreach (var dependency in dependencies) report.AddDependency(dependency);
            return report;
        }

        [Fact]
        public void AddDependency_AcceptsTheSameNameTwice()
        {
            var first = new HealthReport("RabbitSubscriber`1", HealthStatus.Healthy);
            var second = new HealthReport("RabbitSubscriber`1", HealthStatus.Unhealthy);
            var main = Report("main", HealthStatus.Healthy, null, first, second);
            Assert.Same(first, main.Dependencies["RabbitSubscriber`1"]);
            Assert.Same(second, main.Dependencies["RabbitSubscriber`1 (2)"]);
        }

        [Fact]
        public void AddDependency_NumbersEachRepeatedName()
        {
            var main = Report("main", HealthStatus.Healthy, null, Report("a", HealthStatus.Healthy, null), Report("a", HealthStatus.Healthy, null), Report("a", HealthStatus.Healthy, null));
            Assert.Equal(["a", "a (2)", "a (3)"], main.Dependencies.Keys.Order());
        }

        [Fact]
        public void Summarize_OnlyDescribesWhatIsNotHealthy()
        {
            var main = Report("main", HealthStatus.Degraded, null, Report("fine", HealthStatus.Healthy, "all good"), Report("queue", HealthStatus.Unhealthy, "no queue"));
            var summary = main.Summarize();
            Assert.DoesNotContain("all good", summary);
            Assert.Contains("no queue", summary);
            Assert.DoesNotContain("\"description\":\"\"", summary);
        }

        [Fact]
        public void ToString_IsAJsonWithTheWholeTree()
        {
            var main = Report("main", HealthStatus.Healthy, null,
                Report("first", HealthStatus.Healthy, "fila \"orders\" não existe\n"),
                Report("second", HealthStatus.Degraded, "problem", Report("third", HealthStatus.Unhealthy, "down")));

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
            var main = Report("main", HealthStatus.Healthy, null, Report("dep", HealthStatus.Healthy, null, Report("below", HealthStatus.Healthy, null)));
            Assert.Equal("Healthy", main.Summarize());
        }

        [Fact]
        public void Summarize_NoticesAProblemAnywhereInTheTree()
        {
            var main = Report("main", HealthStatus.Healthy, null, 
                Report("fine", HealthStatus.Healthy, null),
                Report("publisher", HealthStatus.Healthy, null, Report("pool", HealthStatus.Unhealthy, "down")));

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
            Assert.Equal(HealthStatus.Inexistent, report.Status);
        }
    }
}