using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MoodleAiStudio.Models;

namespace MoodleAiStudio.Services;

public sealed partial class CodeRunnerService
{
    private static readonly HttpClient SharedHttp = new()
    {
        Timeout = TimeSpan.FromSeconds(25)
    };

    private readonly ConcurrentDictionary<string, string?> _localToolCache = new(StringComparer.OrdinalIgnoreCase);

    public static string NormalizeLanguage(string? language, string? fileName = null)
    {
        var raw = language?.Trim().ToLowerInvariant() ?? "";
        if (raw is "py" or "python" or "python3") return "python";
        if (raw is "cpp" or "c++" or "cxx") return "cpp";
        if (raw is "java") return "java";
        if (raw is "c") return "c";

        var ext = Path.GetExtension(fileName ?? "")?.ToLowerInvariant();
        return ext switch
        {
            ".py" => "python",
            ".cpp" or ".cc" or ".cxx" or ".hpp" => "cpp",
            ".java" => "java",
            _ => "c"
        };
    }

    public string? FindLocalTool(string lang)
    {
        var norm = NormalizeLanguage(lang);
        if (_localToolCache.TryGetValue(norm, out var cached))
            return cached;

        string[] candidates = norm switch
        {
            "c" => OperatingSystem.IsWindows()
                ? ["gcc.exe", "clang.exe", @"C:\msys64\ucrt64\bin\gcc.exe", @"C:\msys64\mingw64\bin\gcc.exe", @"C:\MinGW\bin\gcc.exe"]
                : ["gcc", "clang", "/usr/bin/gcc", "/usr/bin/clang"],
            "cpp" => OperatingSystem.IsWindows()
                ? ["g++.exe", "clang++.exe", @"C:\msys64\ucrt64\bin\g++.exe", @"C:\msys64\mingw64\bin\g++.exe", @"C:\MinGW\bin\g++.exe"]
                : ["g++", "clang++", "/usr/bin/g++", "/usr/bin/clang++"],
            "python" => OperatingSystem.IsWindows()
                ? ["python.exe", "python3.exe", "py.exe"]
                : ["python3", "python", "/usr/bin/python3"],
            "java" => OperatingSystem.IsWindows()
                ? ["javac.exe"]
                : ["javac", "/usr/bin/javac"],
            _ => []
        };

        string? found = null;
        foreach (var candidate in candidates)
        {
            if (IsExecutableWorking(candidate, norm == "python" ? "--version" : "-version", norm))
            {
                found = candidate;
                break;
            }
        }

        _localToolCache[norm] = found;
        return found;
    }

    public Dictionary<string, string?> GetDetectedLocalTools() => new()
    {
        ["c"] = ShortToolName(FindLocalTool("c")),
        ["python"] = ShortToolName(FindLocalTool("python")),
        ["cpp"] = ShortToolName(FindLocalTool("cpp")),
        ["java"] = ShortToolName(FindLocalTool("java"))
    };

    private static string? ShortToolName(string? path) =>
        path is null ? null : Path.GetFileName(path);

    private static bool IsExecutableWorking(string candidate, string versionArg, string normLang)
    {
        try
        {
            if (Path.IsPathRooted(candidate) && !File.Exists(candidate))
                return false;

            var psi = new ProcessStartInfo(candidate, normLang == "java" ? "-version" : "--version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc is null || !proc.WaitForExit(1500) || proc.ExitCode != 0)
                return false;

            if (normLang == "python")
            {
                var outText = proc.StandardOutput.ReadToEnd() + proc.StandardError.ReadToEnd();
                return outText.Contains("Python", StringComparison.OrdinalIgnoreCase);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<RunCodeResponse> RunAsync(
        string code, string? stdin, string? language, string? fileName, CancellationToken ct)
    {
        var normLang = NormalizeLanguage(language, fileName);
        if (string.IsNullOrWhiteSpace(code))
        {
            return new RunCodeResponse(false, "validation", "none", 1, "", $"Editor is empty. Write or generate {normLang.ToUpperInvariant()} code first.", "Editor is empty.", 0);
        }

        var localTool = FindLocalTool(normLang);
        if (localTool is not null)
        {
            var localRes = await RunLocallyAsync(normLang, localTool, code, stdin ?? "", fileName, ct);
            if (localRes is not null) return localRes;
        }

        var judge0 = await TryRunJudge0Async(normLang, code, stdin ?? "", ct);
        if (judge0 is not null) return judge0;

        var wandbox = await TryRunWandboxAsync(normLang, code, stdin ?? "", ct);
        if (wandbox is not null) return wandbox;

        return new RunCodeResponse(
            false,
            "runner-unavailable",
            "none",
            1,
            "",
            $"No local {normLang} runtime found and cloud runner APIs (Judge0 CE / Wandbox) were unreachable.",
            $"No {normLang} runtime available. Check internet access for the free zero-setup cloud runner.",
            0);
    }

    private static async Task<RunCodeResponse?> RunLocallyAsync(
        string lang, string tool, string code, string stdin, string? fileName, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var tempDir = Path.Combine(Path.GetTempPath(), $"moodle-ai-{lang}-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(tempDir);

        try
        {
            if (lang == "python")
            {
                var pyFile = Path.Combine(tempDir, "main.py");
                await File.WriteAllTextAsync(pyFile, code, Encoding.UTF8, ct);
                var runPsi = CreateRunPsi(tool, tempDir, "main.py");
                return await ExecuteRunProcessAsync(runPsi, stdin, $"Local ({Path.GetFileName(tool)})", "", sw, ct);
            }

            if (lang == "java")
            {
                var className = ExtractJavaPublicClass(code) ?? "Main";
                var javaFileName = $"{className}.java";
                await File.WriteAllTextAsync(Path.Combine(tempDir, javaFileName), code, Encoding.UTF8, ct);

                var compilePsi = CreateCompilePsi(tool, tempDir, javaFileName);
                var (cCode, cOut, cErr) = await RunCompileAsync(compilePsi, ct);
                if (cCode != 0)
                {
                    sw.Stop();
                    var err = string.IsNullOrWhiteSpace(cErr) ? cOut : cErr;
                    return new RunCodeResponse(false, "compile", $"Local ({Path.GetFileName(tool)})", cCode, cOut, err, err, sw.ElapsedMilliseconds);
                }

                var javaRunner = tool.Replace("javac", "java", StringComparison.OrdinalIgnoreCase);
                var runPsi = CreateRunPsi(javaRunner, tempDir, className);
                return await ExecuteRunProcessAsync(runPsi, stdin, $"Local ({Path.GetFileName(tool)})", cErr, sw, ct);
            }

            // C or C++
            var ext = lang == "cpp" ? ".cpp" : ".c";
            var srcName = !string.IsNullOrWhiteSpace(fileName) && Path.GetExtension(fileName).Equals(ext, StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileName(fileName)
                : $"main{ext}";
            var exeName = OperatingSystem.IsWindows() ? "main.exe" : "main";
            await File.WriteAllTextAsync(Path.Combine(tempDir, srcName), code, Encoding.UTF8, ct);

            var cPsi = lang == "cpp"
                ? CreateCompilePsi(tool, tempDir, "-std=c++17", "-Wall", srcName, "-o", exeName)
                : CreateCompilePsi(tool, tempDir, "-std=c11", "-Wall", srcName, "-lm", "-o", exeName);

            var (exitCode, compOut, compErr) = await RunCompileAsync(cPsi, ct);
            if (exitCode != 0)
            {
                sw.Stop();
                var err = string.IsNullOrWhiteSpace(compErr) ? compOut : compErr;
                return new RunCodeResponse(false, "compile", $"Local ({Path.GetFileName(tool)})", exitCode, compOut, err, err, sw.ElapsedMilliseconds);
            }

            var exePsi = CreateRunPsi(Path.Combine(tempDir, exeName), tempDir);
            return await ExecuteRunProcessAsync(exePsi, stdin, $"Local ({Path.GetFileName(tool)})", compErr, sw, ct);
        }
        catch
        {
            return null;
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static ProcessStartInfo CreateCompilePsi(string tool, string workDir, params string[] args)
    {
        var psi = new ProcessStartInfo(tool)
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    private static ProcessStartInfo CreateRunPsi(string exe, string workDir, params string[] args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunCompileAsync(ProcessStartInfo psi, CancellationToken ct)
    {
        using var proc = Process.Start(psi)!;
        var outTask = proc.StandardOutput.ReadToEndAsync(ct);
        var errTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        return (proc.ExitCode, await outTask, await errTask);
    }

    private static async Task<RunCodeResponse> ExecuteRunProcessAsync(
        ProcessStartInfo runPsi, string stdin, string runnerLabel, string compileErr, Stopwatch sw, CancellationToken ct)
    {
        using var runProc = Process.Start(runPsi)!;
        if (!string.IsNullOrEmpty(stdin))
        {
            await runProc.StandardInput.WriteAsync(stdin);
        }
        runProc.StandardInput.Close();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

        var outTask = runProc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var errTask = runProc.StandardError.ReadToEndAsync(timeoutCts.Token);

        try
        {
            await runProc.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { runProc.Kill(true); } catch { }
            sw.Stop();
            return new RunCodeResponse(false, "runtime-timeout", runnerLabel, -1, "",
                "Program timed out after 5 seconds (possible infinite loop or waiting for stdin input).",
                "Runtime Timeout (5s): check loops or provide required stdin inputs.",
                sw.ElapsedMilliseconds);
        }

        var stdout = await outTask;
        var stderr = await errTask;
        sw.Stop();

        var combinedErr = JoinNonEmpty(compileErr, stderr);
        var ok = runProc.ExitCode == 0 && string.IsNullOrWhiteSpace(stderr);
        return new RunCodeResponse(ok, ok ? "passed" : "runtime", runnerLabel, runProc.ExitCode, stdout, stderr, combinedErr, sw.ElapsedMilliseconds);
    }

    private static async Task<RunCodeResponse?> TryRunJudge0Async(string lang, string code, string stdin, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            // Judge0 CE IDs: 50 = C (GCC 9.2.0), 71 = Python (3.8.1), 54 = C++ (GCC 9.2.0), 62 = Java (OpenJDK 13.0.1)
            int langId = lang switch
            {
                "python" => 71,
                "cpp" => 54,
                "java" => 62,
                _ => 50
            };

            var payload = JsonSerializer.Serialize(new
            {
                source_code = code,
                language_id = langId,
                stdin
            });

            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            var resp = await SharedHttp.PostAsync("https://ce.judge0.com/submissions?base64_encoded=false&wait=true", content, ct);
            if (!resp.IsSuccessStatusCode) return null;

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var compileOut = root.TryGetProperty("compile_output", out var co) && co.ValueKind == JsonValueKind.String ? co.GetString() ?? "" : "";
            var stdout = root.TryGetProperty("stdout", out var so) && so.ValueKind == JsonValueKind.String ? so.GetString() ?? "" : "";
            var stderr = root.TryGetProperty("stderr", out var se) && se.ValueKind == JsonValueKind.String ? se.GetString() ?? "" : "";
            var message = root.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String ? msg.GetString() ?? "" : "";

            int statusId = 0;
            string statusDesc = "";
            if (root.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.Object)
            {
                statusId = st.TryGetProperty("id", out var sid) ? sid.GetInt32() : 0;
                statusDesc = st.TryGetProperty("description", out var sd) ? sd.GetString() ?? "" : "";
            }

            sw.Stop();

            if (statusId == 3 && string.IsNullOrWhiteSpace(stderr))
            {
                return new RunCodeResponse(true, "passed", $"Cloud (Judge0 {lang.ToUpperInvariant()})", 0, stdout, "", "", sw.ElapsedMilliseconds);
            }

            var stage = statusId == 6 ? "compile" : "runtime";
            var combined = JoinNonEmpty(compileOut, stderr, message);
            if (string.IsNullOrWhiteSpace(combined) && !string.IsNullOrWhiteSpace(statusDesc))
            {
                combined = statusDesc;
            }

            return new RunCodeResponse(false, stage, $"Cloud (Judge0 {lang.ToUpperInvariant()})", statusId == 3 ? 0 : 1, stdout, combined, combined, sw.ElapsedMilliseconds);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<RunCodeResponse?> TryRunWandboxAsync(string lang, string code, string stdin, CancellationToken ct)
    {
        string[] compilers = lang switch
        {
            "python" => ["cpython-3.12.7", "cpython-head"],
            "cpp" => ["gcc-head"],
            "java" => ["openjdk-head"],
            _ => ["gcc-head-c"]
        };

        var options = lang switch
        {
            "cpp" => "warning,c++17",
            "c" => "warning,c11",
            _ => ""
        };

        foreach (var compiler in compilers)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var payload = JsonSerializer.Serialize(new
                {
                    compiler,
                    code,
                    stdin,
                    options,
                    save = false
                });

                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                var resp = await SharedHttp.PostAsync("https://wandbox.org/api/compile.json", content, ct);
                if (!resp.IsSuccessStatusCode) continue;

                var json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                var statusStr = root.TryGetProperty("status", out var st) ? st.GetString() ?? "1" : "1";
                var exitCode = int.TryParse(statusStr, out var ec) ? ec : 1;
                var compilerErr = root.TryGetProperty("compiler_error", out var ce) ? ce.GetString() ?? "" : "";
                var compilerMsg = root.TryGetProperty("compiler_message", out var cm) ? cm.GetString() ?? "" : "";
                var progOut = root.TryGetProperty("program_output", out var po) ? po.GetString() ?? "" : "";
                var progErr = root.TryGetProperty("program_error", out var pe) ? pe.GetString() ?? "" : "";

                sw.Stop();
                var combined = JoinNonEmpty(compilerErr, progErr);
                var ok = exitCode == 0 && string.IsNullOrWhiteSpace(compilerErr) && string.IsNullOrWhiteSpace(progErr);
                var stage = !string.IsNullOrWhiteSpace(compilerErr) ? "compile" : (ok ? "passed" : "runtime");

                return new RunCodeResponse(ok, stage, $"Cloud (Wandbox {lang.ToUpperInvariant()})", exitCode, progOut, combined,
                    string.IsNullOrWhiteSpace(combined) ? compilerMsg : combined, sw.ElapsedMilliseconds);
            }
            catch
            {
                // try next candidate
            }
        }

        return null;
    }

    private static string? ExtractJavaPublicClass(string code)
    {
        var m = JavaPublicClassRegex().Match(code);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static string JoinNonEmpty(params string?[] parts) =>
        string.Join("\n", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));

    [GeneratedRegex(@"\bpublic\s+class\s+([A-Za-z_][A-Za-z0-9_]*)\b")]
    private static partial Regex JavaPublicClassRegex();
}
