using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using VyshBuild.FileStoring;

var builder = WebApplication.CreateBuilder(args);

var dataDir = Environment.GetEnvironmentVariable("DATA_DIR")
    ?? Path.Combine(AppContext.BaseDirectory, "data", "storing");

const long maxFileSize = 20L * 1024 * 1024;
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = maxFileSize + 1024 * 1024);
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = maxFileSize + 1024 * 1024);
builder.Services.AddSingleton(_ => new SubmissionStore(dataDir, maxFileSize));

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { service = "file-storing", status = "ok" }));

app.MapPost("/internal/submissions", async (HttpRequest req, SubmissionStore store, CancellationToken ct) =>
{
    if (!req.HasFormContentType)
        return Results.BadRequest(new { error = "Ожидается multipart/form-data (assignmentId, studentName, file)." });

    var form = await req.ReadFormAsync(ct);
    var assignmentId = form["assignmentId"].ToString().Trim();
    var studentName = form["studentName"].ToString().Trim();
    var studentGroup = form["studentGroup"].ToString().Trim();
    var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();

    if (string.IsNullOrWhiteSpace(assignmentId) || string.IsNullOrWhiteSpace(studentName))
        return Results.BadRequest(new { error = "Нужно указать assignmentId и studentName." });

    if (file is null)
        return Results.BadRequest(new { error = "Не приложен файл (поле 'file')." });

    try
    {
        await using var stream = file.OpenReadStream();
        var submission = await store.SaveAsync(assignmentId, studentName, studentGroup, file.FileName, stream, ct);
        return Results.Created($"/internal/submissions/{submission.SubmissionId}", submission);
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
}).DisableAntiforgery();

app.MapGet("/internal/submissions", (string? assignmentId, string? studentName, SubmissionStore store) =>
    Results.Ok(store.List(assignmentId, studentName)));

app.MapGet("/internal/submissions/{submissionId:guid}", (Guid submissionId, SubmissionStore store) =>
{
    var submission = store.FindById(submissionId);
    return submission is null
        ? Results.NotFound(new { error = $"Сдача {submissionId} не найдена." })
        : Results.Ok(submission);
});

app.MapGet("/internal/files/{fileId:guid}/content", (Guid fileId, HttpResponse resp, SubmissionStore store) =>
{
    var result = store.OpenFile(fileId);
    if (result is null)
        return Results.NotFound(new { error = $"Файл {fileId} не найден." });

    resp.Headers["X-File-Name"] = Uri.EscapeDataString(result.Value.Submission.FileName);
    return Results.File(result.Value.Stream, "application/octet-stream", result.Value.Submission.FileName);
});

app.Run();

namespace VyshBuild.FileStoring
{
    public sealed record SubmissionInfo(
        Guid SubmissionId,
        Guid FileId,
        string AssignmentId,
        string StudentName,
        string StudentGroup,
        int AttemptNumber,
        string FileName,
        long SizeBytes,
        string Sha256,
        DateTime SubmittedAtUtc);

    public sealed class SubmissionStore
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        private readonly string _blobsDir;
        private readonly string _metaFile;
        private readonly long _maxFileSize;
        private readonly object _lock = new();
        private readonly List<SubmissionInfo> _items;

        public SubmissionStore(string dataDir, long maxFileSize = 20L * 1024 * 1024)
        {
            _blobsDir = Path.Combine(dataDir, "blobs");
            _metaFile = Path.Combine(dataDir, "submissions.json");
            _maxFileSize = maxFileSize;

            Directory.CreateDirectory(_blobsDir);
            _items = File.Exists(_metaFile)
                ? JsonSerializer.Deserialize<List<SubmissionInfo>>(File.ReadAllText(_metaFile), JsonOptions) ?? new()
                : new();
        }

        public async Task<SubmissionInfo> SaveAsync(
            string assignmentId,
            string studentName,
            string? studentGroup,
            string rawFileName,
            Stream content,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(assignmentId) || string.IsNullOrWhiteSpace(studentName))
                throw new InvalidOperationException("Поля assignmentId и studentName обязательны.");

            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, ct);
            var bytes = ms.ToArray();

            if (bytes.Length > _maxFileSize)
                throw new InvalidOperationException($"Файл больше лимита ({_maxFileSize / (1024 * 1024)} МБ).");

            var fileId = Guid.NewGuid();
            var safeName = Path.GetFileName((rawFileName ?? "").Replace('\\', '/')).Trim();
            if (string.IsNullOrEmpty(safeName)) safeName = "submission.bin";

            await File.WriteAllBytesAsync(BlobPath(fileId), bytes, ct);
            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

            lock (_lock)
            {
                var attempts = _items.Count(s =>
                    s.AssignmentId.Equals(assignmentId, StringComparison.OrdinalIgnoreCase) &&
                    s.StudentName.Equals(studentName, StringComparison.OrdinalIgnoreCase));

                var item = new SubmissionInfo(
                    SubmissionId: Guid.NewGuid(),
                    FileId: fileId,
                    AssignmentId: assignmentId.Trim(),
                    StudentName: studentName.Trim(),
                    StudentGroup: string.IsNullOrWhiteSpace(studentGroup) ? "—" : studentGroup.Trim(),
                    AttemptNumber: attempts + 1,
                    FileName: safeName,
                    SizeBytes: bytes.Length,
                    Sha256: hash,
                    SubmittedAtUtc: DateTime.UtcNow);

                _items.Add(item);
                File.WriteAllText(_metaFile, JsonSerializer.Serialize(_items, JsonOptions));
                return item;
            }
        }

        public SubmissionInfo? FindById(Guid submissionId)
        {
            lock (_lock) return _items.FirstOrDefault(s => s.SubmissionId == submissionId);
        }

        public IReadOnlyList<SubmissionInfo> List(string? assignmentId = null, string? studentName = null)
        {
            lock (_lock)
            {
                IEnumerable<SubmissionInfo> query = _items;
                if (!string.IsNullOrWhiteSpace(assignmentId))
                    query = query.Where(s => s.AssignmentId.Equals(assignmentId.Trim(), StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(studentName))
                    query = query.Where(s => s.StudentName.Equals(studentName.Trim(), StringComparison.OrdinalIgnoreCase));

                return query.OrderByDescending(s => s.SubmittedAtUtc).ToList();
            }
        }

        public (SubmissionInfo Submission, Stream Stream)? OpenFile(Guid fileId)
        {
            SubmissionInfo? item;
            lock (_lock) item = _items.FirstOrDefault(s => s.FileId == fileId);
            if (item is null) return null;

            var path = BlobPath(fileId);
            if (!File.Exists(path)) return null;

            return (item, File.OpenRead(path));
        }

        private string BlobPath(Guid fileId) => Path.Combine(_blobsDir, $"{fileId:D}.bin");
    }
}
