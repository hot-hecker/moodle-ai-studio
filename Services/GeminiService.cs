using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MoodleAiStudio.Models;

namespace MoodleAiStudio.Services;

public sealed class GeminiService
{
    public const string DefaultModel = "gemini-3.5-flash";

    private static readonly HttpClient SharedHttp = new()
    {
        Timeout = TimeSpan.FromSeconds(45)
    };

    public async Task<(bool Ok, string? Error, GeminiFixResponse? Data)> FixOrExplainAsync(
        string apiKey, GeminiFixRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return (false, "Paste your Gemini API key first.", null);
        }

        var lang = CodeRunnerService.NormalizeLanguage(req.Language);
        var (langLabel, fenceLang, runRule, defaultRule) = lang switch
        {
            "python" => ("Python 3", "python",
                "Fix ALL syntax and runtime errors so the program runs cleanly under Python 3 reading input via input()/sys.stdin and exits with status 0.",
                "Ensure the code is complete, valid Python 3 using standard library only, handles edge cases cleanly, and runs without errors."),
            "cpp" => ("C++ (g++ C++17)", "cpp",
                "Fix ALL compilation warnings/errors and runtime bugs so the program compiles cleanly with g++ -std=c++17 and exits with status 0.",
                "Ensure the code is complete, valid standard C++17, handles edge cases cleanly, and compiles without errors."),
            "java" => ("Java (OpenJDK)", "java",
                "Fix ALL compilation errors and runtime exceptions. Use `public class Main` with `public static void main(String[] args)` and exit with status 0.",
                "Ensure the code is complete, valid Java using `public class Main`, handles edge cases cleanly, and compiles without errors."),
            _ => ("C (GCC/C11)", "c",
                "Fix ALL compilation warnings/errors and runtime bugs so the program compiles cleanly with gcc -std=c11 -lm and exits with status 0.",
                "Ensure the code is complete, valid standard C11 (avoid non-standard conio.h or gets()), handles edge cases cleanly, and compiles without errors.")
        };

        var activeModel = string.IsNullOrWhiteSpace(req.Model) ? DefaultModel : req.Model.Trim();
        var fallbackQueue = new Queue<string>(
            new[] { "gemini-2.5-flash", "gemini-2.0-flash" }
                .Where(m => !m.Equals(activeModel, StringComparison.OrdinalIgnoreCase)));

        var promptBuilder = new StringBuilder();
        promptBuilder.AppendLine($"You are an expert {langLabel} programming tutor and debugger.");

        if (!string.IsNullOrWhiteSpace(req.ProblemTitle))
        {
            promptBuilder.AppendLine($"Task: {req.ProblemTitle}");
        }
        if (!string.IsNullOrWhiteSpace(req.ProblemDescription))
        {
            promptBuilder.AppendLine("Problem Statement:");
            promptBuilder.AppendLine(req.ProblemDescription);
            promptBuilder.AppendLine();
        }
        if (!string.IsNullOrWhiteSpace(req.UserInstruction))
        {
            promptBuilder.AppendLine($"User Note: {req.UserInstruction}");
            promptBuilder.AppendLine();
        }
        if (!string.IsNullOrWhiteSpace(req.Stdin))
        {
            promptBuilder.AppendLine("Sample/Configured Stdin Input:");
            promptBuilder.AppendLine(req.Stdin);
            promptBuilder.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(req.Code))
        {
            promptBuilder.AppendLine($"Current {langLabel} Code:");
            promptBuilder.AppendLine($"```{fenceLang}");
            promptBuilder.AppendLine(req.Code);
            promptBuilder.AppendLine("```");
            promptBuilder.AppendLine();
        }
        else
        {
            promptBuilder.AppendLine($"The editor is currently empty. Write a complete, clean, standard {langLabel} solution for the problem.");
            promptBuilder.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(req.ErrorOutput))
        {
            promptBuilder.AppendLine("Compiler / Runtime Errors or Failing Test Cases Observed:");
            promptBuilder.AppendLine(req.ErrorOutput);
            promptBuilder.AppendLine();
            promptBuilder.AppendLine("Pay strict attention to every failing test case (`--- Input ---`, `--- Program output ---`, `--- Expected output ---`), exact wording, punctuation, casing, whitespace, and edge cases like negative/invalid inputs.");
            promptBuilder.AppendLine(runRule);
        }
        else
        {
            promptBuilder.AppendLine(defaultRule);
        }

        object requestBody;
        if (req.IncludeExplanation)
        {
            promptBuilder.AppendLine();
            promptBuilder.AppendLine($$"""Return STRICT JSON matching: {"code": "<full runnable {{langLabel}} source>", "explanation": "<concise bullet-point explanation of bugs fixed and how the code works>"}.""");
            requestBody = new
            {
                contents = new[]
                {
                    new { role = "user", parts = new[] { new { text = promptBuilder.ToString() } } }
                },
                generationConfig = new
                {
                    temperature = 0.2,
                    responseMimeType = "application/json"
                }
            };
        }
        else
        {
            promptBuilder.AppendLine();
            promptBuilder.AppendLine($"Return ONLY the complete, runnable {langLabel} source code. Do NOT include any explanation, commentary, or markdown prose.");
            requestBody = new
            {
                contents = new[]
                {
                    new { role = "user", parts = new[] { new { text = promptBuilder.ToString() } } }
                },
                generationConfig = new
                {
                    temperature = 0.15
                }
            };
        }

        int callsMade = 0;
        const int maxHttpAttempts = 4;

        for (int attempt = 1; attempt <= maxHttpAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var endpoint = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(activeModel)}:generateContent?key={Uri.EscapeDataString(apiKey.Trim())}";
            try
            {
                callsMade++;
                var jsonPayload = JsonSerializer.Serialize(requestBody);
                using var content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
                var resp = await SharedHttp.PostAsync(endpoint, content, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);

                if (!resp.IsSuccessStatusCode)
                {
                    var rawErr = TryExtractGeminiError(body);
                    var statusCode = (int)resp.StatusCode;

                    if ((statusCode == 404 || (statusCode == 503 && attempt >= 2)) && fallbackQueue.Count > 0)
                    {
                        activeModel = fallbackQueue.Dequeue();
                        await Task.Delay(500, ct);
                        continue;
                    }

                    if (statusCode is 429 or 500 or 502 or 503 or 504 && attempt < maxHttpAttempts)
                    {
                        int delayMs = statusCode == 429 ? 2500 * attempt : 1100 * attempt;
                        if (resp.Headers.RetryAfter?.Delta is TimeSpan raDelta)
                        {
                            delayMs = Math.Clamp((int)raDelta.TotalMilliseconds, 1000, 12000);
                        }
                        else if (resp.Headers.RetryAfter?.Date is DateTimeOffset raDate)
                        {
                            var ms = (int)(raDate - DateTimeOffset.UtcNow).TotalMilliseconds;
                            if (ms > 0) delayMs = Math.Clamp(ms, 1000, 12000);
                        }
                        await Task.Delay(delayMs, ct);
                        continue;
                    }

                    var friendly = statusCode switch
                    {
                        400 => $"Gemini rejected the request (400): {rawErr ?? "check prompt or key format."}",
                        401 or 403 => $"Invalid or restricted Gemini API key ({statusCode}): {rawErr ?? "check API key permissions."}",
                        404 => $"Model '{activeModel}' not found or unavailable (404): {rawErr ?? "choose another model in the top bar."}",
                        429 => $"Gemini quota / rate limit reached (429): {rawErr ?? "wait a few seconds and retry."}",
                        _ => rawErr ?? $"Gemini API HTTP {statusCode}"
                    };
                    return (false, friendly, null);
                }

                var (rawText, blockReason) = ExtractCandidateResult(body);
                if (!string.IsNullOrWhiteSpace(blockReason) && string.IsNullOrWhiteSpace(rawText))
                {
                    return (false, $"Gemini blocked or halted output ({blockReason}).", null);
                }
                if (string.IsNullOrWhiteSpace(rawText))
                {
                    return (false, "Gemini returned an empty response.", null);
                }

                if (req.IncludeExplanation)
                {
                    var (code, explanation) = ParseJsonOrFallback(rawText);
                    var cleanCode = StripCodeFences(code);
                    if (string.IsNullOrWhiteSpace(cleanCode))
                    {
                        return (false, "Gemini response did not include runnable code.", null);
                    }
                    return (true, null, new GeminiFixResponse(cleanCode, explanation, activeModel, callsMade));
                }

                var directCode = StripCodeFences(rawText);
                if (string.IsNullOrWhiteSpace(directCode))
                {
                    return (false, "Gemini response contained no source code.", null);
                }
                return (true, null, new GeminiFixResponse(directCode, null, activeModel, callsMade));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (TaskCanceledException) when (attempt < maxHttpAttempts)
            {
                await Task.Delay(1000 * attempt, ct);
            }
            catch (HttpRequestException ex) when (attempt < maxHttpAttempts)
            {
                await Task.Delay(1200 * attempt, ct);
                if (attempt == maxHttpAttempts)
                {
                    return (false, $"Gemini network error: {ex.Message}", null);
                }
            }
            catch (Exception ex)
            {
                return (false, $"Gemini request failed: {ex.Message}", null);
            }
        }

        return (false, "Gemini request timed out after retries.", null);
    }

    private static string? TryExtractGeminiError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err) &&
                err.TryGetProperty("message", out var msg))
            {
                return msg.GetString();
            }
        }
        catch { }
        return null;
    }

    private static (string? Text, string? BlockReason) ExtractCandidateResult(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        if (root.TryGetProperty("promptFeedback", out var fb) &&
            fb.TryGetProperty("blockReason", out var br) &&
            br.ValueKind == JsonValueKind.String)
        {
            var reason = br.GetString();
            if (!string.IsNullOrWhiteSpace(reason))
                return (null, reason);
        }

        if (!root.TryGetProperty("candidates", out var candidates) ||
            candidates.ValueKind != JsonValueKind.Array ||
            candidates.GetArrayLength() == 0)
        {
            return (null, null);
        }

        var cand0 = candidates[0];
        string? finishReason = cand0.TryGetProperty("finishReason", out var fr) && fr.ValueKind == JsonValueKind.String
            ? fr.GetString()
            : null;

        if (!cand0.TryGetProperty("content", out var contentEl) ||
            !contentEl.TryGetProperty("parts", out var parts))
        {
            return (null, finishReason);
        }

        var sb = new StringBuilder();
        foreach (var part in parts.EnumerateArray())
        {
            if (part.TryGetProperty("text", out var t))
            {
                sb.Append(t.GetString());
            }
        }
        var text = sb.ToString();
        return (text, string.IsNullOrWhiteSpace(text) ? finishReason : null);
    }

    private static (string Code, string? Explanation) ParseJsonOrFallback(string raw)
    {
        var cleaned = raw.Trim();
        if (cleaned.StartsWith("```"))
        {
            cleaned = StripCodeFences(cleaned);
        }

        try
        {
            using var doc = JsonDocument.Parse(cleaned);
            var root = doc.RootElement;
            var code = root.TryGetProperty("code", out var cEl) ? cEl.GetString() ?? "" : "";
            var exp = root.TryGetProperty("explanation", out var eEl) ? eEl.GetString() : null;
            if (!string.IsNullOrWhiteSpace(code))
            {
                return (code, exp);
            }
        }
        catch
        {
            // Fallback if model returned fenced code + prose
        }

        var fenceMatch = Regex.Match(raw, @"```(?:c|cpp|c\+\+|python|py|java)?\s*\r?\n([\s\S]*?)```", RegexOptions.IgnoreCase);
        if (fenceMatch.Success)
        {
            var code = fenceMatch.Groups[1].Value.Trim();
            var exp = raw.Replace(fenceMatch.Value, "").Trim();
            return (code, string.IsNullOrWhiteSpace(exp) ? null : exp);
        }

        return (raw, null);
    }

    public static string StripCodeFences(string text)
    {
        var trimmed = text.Trim();
        var fenceMatch = Regex.Match(trimmed, @"^```[a-zA-Z0-9_-]*\s*\r?\n([\s\S]*?)\r?\n?```$", RegexOptions.Singleline);
        if (fenceMatch.Success)
        {
            return fenceMatch.Groups[1].Value.Trim();
        }
        return trimmed;
    }
}
