using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using VyshBuild.Gateway;

var builder = WebApplication.CreateBuilder(args);

var fileStoringUrl = Environment.GetEnvironmentVariable("FILE_STORING_URL") ?? "http://localhost:8081";
var fileAnalysisUrl = Environment.GetEnvironmentVariable("FILE_ANALYSIS_URL") ?? "http://localhost:8082";

const long maxUploadBytes = 21L * 1024 * 1024;
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = maxUploadBytes);
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = maxUploadBytes);

builder.Services.AddHttpClient("FileStoring", c =>
{
    c.BaseAddress = new Uri(fileStoringUrl.TrimEnd('/') + "/");
    c.Timeout = TimeSpan.FromSeconds(15);
});

builder.Services.AddHttpClient("FileAnalysis", c =>
{
    c.BaseAddress = new Uri(fileAnalysisUrl.TrimEnd('/') + "/");
    c.Timeout = TimeSpan.FromSeconds(15);
});

var app = builder.Build();

app.MapGet("/", () => Results.Content(GatewayHtml.Home, "text/html; charset=utf-8"));
app.MapGet("/swagger", () => Results.Content(GatewayHtml.Swagger, "text/html; charset=utf-8"));
app.MapGet("/openapi.json", () => Results.Content(GatewayHtml.OpenApiJson, "application/json; charset=utf-8"));

app.MapGet("/health", async (IHttpClientFactory factory, CancellationToken ct) =>
{
    var storingUp = await GatewayHelper.PingAsync(factory.CreateClient("FileStoring"), ct);
    var analysisUp = await GatewayHelper.PingAsync(factory.CreateClient("FileAnalysis"), ct);

    return Results.Ok(new
    {
        service = "api-gateway",
        status = storingUp && analysisUp ? "ok" : "degraded",
        dependencies = new[]
        {
            new { service = "file-storing", up = storingUp },
            new { service = "file-analysis", up = analysisUp },
        },
    });
});

app.MapPost("/api/submissions", async (HttpRequest req, IHttpClientFactory factory, CancellationToken ct) =>
{
    if (!req.HasFormContentType)
        return Results.BadRequest(new { error = "Ожидается multipart/form-data (assignmentId, studentName, file)." });

    var form = await req.ReadFormAsync(ct);
    var assignmentId = form["assignmentId"].ToString().Trim();
    var studentName = form["studentName"].ToString().Trim();
    var studentGroup = form["studentGroup"].ToString().Trim();
    var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();

    if (string.IsNullOrWhiteSpace(assignmentId) || string.IsNullOrWhiteSpace(studentName) || file is null)
        return Results.BadRequest(new { error = "Нужно заполнить assignmentId, studentName и приложить file." });

    var storingClient = factory.CreateClient("FileStoring");
    SubmissionDto submission;
    try
    {
        using var multipart = new MultipartFormDataContent();
        multipart.Add(new StringContent(assignmentId), "assignmentId");
        multipart.Add(new StringContent(studentName), "studentName");
        if (!string.IsNullOrWhiteSpace(studentGroup))
            multipart.Add(new StringContent(studentGroup), "studentGroup");

        await using var stream = file.OpenReadStream();
        multipart.Add(new StreamContent(stream), "file", file.FileName);

        using var storeResp = await storingClient.PostAsync("/internal/submissions", multipart, ct);
        if (!storeResp.IsSuccessStatusCode)
            return await GatewayHelper.ForwardErrorAsync(storeResp, "file-storing", ct);

        submission = (await storeResp.Content.ReadFromJsonAsync<SubmissionDto>(cancellationToken: ct))!;
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
    {
        return GatewayHelper.Unavailable("file-storing", ex is TaskCanceledException,
            "Сервис хранения файлов (file-storing) временно недоступен. Сдача не сохранена.");
    }

    var analysisClient = factory.CreateClient("FileAnalysis");
    try
    {
        using var analyzeResp = await analysisClient.PostAsJsonAsync("/internal/analyze", new
        {
            submissionId = submission.SubmissionId,
            fileId = submission.FileId,
            assignmentId = submission.AssignmentId,
            studentName = submission.StudentName,
            studentGroup = submission.StudentGroup,
            attemptNumber = submission.AttemptNumber,
            fileName = submission.FileName,
        }, ct);

        if (!analyzeResp.IsSuccessStatusCode)
            return await GatewayHelper.ForwardErrorAsync(analyzeResp, "file-analysis", ct);

        using var doc = await JsonDocument.ParseAsync(await analyzeResp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var report = doc.RootElement.Clone();
        var reportId = report.GetProperty("reportId").GetGuid();

        return Results.Created($"/api/submissions/{submission.SubmissionId}", GatewayHelper.BuildResponse(submission, report, reportId));
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
    {
        var retryUrl = $"/api/submissions/{submission.SubmissionId}/analyze";
        return Results.Json(new
        {
            error = ex is TaskCanceledException ? "gateway_timeout" : "service_unavailable",
            failedService = "file-analysis",
            message = $"Файл сохранён, но сервис анализа (file-analysis) недоступен. Повторите анализ позже через POST {retryUrl}.",
            savedSubmission = submission,
            retryAnalyzeUrl = retryUrl,
        }, statusCode: ex is TaskCanceledException ? 504 : 503);
    }
}).DisableAntiforgery();

app.MapPost("/api/submissions/{submissionId:guid}/analyze", async (Guid submissionId, IHttpClientFactory factory, CancellationToken ct) =>
{
    SubmissionDto submission;
    try
    {
        using var resp = await factory.CreateClient("FileStoring").GetAsync($"/internal/submissions/{submissionId}", ct);
        if (!resp.IsSuccessStatusCode) return await GatewayHelper.ForwardErrorAsync(resp, "file-storing", ct);
        submission = (await resp.Content.ReadFromJsonAsync<SubmissionDto>(cancellationToken: ct))!;
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
    {
        return GatewayHelper.Unavailable("file-storing", ex is TaskCanceledException, "Сервис хранения файлов недоступен.");
    }

    try
    {
        using var analyzeResp = await factory.CreateClient("FileAnalysis").PostAsJsonAsync("/internal/analyze", new
        {
            submissionId = submission.SubmissionId,
            fileId = submission.FileId,
            assignmentId = submission.AssignmentId,
            studentName = submission.StudentName,
            studentGroup = submission.StudentGroup,
            attemptNumber = submission.AttemptNumber,
            fileName = submission.FileName,
        }, ct);

        if (!analyzeResp.IsSuccessStatusCode) return await GatewayHelper.ForwardErrorAsync(analyzeResp, "file-analysis", ct);

        using var doc = await JsonDocument.ParseAsync(await analyzeResp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var report = doc.RootElement.Clone();
        var reportId = report.GetProperty("reportId").GetGuid();
        return Results.Ok(GatewayHelper.BuildResponse(submission, report, reportId));
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
    {
        return GatewayHelper.Unavailable("file-analysis", ex is TaskCanceledException, "Сервис анализа всё ещё недоступен.");
    }
});

app.MapGet("/api/submissions", (string? assignmentId, string? studentName, IHttpClientFactory f, CancellationToken ct) =>
{
    var qs = new List<string>();
    if (!string.IsNullOrWhiteSpace(assignmentId)) qs.Add($"assignmentId={Uri.EscapeDataString(assignmentId)}");
    if (!string.IsNullOrWhiteSpace(studentName)) qs.Add($"studentName={Uri.EscapeDataString(studentName)}");
    var path = "/internal/submissions" + (qs.Count > 0 ? "?" + string.Join("&", qs) : "");
    return GatewayHelper.ProxyGetAsync(f.CreateClient("FileStoring"), "file-storing", path, ct);
});

app.MapGet("/api/files/{fileId:guid}", async (Guid fileId, IHttpClientFactory f, CancellationToken ct) =>
{
    try
    {
        using var resp = await f.CreateClient("FileStoring").GetAsync($"/internal/files/{fileId}/content", ct);
        if (!resp.IsSuccessStatusCode) return await GatewayHelper.ForwardErrorAsync(resp, "file-storing", ct);
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        var fileName = resp.Headers.TryGetValues("X-File-Name", out var v) ? Uri.UnescapeDataString(v.First()) : $"{fileId}.bin";
        return Results.File(bytes, "application/octet-stream", fileName);
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
    {
        return GatewayHelper.Unavailable("file-storing", ex is TaskCanceledException, "Сервис хранения файлов недоступен.");
    }
});

app.MapGet("/api/reports/{reportId:guid}", (Guid reportId, IHttpClientFactory f, CancellationToken ct) =>
    GatewayHelper.ProxyGetAsync(f.CreateClient("FileAnalysis"), "file-analysis", $"/internal/reports/{reportId}", ct));

app.MapGet("/api/reports/{reportId:guid}/log", (Guid reportId, IHttpClientFactory f, CancellationToken ct) =>
    GatewayHelper.ProxyGetAsync(f.CreateClient("FileAnalysis"), "file-analysis", $"/internal/reports/{reportId}/log", ct));

app.MapGet("/api/reports/{reportId:guid}/card", (Guid reportId, IHttpClientFactory f, CancellationToken ct) =>
    GatewayHelper.ProxyGetAsync(f.CreateClient("FileAnalysis"), "file-analysis", $"/internal/reports/{reportId}/card", ct));

app.MapGet("/api/assignments", (IHttpClientFactory f, CancellationToken ct) =>
    GatewayHelper.ProxyGetAsync(f.CreateClient("FileAnalysis"), "file-analysis", "/internal/assignments", ct));

app.MapGet("/assignments/{assignmentId}/reports", (string assignmentId, string? mode, IHttpClientFactory f, CancellationToken ct) =>
    GatewayHelper.ProxyGetAsync(f.CreateClient("FileAnalysis"), "file-analysis",
        $"/internal/assignments/{Uri.EscapeDataString(assignmentId)}/reports?mode={Uri.EscapeDataString(mode ?? "all")}", ct));

app.MapGet("/api/assignments/{assignmentId}/reports", (string assignmentId, string? mode, IHttpClientFactory f, CancellationToken ct) =>
    GatewayHelper.ProxyGetAsync(f.CreateClient("FileAnalysis"), "file-analysis",
        $"/internal/assignments/{Uri.EscapeDataString(assignmentId)}/reports?mode={Uri.EscapeDataString(mode ?? "all")}", ct));

app.MapGet("/api/assignments/{assignmentId}/dashboard", (string assignmentId, string? mode, IHttpClientFactory f, CancellationToken ct) =>
    GatewayHelper.ProxyGetAsync(f.CreateClient("FileAnalysis"), "file-analysis",
        $"/internal/assignments/{Uri.EscapeDataString(assignmentId)}/dashboard?mode={Uri.EscapeDataString(mode ?? "latest")}", ct));

app.Run();

namespace VyshBuild.Gateway
{
    public sealed record SubmissionDto(
        Guid SubmissionId, Guid FileId, string AssignmentId, string StudentName, string StudentGroup,
        int AttemptNumber, string FileName, long SizeBytes, string Sha256, DateTime SubmittedAtUtc);

    public static class GatewayHelper
    {
        public static async Task<bool> PingAsync(HttpClient client, CancellationToken ct)
        {
            try { using var r = await client.GetAsync("/health", ct); return r.IsSuccessStatusCode; }
            catch { return false; }
        }

        public static IResult Unavailable(string service, bool isTimeout, string message) =>
            Results.Json(new
            {
                error = isTimeout ? "gateway_timeout" : "service_unavailable",
                failedService = service,
                message,
            }, statusCode: isTimeout ? 504 : 503);

        public static async Task<IResult> ForwardErrorAsync(HttpResponseMessage resp, string service, CancellationToken ct)
        {
            var body = await resp.Content.ReadAsStringAsync(ct);
            var code = (int)resp.StatusCode;
            var statusCode = code is 400 or 404 or 503 or 504 ? code : 502;
            return Results.Json(new
            {
                error = $"upstream_http_{code}",
                failedService = service,
                message = string.IsNullOrWhiteSpace(body) ? $"Сервис {service} вернул ошибку HTTP {code}." : body,
            }, statusCode: statusCode);
        }

        public static async Task<IResult> ProxyGetAsync(HttpClient client, string service, string path, CancellationToken ct)
        {
            try
            {
                using var resp = await client.GetAsync(path, ct);
                if (!resp.IsSuccessStatusCode) return await ForwardErrorAsync(resp, service, ct);
                var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                var contentType = resp.Content.Headers.ContentType?.ToString() ?? "application/json; charset=utf-8";
                return Results.Bytes(bytes, contentType);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                return Unavailable(service, ex is TaskCanceledException, $"Сервис {service} временно недоступен.");
            }
        }

        public static object BuildResponse(SubmissionDto s, JsonElement report, Guid reportId)
        {
            var enc = Uri.EscapeDataString(s.AssignmentId);
            return new
            {
                submission = s,
                report,
                links = new
                {
                    report = $"/api/reports/{reportId}",
                    card = $"/api/reports/{reportId}/card",
                    log = $"/api/reports/{reportId}/log",
                    artifact = $"/api/files/{s.FileId}",
                    assignmentReports = $"/assignments/{enc}/reports",
                    assignmentDashboard = $"/api/assignments/{enc}/dashboard",
                },
            };
        }
    }

    internal static class GatewayHtml
    {
        public const string Home = """
            <!DOCTYPE html><html lang="ru"><head><meta charset="utf-8"><title>ВышBuild</title>
            <style>
              body { font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif; background: #0f172a; color: #e2e8f0; max-width: 720px; margin: 0 auto; padding: 24px; }
              a { color: #38bdf8; text-decoration: none; }
              .card { background: #1e293b; border: 1px solid #334155; border-radius: 12px; padding: 18px 20px; margin-bottom: 16px; }
              label { display: block; margin-top: 10px; font-size: 13px; color: #94a3b8; }
              input { width: 100%; box-sizing: border-box; padding: 9px; margin-top: 4px; border-radius: 8px; border: 1px solid #475569; background: #0f172a; color: #f8fafc; }
              button { margin-top: 14px; width: 100%; padding: 11px; border: none; border-radius: 8px; background: #0284c7; color: #fff; font-weight: 700; cursor: pointer; }
              #out { margin-top: 14px; padding: 12px; border-radius: 8px; background: #0f172a; display: none; }
            </style></head><body>
              <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:16px;">
                <div><h1 style="margin:0;">ВышBuild</h1><small style="color:#4ade80;">Если зелёное — можно спать</small></div>
                <div style="display:flex;gap:14px;"><a href="/swagger">Swagger UI</a><a href="/health">Health</a></div>
              </div>
              <div class="card">
                <h2 style="margin-top:0;">Отправить домашнюю работу</h2>
                <form id="f">
                  <label>ФИО студента *</label><input name="studentName" required placeholder="Кузнецов Артём" />
                  <label>Группа</label><input name="studentGroup" placeholder="БПИ241" />
                  <label>Задание (assignmentId) *</label><input name="assignmentId" required value="HW-3" />
                  <label>Файл или ZIP-архив *</label><input name="file" type="file" required />
                  <button type="submit">Загрузить и проверить</button>
                </form>
                <div id="out"></div>
              </div>
              <div class="card"><b>Сервисы:</b> <span id="health">проверка…</span></div>
              <script>
                fetch('/health').then(r => r.json()).then(d => {
                  document.getElementById('health').textContent = d.dependencies.map(x => `${x.service}: ${x.up ? 'UP' : 'DOWN'}`).join(' | ');
                });
                document.getElementById('f').onsubmit = async (e) => {
                  e.preventDefault();
                  const out = document.getElementById('out');
                  out.style.display = 'block'; out.textContent = 'Сохранение и проверка…';
                  const res = await fetch('/api/submissions', { method: 'POST', body: new FormData(e.target) });
                  const data = await res.json();
                  if (!res.ok) { out.textContent = `Ошибка HTTP ${res.status}: ${data.message || data.error}`; return; }
                  out.innerHTML = `<b>[${data.report.status}]</b> ${data.report.verdict} (${data.report.score}/100)<br><br>` +
                    `<a href="${data.links.card}">Карточка билда</a> · <a href="${data.links.log}">Лог</a> · <a href="${data.links.assignmentDashboard}">Сводка преподавателя</a>`;
                };
              </script>
            </body></html>
            """;

        public const string Swagger = """
            <!DOCTYPE html><html lang="ru"><head><meta charset="utf-8"><title>ВышBuild — Swagger</title>
            <link rel="stylesheet" href="https://unpkg.com/swagger-ui-dist@5.17.14/swagger-ui.css" /></head>
            <body style="margin:0;"><div id="swagger-ui"></div>
            <script src="https://unpkg.com/swagger-ui-dist@5.17.14/swagger-ui-bundle.js"></script>
            <script>SwaggerUIBundle({ url: '/openapi.json', dom_id: '#swagger-ui' });</script></body></html>
            """;

        public const string OpenApiJson = """
            {
              "openapi": "3.0.3",
              "info": { "title": "ВышBuild API", "version": "1.0" },
              "paths": {
                "/health": { "get": { "summary": "Статус Gateway и микросервисов", "responses": { "200": { "description": "OK" } } } },
                "/api/submissions": {
                  "post": {
                    "summary": "Отправить работу на проверку (Store → Analyze)",
                    "requestBody": {
                      "required": true,
                      "content": {
                        "multipart/form-data": {
                          "schema": {
                            "type": "object",
                            "required": ["assignmentId", "studentName", "file"],
                            "properties": {
                              "assignmentId": { "type": "string", "example": "HW-3" },
                              "studentName": { "type": "string", "example": "Кузнецов Артём" },
                              "studentGroup": { "type": "string", "example": "БПИ241" },
                              "file": { "type": "string", "format": "binary" }
                            }
                          }
                        }
                      }
                    },
                    "responses": { "201": { "description": "Создан отчёт" }, "503": { "description": "Один из сервисов недоступен" } }
                  },
                  "get": { "summary": "Список сдач", "responses": { "200": { "description": "OK" } } }
                },
                "/api/submissions/{submissionId}/analyze": {
                  "post": {
                    "summary": "Повторно запустить анализ сохранённой сдачи",
                    "parameters": [{ "name": "submissionId", "in": "path", "required": true, "schema": { "type": "string", "format": "uuid" } }],
                    "responses": { "200": { "description": "OK" }, "503": { "description": "Сервис недоступен" } }
                  }
                },
                "/api/files/{fileId}": {
                  "get": {
                    "summary": "Скачать файл сдачи",
                    "parameters": [{ "name": "fileId", "in": "path", "required": true, "schema": { "type": "string", "format": "uuid" } }],
                    "responses": { "200": { "description": "Файл" } }
                  }
                },
                "/api/reports/{reportId}": {
                  "get": {
                    "summary": "Отчёт проверки (JSON)",
                    "parameters": [{ "name": "reportId", "in": "path", "required": true, "schema": { "type": "string", "format": "uuid" } }],
                    "responses": { "200": { "description": "BuildReport" } }
                  }
                },
                "/api/reports/{reportId}/card": {
                  "get": {
                    "summary": "Визуализация: HTML-карточка билда",
                    "parameters": [{ "name": "reportId", "in": "path", "required": true, "schema": { "type": "string", "format": "uuid" } }],
                    "responses": { "200": { "description": "HTML" } }
                  }
                },
                "/api/reports/{reportId}/log": {
                  "get": {
                    "summary": "Текстовый лог проверки",
                    "parameters": [{ "name": "reportId", "in": "path", "required": true, "schema": { "type": "string", "format": "uuid" } }],
                    "responses": { "200": { "description": "text/plain" } }
                  }
                },
                "/assignments/{assignmentId}/reports": {
                  "get": {
                    "summary": "Сводка преподавателя по заданию (JSON)",
                    "parameters": [
                      { "name": "assignmentId", "in": "path", "required": true, "schema": { "type": "string" } },
                      { "name": "mode", "in": "query", "schema": { "type": "string", "enum": ["all", "latest", "best"], "default": "all" } }
                    ],
                    "responses": { "200": { "description": "Аналитика" } }
                  }
                },
                "/api/assignments/{assignmentId}/dashboard": {
                  "get": {
                    "summary": "Визуализация: HTML-дашборд преподавателя",
                    "parameters": [
                      { "name": "assignmentId", "in": "path", "required": true, "schema": { "type": "string" } },
                      { "name": "mode", "in": "query", "schema": { "type": "string", "enum": ["all", "latest", "best"], "default": "latest" } }
                    ],
                    "responses": { "200": { "description": "HTML" } }
                  }
                }
              }
            }
            """;
    }
}
