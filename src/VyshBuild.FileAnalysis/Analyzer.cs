using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace VyshBuild.FileAnalysis;

public sealed record CheckItem(
    string Name,
    string Status,
    string Message);

public sealed record BuildReport(
    Guid ReportId,
    Guid SubmissionId,
    Guid FileId,
    string AssignmentId,
    string StudentName,
    string StudentGroup,
    int AttemptNumber,
    string FileName,
    long FileSizeBytes,
    string DetectedLanguage,
    string Status,
    bool IsSuccess,
    int Score,
    string Verdict,
    List<CheckItem> Checks,
    List<string> Files,
    List<string> Log,
    DateTime AnalyzedAtUtc,
    long DurationMs);

public sealed record AnalyzeRequest(
    Guid SubmissionId,
    Guid FileId,
    string AssignmentId,
    string StudentName,
    string? StudentGroup,
    int AttemptNumber,
    string FileName);

public static class BuildAnalyzer
{
    private static readonly string[] SourceExts = { ".cs", ".py", ".cpp", ".cc", ".c", ".h", ".java", ".js", ".ts" };
    private static readonly string[] ProjectFiles = { ".csproj", ".sln", "cmakelists.txt", "makefile", "requirements.txt", "pyproject.toml", "package.json", "pom.xml", "build.gradle" };

    public static BuildReport Analyze(AnalyzeRequest req, byte[] content)
    {
        var sw = Stopwatch.StartNew();
        var now = DateTime.UtcNow;
        var checks = new List<CheckItem>();
        var files = new List<string>();
        var log = new List<string>
        {
            $"[{now:HH:mm:ss}] Старт проверки: {req.FileName} (студент: {req.StudentName}, задание: {req.AssignmentId}, попытка #{req.AttemptNumber})"
        };

        if (content.Length == 0)
        {
            checks.Add(new CheckItem("Размер файла", "Fail", "Файл пустой (0 байт) — собирать нечего."));
            log.Add("[FAIL] Файл пустой (0 байт).");
            return Finish(req, content.Length, "unknown", checks, files, log, now, sw);
        }

        checks.Add(new CheckItem("Размер файла", "Pass", $"Размер файла: {content.Length} байт."));
        log.Add($"[PASS] Размер файла: {content.Length} байт.");

        var extracted = new List<(string Path, byte[] Bytes)>();
        var isZip = req.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

        if (isZip)
        {
            try
            {
                using var ms = new MemoryStream(content);
                using var zip = new ZipArchive(ms, ZipArchiveMode.Read);

                foreach (var entry in zip.Entries)
                {
                    var path = entry.FullName.Replace('\\', '/');
                    if (path.EndsWith('/') || IsMacOsJunk(path))
                        continue;

                    if (path.Contains("..") || path.StartsWith('/'))
                    {
                        checks.Add(new CheckItem("Целостность архива", "Fail", $"Небезопасный путь в архиве: {path}"));
                        log.Add($"[FAIL] Опасный путь: {path}");
                        return Finish(req, content.Length, "unknown", checks, files, log, now, sw);
                    }

                    using var s = entry.Open();
                    using var outMs = new MemoryStream();
                    s.CopyTo(outMs);
                    extracted.Add((path, outMs.ToArray()));
                }

                if (extracted.Count == 0)
                {
                    checks.Add(new CheckItem("Целостность архива", "Fail", "ZIP-архив пустой."));
                    log.Add("[FAIL] Архив пустой.");
                    return Finish(req, content.Length, "unknown", checks, files, log, now, sw);
                }

                checks.Add(new CheckItem("Целостность архива", "Pass", $"Архив распакован, файлов: {extracted.Count}."));
                log.Add($"[PASS] ZIP-архив валиден ({extracted.Count} файлов).");
            }
            catch (InvalidDataException)
            {
                checks.Add(new CheckItem("Целостность архива", "Fail", "ZIP-архив повреждён или имеет неверный формат."));
                log.Add("[FAIL] Ошибка чтения ZIP-архива.");
                return Finish(req, content.Length, "unknown", checks, files, log, now, sw);
            }
        }
        else
        {
            extracted.Add((req.FileName, content));
            log.Add($"[INFO] Загружен одиночный файл: {req.FileName}");
        }

        files.AddRange(extracted.Select(f => f.Path).Take(50));

        var sourceFiles = extracted
            .Where(f => SourceExts.Contains(Path.GetExtension(f.Path).ToLowerInvariant()))
            .ToList();

        var language = DetectLanguage(extracted);

        if (sourceFiles.Count == 0)
        {
            var msg = extracted.All(f => Path.GetExtension(f.Path).ToLowerInvariant() is ".md" or ".txt" or ".pdf")
                ? "В архиве только README / текстовые файлы, исходного кода нет."
                : "Не найдено файлов с исходным кодом (.cs, .py, .cpp, .java, .js, .ts).";

            checks.Add(new CheckItem("Исходный код", "Fail", msg));
            log.Add($"[FAIL] {msg}");
            return Finish(req, content.Length, language, checks, files, log, now, sw);
        }

        checks.Add(new CheckItem("Исходный код", "Pass", $"Найдено исходников: {sourceFiles.Count} (язык: {language})."));
        log.Add($"[PASS] Найдено исходников: {sourceFiles.Count}, язык: {language}.");

        var hasManifest = extracted.Any(f =>
            ProjectFiles.Contains(Path.GetFileName(f.Path).ToLowerInvariant()) ||
            ProjectFiles.Contains(Path.GetExtension(f.Path).ToLowerInvariant()));

        if (hasManifest)
        {
            checks.Add(new CheckItem("Файл проекта", "Pass", "Найден файл конфигурации сборки (.csproj / CMakeLists.txt / requirements.txt / package.json и т.п.)."));
            log.Add("[PASS] Файл конфигурации сборки найден.");
        }
        else if (!isZip || language == "Python")
        {
            checks.Add(new CheckItem("Файл проекта", "Warn", "Нет файла проекта/зависимостей (для скрипта допустимо, но лучше добавить)."));
            log.Add("[WARN] Файл проекта не найден.");
        }
        else
        {
            checks.Add(new CheckItem("Файл проекта", "Fail", "В архиве нет файла сборки (.csproj, CMakeLists.txt, Makefile, pom.xml или package.json)."));
            log.Add("[FAIL] Отсутствует файл сборки.");
        }

        var hasEntryPoint = HasEntryPoint(sourceFiles, language);
        if (hasEntryPoint)
        {
            checks.Add(new CheckItem("Точка входа", "Pass", "Обнаружена точка входа (Program.cs / Main / __main__ / main)."));
            log.Add("[PASS] Точка входа найдена.");
        }
        else
        {
            checks.Add(new CheckItem("Точка входа", "Fail", "Не найдена точка входа (Program.cs, Main, if __name__ == '__main__', int main и т.д.)."));
            log.Add("[FAIL] Точка входа не найдена.");
        }

        var brokenFile = FindBrokenBracesFile(sourceFiles);
        if (brokenFile is not null)
        {
            checks.Add(new CheckItem("Базовый синтаксис", "Fail", $"Несбалансированные фигурные скобки в файле '{brokenFile}'."));
            log.Add($"[FAIL] Несбалансированные скобки в {brokenFile}.");
        }
        else
        {
            checks.Add(new CheckItem("Базовый синтаксис", "Pass", "Исходники непустые, базовый баланс блоков в порядке."));
            log.Add("[PASS] Базовая проверка синтаксиса пройдена.");
        }

        return Finish(req, content.Length, language, checks, files, log, now, sw);
    }

    private static BuildReport Finish(
        AnalyzeRequest req, long size, string lang,
        List<CheckItem> checks, List<string> files, List<string> log,
        DateTime now, Stopwatch sw)
    {
        sw.Stop();
        var fails = checks.Count(c => c.Status == "Fail");
        var warns = checks.Count(c => c.Status == "Warn");

        string status;
        bool isSuccess;
        string verdict;

        if (fails > 0)
        {
            status = "Red";
            isSuccess = false;
            verdict = $"Сборка не прошла (ошибок: {fails}). Спать пока рано.";
        }
        else if (warns > 0)
        {
            status = "Warning";
            isSuccess = true;
            verdict = $"Проект собираемый, но есть замечания ({warns}).";
        }
        else
        {
            status = "Green";
            isSuccess = true;
            verdict = "Зелёный билд — если зелёное, можно спать!";
        }

        var score = Math.Clamp(100 - fails * 35 - warns * 10, 0, 100);
        if (!isSuccess && score > 45) score = 45;

        log.Add($"[RESULT] {status.ToUpperInvariant()} | Успешно: {(isSuccess ? "ДА" : "НЕТ")} | Балл: {score}/100 | {sw.ElapsedMilliseconds} мс");

        return new BuildReport(
            ReportId: Guid.NewGuid(),
            SubmissionId: req.SubmissionId,
            FileId: req.FileId,
            AssignmentId: req.AssignmentId.Trim(),
            StudentName: req.StudentName.Trim(),
            StudentGroup: string.IsNullOrWhiteSpace(req.StudentGroup) ? "—" : req.StudentGroup.Trim(),
            AttemptNumber: req.AttemptNumber > 0 ? req.AttemptNumber : 1,
            FileName: req.FileName,
            FileSizeBytes: size,
            DetectedLanguage: lang,
            Status: status,
            IsSuccess: isSuccess,
            Score: score,
            Verdict: verdict,
            Checks: checks,
            Files: files,
            Log: log,
            AnalyzedAtUtc: now,
            DurationMs: sw.ElapsedMilliseconds);
    }

    private static bool IsMacOsJunk(string path) =>
        path.Contains("__MACOSX/") || path.EndsWith(".DS_Store") || path.EndsWith("Thumbs.db");

    private static string DetectLanguage(List<(string Path, byte[] Bytes)> files)
    {
        if (files.Any(f => f.Path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || f.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))) return "C# / .NET";
        if (files.Any(f => f.Path.EndsWith(".py", StringComparison.OrdinalIgnoreCase))) return "Python";
        if (files.Any(f => f.Path.EndsWith(".cpp", StringComparison.OrdinalIgnoreCase) || f.Path.EndsWith(".c", StringComparison.OrdinalIgnoreCase))) return "C / C++";
        if (files.Any(f => f.Path.EndsWith(".java", StringComparison.OrdinalIgnoreCase))) return "Java";
        if (files.Any(f => f.Path.EndsWith(".js", StringComparison.OrdinalIgnoreCase) || f.Path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))) return "JS / TS";
        return "unknown";
    }

    private static bool HasEntryPoint(List<(string Path, byte[] Bytes)> sources, string lang)
    {
        foreach (var (path, bytes) in sources)
        {
            var name = Path.GetFileName(path);
            var text = Encoding.UTF8.GetString(bytes);
            if (string.IsNullOrWhiteSpace(text)) continue;

            if (lang == "C# / .NET" && (name.Equals("Program.cs", StringComparison.OrdinalIgnoreCase) || text.Contains("Main("))) return true;
            if (lang == "Python" && (name.Equals("main.py", StringComparison.OrdinalIgnoreCase) || name.Equals("app.py", StringComparison.OrdinalIgnoreCase) || text.Contains("__main__"))) return true;
            if (lang == "C / C++" && Regex.IsMatch(text, @"\bint\s+main\s*\(")) return true;
            if (lang == "Java" && text.Contains("static void main")) return true;
            if (lang == "JS / TS" && (name is "index.js" or "main.js" or "index.ts" or "main.ts" || sources.Count == 1)) return true;
        }

        return false;
    }

    private static string? FindBrokenBracesFile(List<(string Path, byte[] Bytes)> sources)
    {
        foreach (var (path, bytes) in sources)
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is not (".cs" or ".cpp" or ".cc" or ".c" or ".java" or ".js" or ".ts"))
                continue;

            var text = Encoding.UTF8.GetString(bytes);
            var balance = 0;
            foreach (var ch in text)
            {
                if (ch == '{') balance++;
                else if (ch == '}') balance--;
                if (balance < 0) return path;
            }

            if (balance != 0) return path;
        }

        return null;
    }
}
