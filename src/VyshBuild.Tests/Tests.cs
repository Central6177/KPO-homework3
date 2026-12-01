using System.IO.Compression;
using System.Text;
using VyshBuild.FileAnalysis;
using VyshBuild.FileStoring;

namespace VyshBuild.Tests;

public class VyshBuildTests
{
    private static byte[] MakeZip(params (string Path, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in entries)
            {
                using var w = new StreamWriter(zip.CreateEntry(path).Open(), Encoding.UTF8);
                w.Write(content);
            }
        }

        return ms.ToArray();
    }

    private static AnalyzeRequest Req(string fileName, int attempt = 1, string student = "Кузнецов Артём") =>
        new(Guid.NewGuid(), Guid.NewGuid(), "HW-3", student, "БПИ241", attempt, fileName);

    [Fact]
    public void Valid_dotnet_zip_gets_green_status()
    {
        var zip = MakeZip(
            ("App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>"),
            ("Program.cs", "Console.WriteLine(\"ok\");"));

        var report = BuildAnalyzer.Analyze(Req("hw3.zip"), zip);

        Assert.Equal("Green", report.Status);
        Assert.True(report.IsSuccess);
        Assert.Equal(100, report.Score);
    }

    [Fact]
    public void Readme_only_zip_gets_red_status()
    {
        var zip = MakeZip(("README.md", "# Только README"));

        var report = BuildAnalyzer.Analyze(Req("readme.zip"), zip);

        Assert.Equal("Red", report.Status);
        Assert.False(report.IsSuccess);
    }

    [Fact]
    public void Empty_file_gets_red_status()
    {
        var report = BuildAnalyzer.Analyze(Req("empty.txt"), Array.Empty<byte>());

        Assert.Equal("Red", report.Status);
        Assert.False(report.IsSuccess);
    }

    [Fact]
    public void Broken_zip_gets_red_status()
    {
        var report = BuildAnalyzer.Analyze(Req("broken.zip"), Encoding.UTF8.GetBytes("not a zip"));

        Assert.Equal("Red", report.Status);
        Assert.False(report.IsSuccess);
    }

    [Fact]
    public void Python_without_requirements_passes_with_warning()
    {
        var zip = MakeZip(("main.py", "if __name__ == '__main__':\n    print(1)\n"));

        var report = BuildAnalyzer.Analyze(Req("py.zip"), zip);

        Assert.Equal("Warning", report.Status);
        Assert.True(report.IsSuccess);
    }

    [Fact]
    public void Unbalanced_braces_fail_syntax_check()
    {
        var code = Encoding.UTF8.GetBytes("class A { static void Main() { Console.WriteLine(1); }");

        var report = BuildAnalyzer.Analyze(Req("Program.cs"), code);

        Assert.Equal("Red", report.Status);
        Assert.False(report.IsSuccess);
    }

    [Fact]
    public async Task FileStoring_saves_file_and_counts_attempts()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"vyshbuild-test-{Guid.NewGuid():N}");
        try
        {
            var store = new SubmissionStore(dir);
            var bytes = Encoding.UTF8.GetBytes("hello");

            var first = await store.SaveAsync("HW-3", "Морозова Елена", "БПИ241", "v1.zip", new MemoryStream(bytes));
            var second = await store.SaveAsync("HW-3", "Морозова Елена", "БПИ241", "v2.zip", new MemoryStream(bytes));

            Assert.Equal(1, first.AttemptNumber);
            Assert.Equal(2, second.AttemptNumber);

            var opened = store.OpenFile(first.FileId);
            Assert.NotNull(opened);
            await using (opened!.Value.Stream)
            {
                using var ms = new MemoryStream();
                await opened.Value.Stream.CopyToAsync(ms);
                Assert.Equal(bytes, ms.ToArray());
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void ReportStore_analytics_supports_all_latest_and_best_modes()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"vyshbuild-rep-{Guid.NewGuid():N}");
        try
        {
            var store = new ReportStore(dir);
            var okZip = MakeZip(("App.csproj", "<Project/>"), ("Program.cs", "Console.WriteLine(1);"));
            var badZip = MakeZip(("README.md", "no code"));

            store.Add(BuildAnalyzer.Analyze(Req("a1.zip", attempt: 1, student: "Волков Денис"), badZip));
            store.Add(BuildAnalyzer.Analyze(Req("a2.zip", attempt: 2, student: "Волков Денис"), okZip));
            store.Add(BuildAnalyzer.Analyze(Req("a3.zip", attempt: 3, student: "Волков Денис"), Array.Empty<byte>()));

            Assert.Equal(3, store.GetAssignmentAnalytics("HW-3", "all").Reports.Count);

            var latest = store.GetAssignmentAnalytics("HW-3", "latest");
            Assert.Single(latest.Reports);
            Assert.Equal(3, latest.Reports[0].AttemptNumber);

            var best = store.GetAssignmentAnalytics("HW-3", "best");
            Assert.Single(best.Reports);
            Assert.Equal(2, best.Reports[0].AttemptNumber);
            Assert.True(best.Reports[0].IsSuccess);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Html_card_contains_status_and_escapes_student_name()
    {
        var okZip = MakeZip(("App.csproj", "<Project/>"), ("Program.cs", "Console.WriteLine(1);"));
        var report = BuildAnalyzer.Analyze(Req("hw.zip", student: "<b>Test</b>"), okZip);

        var html = HtmlViews.BuildCard(report);

        Assert.Contains("GREEN", html);
        Assert.DoesNotContain("<b>Test</b>", html);
        Assert.Contains("&lt;b&gt;Test&lt;/b&gt;", html);
    }
}
