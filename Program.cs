using MoodleAiStudio.Models;
using MoodleAiStudio.Services;

var builder = WebApplication.CreateBuilder(args);

var port = Environment.GetEnvironmentVariable("PORT") ?? "5080";
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

builder.Services.AddSingleton<MoodleSessionStore>();
builder.Services.AddSingleton<MoodleClientService>();
builder.Services.AddSingleton<CodeRunnerService>();
builder.Services.AddSingleton<GeminiService>();
builder.Services.AddSingleton<DocxExportService>();

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/health", (CodeRunnerService runner) =>
{
    var tools = runner.GetDetectedLocalTools();
    var anyLocal = tools.Values.Any(v => !string.IsNullOrWhiteSpace(v));
    return Results.Ok(new
    {
        ok = true,
        localCompiler = tools.GetValueOrDefault("c"),
        localTools = tools,
        runnerMode = anyLocal ? "local-hybrid" : "cloud-fallback"
    });
});

app.MapPost("/api/auth/login", async (
    LoginRequest req,
    MoodleClientService moodle,
    CancellationToken ct) =>
{
    if (!string.IsNullOrWhiteSpace(req.MoodleSessionCookie))
    {
        var cookieResult = await moodle.LoginWithCookieAsync(req.BaseUrl, req.MoodleSessionCookie, ct);
        return cookieResult.Ok
            ? Results.Ok(cookieResult.Data)
            : Results.BadRequest(new { error = cookieResult.Error });
    }

    if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.Password))
    {
        return Results.BadRequest(new { error = "Enter both username and password, or provide a MoodleSession cookie." });
    }

    var credResult = await moodle.LoginWithCredentialsAsync(req.BaseUrl, req.Username, req.Password, ct);
    return credResult.Ok
        ? Results.Ok(credResult.Data)
        : Results.BadRequest(new { error = credResult.Error });
});

app.MapPost("/api/auth/logout", (HttpRequest httpReq, MoodleSessionStore store) =>
{
    var sessionId = httpReq.Headers["X-Session-Id"].FirstOrDefault();
    if (!string.IsNullOrWhiteSpace(sessionId) && sessionId != "sample-preview")
    {
        store.Remove(sessionId);
    }
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/auth/keepalive", async (
    HttpRequest httpReq,
    MoodleSessionStore store,
    MoodleClientService moodle,
    CancellationToken ct) =>
{
    var sessionId = httpReq.Headers["X-Session-Id"].FirstOrDefault();
    if (sessionId == "sample-preview")
    {
        return Results.Ok(new { ok = true, displayName = "Sample Student (Preview)" });
    }
    var session = store.Get(sessionId);
    if (session is null) return Results.Unauthorized();

    var ping = await moodle.KeepAliveAsync(session, ct);
    if (!ping.Ok)
    {
        store.Remove(sessionId);
        return Results.Unauthorized();
    }
    return Results.Ok(new { ok = true, displayName = ping.DisplayName });
});

app.MapGet("/api/sample-session", () => Results.Ok(SampleCourseProvider.GetSampleSession()));

app.MapGet("/api/courses/{courseId}", async (
    string courseId,
    HttpRequest httpReq,
    MoodleSessionStore store,
    MoodleClientService moodle,
    CancellationToken ct) =>
{
    var sessionId = httpReq.Headers["X-Session-Id"].FirstOrDefault();
    if (sessionId == "sample-preview")
    {
        return Results.Ok(SampleCourseProvider.GetSampleCourse249());
    }

    var session = store.Get(sessionId);
    if (session is null)
    {
        return Results.Unauthorized();
    }

    var result = await moodle.GetCourseTasksAsync(session, courseId, ct);
    return result.Ok
        ? Results.Ok(result.Data)
        : Results.BadRequest(new { error = result.Error });
});

app.MapGet("/api/courses/{courseId}/grades", async (
    string courseId,
    HttpRequest httpReq,
    MoodleSessionStore store,
    MoodleClientService moodle,
    CancellationToken ct) =>
{
    var sessionId = httpReq.Headers["X-Session-Id"].FirstOrDefault();
    if (sessionId == "sample-preview")
    {
        return Results.Ok(new { grades = Array.Empty<TaskGradeDto>() });
    }

    var session = store.Get(sessionId);
    if (session is null)
    {
        return Results.Unauthorized();
    }

    var result = await moodle.GetCourseGradesAsync(session, courseId, ct);
    return Results.Ok(new { grades = result.Grades });
});

app.MapGet("/api/vpl/{cmid}", async (
    string cmid,
    HttpRequest httpReq,
    MoodleSessionStore store,
    MoodleClientService moodle,
    CancellationToken ct) =>
{
    var sessionId = httpReq.Headers["X-Session-Id"].FirstOrDefault();
    if (sessionId == "sample-preview")
    {
        return Results.Ok(new VplCodeResponse(cmid, false, "Sample Preview mode: code runs in the In-App Runner.", null, "main.c", null, false));
    }

    var session = store.Get(sessionId);
    if (session is null)
    {
        return Results.Unauthorized();
    }

    var details = await moodle.GetVplDetailsAsync(session, cmid, ct);
    return Results.Ok(details);
});

app.MapPost("/api/vpl/save", async (
    VplSaveRunRequest req,
    HttpRequest httpReq,
    MoodleSessionStore store,
    MoodleClientService moodle,
    CancellationToken ct) =>
{
    var sessionId = httpReq.Headers["X-Session-Id"].FirstOrDefault();
    var session = store.Get(sessionId);
    if (session is null)
    {
        return Results.BadRequest(new { error = "Sign in with a live Moodle session to save to Moodle VPL." });
    }
    if (string.IsNullOrWhiteSpace(req.Cmid))
    {
        return Results.BadRequest(new { error = "Select a VPL task first." });
    }

    var saveRes = await moodle.SaveToVplAsync(session, req.Cmid, req.Code, req.FileName, ct);
    return saveRes.Success
        ? Results.Ok(saveRes)
        : Results.BadRequest(new { error = saveRes.Message, fileName = saveRes.FileName });
});

app.MapPost("/api/run", async (
    RunCodeRequest req,
    HttpRequest httpReq,
    MoodleSessionStore store,
    MoodleClientService moodle,
    CodeRunnerService runner,
    CancellationToken ct) =>
{
    var mode = req.Mode?.Trim().ToLowerInvariant() ?? "local";
    if (mode is "vpl" or "vpl-evaluate")
    {
        var sessionId = httpReq.Headers["X-Session-Id"].FirstOrDefault();
        var session = store.Get(sessionId);
        if (session is null)
        {
            return Results.BadRequest(new { error = "Sign in with a live Moodle session to use Moodle VPL Runner mode." });
        }
        if (string.IsNullOrWhiteSpace(req.Cmid))
        {
            return Results.BadRequest(new { error = "Select a VPL task first before running on Moodle VPL." });
        }

        var action = mode == "vpl-evaluate" ? "evaluate" : "run";
        var vplRes = await moodle.RunOnVplAsync(session, req.Cmid, req.Code, req.FileName, action, req.Stdin, ct);
        return Results.Ok(vplRes);
    }

    var runRes = await runner.RunAsync(req.Code, req.Stdin, req.Language, req.FileName, ct);
    return Results.Ok(runRes);
});

app.MapGet("/api/quiz/{cmid}", async (
    string cmid,
    HttpRequest httpReq,
    MoodleSessionStore store,
    MoodleClientService moodle,
    CancellationToken ct) =>
{
    var session = store.Get(httpReq.Headers["X-Session-Id"].FirstOrDefault());
    if (session is null) return Results.Unauthorized();
    var details = await moodle.GetQuizDetailsAsync(session, cmid, startAttempt: false, ct);
    return Results.Ok(details);
});

app.MapPost("/api/quiz/{cmid}/start", async (
    string cmid,
    HttpRequest httpReq,
    MoodleSessionStore store,
    MoodleClientService moodle,
    CancellationToken ct) =>
{
    var session = store.Get(httpReq.Headers["X-Session-Id"].FirstOrDefault());
    if (session is null) return Results.Unauthorized();
    var details = await moodle.GetQuizDetailsAsync(session, cmid, startAttempt: true, ct);
    return Results.Ok(details);
});

app.MapPost("/api/gemini/quiz", async (
    GeminiQuizRequest req,
    HttpRequest httpReq,
    GeminiService gemini,
    CancellationToken ct) =>
{
    var apiKey = httpReq.Headers["X-Gemini-Key"].FirstOrDefault() ?? "";
    var result = await gemini.SolveQuizQuestionAsync(apiKey, req, ct);
    return result.Ok
        ? Results.Ok(result.Data)
        : Results.BadRequest(new { error = result.Error });
});

app.MapPost("/api/gemini/fix", async (
    GeminiFixRequest req,
    HttpRequest httpReq,
    GeminiService gemini,
    CancellationToken ct) =>
{
    var apiKey = httpReq.Headers["X-Gemini-Key"].FirstOrDefault() ?? "";
    var result = await gemini.FixOrExplainAsync(apiKey, req, ct);
    return result.Ok
        ? Results.Ok(result.Data)
        : Results.BadRequest(new { error = result.Error });
});

app.MapPost("/api/export/docx", async (
    DocxExportRequest req,
    HttpRequest httpReq,
    MoodleSessionStore store,
    MoodleClientService moodle,
    DocxExportService exporter,
    CancellationToken ct) =>
{
    if (req.Items is null || req.Items.Count == 0)
    {
        return Results.BadRequest(new { error = "Select or load at least one task to export." });
    }

    var sessionId = httpReq.Headers["X-Session-Id"].FirstOrDefault();
    var session = sessionId != "sample-preview" ? store.Get(sessionId) : null;

    var resolved = req.Items.ToArray();
    if (req.FetchMissingFromMoodle && session is not null)
    {
        using var gate = new SemaphoreSlim(4);
        var tasks = resolved.Select(async (item, idx) =>
        {
            if (item.ModType == "quiz")
            {
                if (item.QuizQuestions is { Count: > 0 } && !string.IsNullOrWhiteSpace(item.DescriptionText))
                    return;

                await gate.WaitAsync(ct);
                try
                {
                    var quiz = await moodle.GetQuizDetailsAsync(session, item.Cmid, startAttempt: false, ct);
                    var mappedQs = item.QuizQuestions is { Count: > 0 }
                        ? item.QuizQuestions
                        : quiz.Questions.Select(q => new QuizExportQuestionDto(
                            q.Number,
                            q.QuestionText,
                            q.Options.Select(o => $"{o.Label}) {o.Text}").ToList(),
                            q.UserAnswer,
                            q.CorrectAnswer,
                            null,
                            null)).ToList();

                    resolved[idx] = item with
                    {
                        DescriptionText = !string.IsNullOrWhiteSpace(item.DescriptionText) ? item.DescriptionText : quiz.IntroText,
                        GradeText = !string.IsNullOrWhiteSpace(item.GradeText) ? item.GradeText : quiz.GradeText,
                        QuizQuestions = mappedQs
                    };
                }
                catch { }
                finally { gate.Release(); }
                return;
            }

            if (!string.IsNullOrWhiteSpace(item.Code) && !string.IsNullOrWhiteSpace(item.DescriptionText))
                return;

            await gate.WaitAsync(ct);
            try
            {
                var vpl = await moodle.GetVplDetailsAsync(session, item.Cmid, ct);
                resolved[idx] = item with
                {
                    DescriptionText = !string.IsNullOrWhiteSpace(item.DescriptionText) ? item.DescriptionText : vpl.DescriptionText,
                    Code = !string.IsNullOrWhiteSpace(item.Code) ? item.Code : vpl.ExistingCode,
                    FileName = !string.IsNullOrWhiteSpace(item.FileName) ? item.FileName : vpl.FileName,
                    GradeText = !string.IsNullOrWhiteSpace(item.GradeText) ? item.GradeText : vpl.GradeText
                };
            }
            catch
            {
                // Keep partial fields if individual VPL inspection fails
            }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks);
    }

    var title = string.IsNullOrWhiteSpace(req.CourseTitle) ? "Moodle AI Studio Lab Export" : req.CourseTitle.Trim();
    var bytes = exporter.BuildCourseDocx(title, resolved);
    var safeFile = string.Concat(title.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_')).Trim('_');
    if (string.IsNullOrWhiteSpace(safeFile)) safeFile = "moodle-programs";
    return Results.File(
        bytes,
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        $"{safeFile}.docx");
});

app.Run();
