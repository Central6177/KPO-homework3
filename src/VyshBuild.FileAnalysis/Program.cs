using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using VyshBuild.FileAnalysis;

var builder = WebApplication.CreateBuilder(args);

var dataDir = Environment.GetEnvironmentVariable("DATA_DIR")
    ?? Path.Combine(AppContext.BaseDirectory, "data", "analysis");

var fileStoringUrl = Environment.GetEnvironmentVariable("FILE_STORING_URL") ?? "http://localhost:8081";

builder.Services.AddSingleton(_ => new ReportStore(dataDir));
builder.Services.AddHttpClient("FileStoring", client =>
{
    client.BaseAddress = new Uri(fileStoringUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(15);
});

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { service = "file-analysis", status = "ok" }));

app.MapPost("/internal/analyze", async (
    AnalyzeRequest req,
    IHttpClientFactory httpFactory,
    ReportStore store,
    CancellationToken ct) =>
{
    if (req.SubmissionId == Guid.Empty || req.FileId == Guid.Empty)
        return Results.BadRequest(new { error = "Нужно передать submissionId и fileId." });

    var client = httpFactory.CreateClient("FileStoring");
    byte[] fileBytes;

    try
    {
        using var resp = await client.GetAsync($"/internal/files/{req.FileId}/content", ct);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            return Results.NotFound(new { error = $"Файл {req.FileId} не найден в File Storing Service." });
        if (!resp.IsSuccessStatusCode)
            return Results.Json(new { error = $"File Storing Service вернул HTTP {(int)resp.StatusCode}." }, statusCode: 502);

        fileBytes = await resp.Content.ReadAsByteArrayAsync(ct);
    }
    catch (TaskCanceledException)
    {
        return Results.Json(new { error = "Таймаут при обращении к File Storing Service.", failedService = "file-storing" }, statusCode: 504);
    }
    catch (HttpRequestException)
    {
        return Results.Json(new { error = "File Storing Service недоступен.", failedService = "file-storing" }, statusCode: 503);
    }

    var report = BuildAnalyzer.Analyze(req, fileBytes);
    store.Add(report);
    return Results.Created($"/internal/reports/{report.ReportId}", report);
});

app.MapGet("/internal/reports/{reportId:guid}", (Guid reportId, ReportStore store) =>
{
    var report = store.FindById(reportId);
    return report is null ? Results.NotFound(new { error = $"Отчёт {reportId} не найден." }) : Results.Ok(report);
});

app.MapGet("/internal/reports/by-submission/{submissionId:guid}", (Guid submissionId, ReportStore store) =>
{
    var report = store.FindBySubmissionId(submissionId);
    return report is null ? Results.NotFound(new { error = $"Отчёт для сдачи {submissionId} не найден." }) : Results.Ok(report);
});

app.MapGet("/internal/reports/{reportId:guid}/log", (Guid reportId, ReportStore store) =>
{
    var report = store.FindById(reportId);
    return report is null
        ? Results.NotFound(new { error = $"Отчёт {reportId} не найден." })
        : Results.Text(string.Join(Environment.NewLine, report.Log) + Environment.NewLine, "text/plain; charset=utf-8");
});

app.MapGet("/internal/reports/{reportId:guid}/card", (Guid reportId, ReportStore store) =>
{
    var report = store.FindById(reportId);
    return report is null
        ? Results.NotFound(new { error = $"Отчёт {reportId} не найден." })
        : Results.Content(HtmlViews.BuildCard(report), "text/html; charset=utf-8");
});

app.MapGet("/internal/assignments", (ReportStore store) => Results.Ok(store.ListAssignments()));

app.MapGet("/internal/assignments/{assignmentId}/reports", (string assignmentId, string? mode, ReportStore store) =>
    Results.Ok(store.GetAssignmentAnalytics(assignmentId, mode ?? "all")));

app.MapGet("/internal/assignments/{assignmentId}/dashboard", (string assignmentId, string? mode, ReportStore store) =>
    Results.Content(HtmlViews.Dashboard(store.GetAssignmentAnalytics(assignmentId, mode ?? "latest")), "text/html; charset=utf-8"));

app.Run();

namespace VyshBuild.FileAnalysis
{
    public sealed record AssignmentAnalytics(
        string AssignmentId,
        string Mode,
        int TotalSubmissions,
        int UniqueStudents,
        int GreenCount,
        int WarningCount,
        int RedCount,
        int PassedCount,
        double PassRatePercent,
        List<BuildReport> Reports);

    public sealed record AssignmentOverview(
        string AssignmentId,
        int TotalSubmissions,
        int UniqueStudents,
        int PassedCount);

    public sealed class ReportStore
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        private readonly string _filePath;
        private readonly object _lock = new();
        private readonly List<BuildReport> _reports;

        public ReportStore(string dataDir)
        {
            Directory.CreateDirectory(dataDir);
            _filePath = Path.Combine(dataDir, "reports.json");
            _reports = File.Exists(_filePath)
                ? JsonSerializer.Deserialize<List<BuildReport>>(File.ReadAllText(_filePath), JsonOptions) ?? new()
                : new();
        }

        public void Add(BuildReport report)
        {
            lock (_lock)
            {
                _reports.Add(report);
                File.WriteAllText(_filePath, JsonSerializer.Serialize(_reports, JsonOptions));
            }
        }

        public BuildReport? FindById(Guid reportId)
        {
            lock (_lock) return _reports.FirstOrDefault(r => r.ReportId == reportId);
        }

        public BuildReport? FindBySubmissionId(Guid submissionId)
        {
            lock (_lock) return _reports.Where(r => r.SubmissionId == submissionId).OrderByDescending(r => r.AnalyzedAtUtc).FirstOrDefault();
        }

        public AssignmentAnalytics GetAssignmentAnalytics(string assignmentId, string mode)
        {
            List<BuildReport> all;
            lock (_lock)
            {
                all = _reports
                    .Where(r => r.AssignmentId.Equals(assignmentId.Trim(), StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            var normalizedMode = mode.Trim().ToLowerInvariant() is "latest" or "best" ? mode.Trim().ToLowerInvariant() : "all";
            var selected = normalizedMode switch
            {
                "latest" => all.GroupBy(r => r.StudentName, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.OrderByDescending(r => r.AttemptNumber).ThenByDescending(r => r.AnalyzedAtUtc).First())
                    .OrderByDescending(r => r.AnalyzedAtUtc).ToList(),
                "best" => all.GroupBy(r => r.StudentName, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.OrderByDescending(r => r.IsSuccess).ThenByDescending(r => r.Score).First())
                    .OrderByDescending(r => r.Score).ToList(),
                _ => all.OrderByDescending(r => r.AnalyzedAtUtc).ToList(),
            };

            var uniqueStudents = all.Select(r => r.StudentName).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            var passed = selected.Count(r => r.IsSuccess);
            var passRate = selected.Count == 0 ? 0.0 : Math.Round(passed * 100.0 / selected.Count, 1);

            return new AssignmentAnalytics(
                AssignmentId: assignmentId.Trim(),
                Mode: normalizedMode,
                TotalSubmissions: all.Count,
                UniqueStudents: uniqueStudents,
                GreenCount: selected.Count(r => r.Status == "Green"),
                WarningCount: selected.Count(r => r.Status == "Warning"),
                RedCount: selected.Count(r => r.Status == "Red"),
                PassedCount: passed,
                PassRatePercent: passRate,
                Reports: selected);
        }

        public List<AssignmentOverview> ListAssignments()
        {
            List<string> ids;
            lock (_lock) ids = _reports.Select(r => r.AssignmentId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            return ids.Select(id =>
            {
                var a = GetAssignmentAnalytics(id, "latest");
                return new AssignmentOverview(id, a.TotalSubmissions, a.UniqueStudents, a.PassedCount);
            }).ToList();
        }
    }

    public static class HtmlViews
    {
        private static string E(string s) => WebUtility.HtmlEncode(s);

        private const string Style = """
            body { font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif; background: #0f172a; color: #e2e8f0; max-width: 960px; margin: 0 auto; padding: 24px; }
            a { color: #38bdf8; text-decoration: none; }
            .card { background: #1e293b; border: 1px solid #334155; border-radius: 12px; padding: 18px 20px; margin-bottom: 16px; }
            .Green { border-left: 6px solid #22c55e; }
            .Warning { border-left: 6px solid #f59e0b; }
            .Red { border-left: 6px solid #ef4444; }
            .badge { padding: 3px 9px; border-radius: 999px; font-size: 12px; font-weight: 700; }
            .Pass, .b-Green { background: #14532d; color: #86efac; }
            .Warn, .b-Warning { background: #78350f; color: #fde68a; }
            .Fail, .b-Red { background: #7f1d1d; color: #fca5a5; }
            table { width: 100%; border-collapse: collapse; font-size: 14px; }
            th, td { text-align: left; padding: 8px 10px; border-bottom: 1px solid #334155; }
            pre { background: #020617; color: #a7f3d0; padding: 12px; border-radius: 8px; overflow-x: auto; font-size: 13px; }
            .nav { display: flex; gap: 16px; margin-bottom: 16px; font-size: 14px; }
            """;

        public static string BuildCard(BuildReport r)
        {
            var rows = string.Concat(r.Checks.Select(c =>
                $"<tr><td><span class='badge {c.Status}'>{c.Status}</span></td><td><b>{E(c.Name)}</b></td><td>{E(c.Message)}</td></tr>"));
            var log = E(string.Join("\n", r.Log));
            var encId = Uri.EscapeDataString(r.AssignmentId);

            return $$"""
            <!DOCTYPE html><html lang="ru"><head><meta charset="utf-8"><title>ВышBuild — {{E(r.StudentName)}}</title><style>{{Style}}</style></head><body>
              <div class="nav">
                <a href="/"><b>ВышBuild</b></a>
                <a href="/api/assignments/{{encId}}/dashboard">Сводка по {{E(r.AssignmentId)}}</a>
                <a href="/api/reports/{{r.ReportId}}">JSON</a>
                <a href="/api/reports/{{r.ReportId}}/log">Лог</a>
                <a href="/api/files/{{r.FileId}}">Скачать файл</a>
              </div>
              <div class="card {{r.Status}}">
                <span class="badge b-{{r.Status}}">{{r.Status.ToUpperInvariant()}} · {{r.Score}}/100</span>
                <h2 style="margin:10px 0 6px;">{{E(r.Verdict)}}</h2>
                <div>Студент: <b>{{E(r.StudentName)}}</b> ({{E(r.StudentGroup)}}) · Задание: <b>{{E(r.AssignmentId)}}</b> (попытка #{{r.AttemptNumber}}) · Файл: <b>{{E(r.FileName)}}</b> ({{r.DetectedLanguage}})</div>
              </div>
              <div class="card">
                <h3>Проверки</h3>
                <table><thead><tr><th>Статус</th><th>Проверка</th><th>Комментарий</th></tr></thead><tbody>{{rows}}</tbody></table>
              </div>
              <div class="card"><h3>Лог сборки</h3><pre>{{log}}</pre></div>
            </body></html>
            """;
        }

        public static string Dashboard(AssignmentAnalytics a)
        {
            var encId = Uri.EscapeDataString(a.AssignmentId);
            var rows = a.Reports.Count == 0
                ? "<tr><td colspan='7'>Пока нет сдач по этому заданию.</td></tr>"
                : string.Concat(a.Reports.Select(r =>
                    $"<tr><td><b>{E(r.StudentName)}</b> ({E(r.StudentGroup)})</td><td>#{r.AttemptNumber}</td>" +
                    $"<td><span class='badge b-{r.Status}'>{r.Status}</span></td><td>{(r.IsSuccess ? "Да" : "Нет")}</td>" +
                    $"<td>{r.Score}/100</td><td>{E(r.FileName)}</td>" +
                    $"<td><a href='/api/reports/{r.ReportId}/card'>Карточка</a> · <a href='/api/files/{r.FileId}'>Файл</a></td></tr>"));

            return $$"""
            <!DOCTYPE html><html lang="ru"><head><meta charset="utf-8"><title>ВышBuild — {{E(a.AssignmentId)}}</title><style>{{Style}}</style></head><body>
              <div class="nav">
                <a href="/"><b>ВышBuild</b></a>
                <a href="/api/assignments/{{encId}}/dashboard?mode=latest">Последние</a>
                <a href="/api/assignments/{{encId}}/dashboard?mode=best">Лучшие</a>
                <a href="/api/assignments/{{encId}}/dashboard?mode=all">Все сдачи</a>
                <a href="/assignments/{{encId}}/reports?mode={{a.Mode}}">JSON сводка</a>
              </div>
              <div class="card">
                <h2 style="margin:0 0 8px;">Задание {{E(a.AssignmentId)}} (режим: {{a.Mode}})</h2>
                <div>Сдач: <b>{{a.TotalSubmissions}}</b> · Студентов: <b>{{a.UniqueStudents}}</b> · Зелёных: <b>{{a.GreenCount}}</b> · С замечаниями: <b>{{a.WarningCount}}</b> · Красных: <b>{{a.RedCount}}</b> · Успешно: <b>{{a.PassRatePercent}}%</b></div>
              </div>
              <div class="card">
                <table><thead><tr><th>Студент</th><th>Попытка</th><th>Статус</th><th>Собралось</th><th>Балл</th><th>Файл</th><th>Ссылки</th></tr></thead><tbody>{{rows}}</tbody></table>
              </div>
            </body></html>
            """;
        }
    }
}
