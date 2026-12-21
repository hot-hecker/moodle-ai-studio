using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MoodleAiStudio.Models;

namespace MoodleAiStudio.Services;

public sealed class MoodleClientService(MoodleSessionStore store)
{
    public const string DefaultMoodleBaseUrl = "https://grietmoodle.com/moodle";
    private readonly ConcurrentDictionary<string, string> _vplAjaxBaseCache = new(StringComparer.Ordinal);

    public static string NormalizeBaseUrl(string? raw)
    {
        var input = string.IsNullOrWhiteSpace(raw) ? DefaultMoodleBaseUrl : raw.Trim();
        if (!input.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !input.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            input = "https://" + input;
        }

        var uri = new Uri(input);
        var path = uri.AbsolutePath.TrimEnd('/');
        foreach (var marker in new[] { "/login/", "/course/", "/mod/", "/my/", "/grade/" })
        {
            var idx = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                path = path[..idx];
                break;
            }
        }
        if (path.EndsWith("/my", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^"/my".Length];
        }

        return $"{uri.Scheme}://{uri.Authority}{path}".TrimEnd('/');
    }

    public async Task<(bool Ok, string? Error, AuthSessionResponse? Data)> LoginWithCredentialsAsync(
        string? rawBaseUrl, string username, string password, CancellationToken ct)
    {
        var baseUrl = NormalizeBaseUrl(rawBaseUrl);
        var session = store.CreateSession(baseUrl, "credentials");

        try
        {
            var loginUrl = $"{baseUrl}/login/index.php";
            var loginPageResp = await session.Http.GetAsync(loginUrl, ct);
            var loginPageHtml = await loginPageResp.Content.ReadAsStringAsync(ct);

            var ssoOrMaint = MoodleHtmlParser.DetectLoginFailureReason(loginPageHtml, loginPageResp.RequestMessage?.RequestUri);
            if (!string.IsNullOrWhiteSpace(ssoOrMaint))
            {
                store.Remove(session.SessionId);
                return (false, ssoOrMaint, null);
            }

            if (MoodleHtmlParser.LooksLikeBotChallenge(loginPageHtml))
            {
                store.Remove(session.SessionId);
                return (false, "Moodle login page returned a bot verification challenge. Use the MoodleSession Cookie / Copy-as-cURL fallback.", null);
            }

            var formFields = MoodleHtmlParser.ExtractHiddenLoginInputs(loginPageHtml);
            formFields["username"] = username;
            formFields["password"] = password;
            if (!formFields.ContainsKey("logintoken"))
            {
                var token = MoodleHtmlParser.ExtractLoginToken(loginPageHtml);
                if (!string.IsNullOrEmpty(token)) formFields["logintoken"] = token;
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, loginUrl)
            {
                Content = new FormUrlEncodedContent(formFields)
            };
            req.Headers.TryAddWithoutValidation("Referer", loginUrl);
            if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var originUri))
            {
                req.Headers.TryAddWithoutValidation("Origin", originUri.GetLeftPart(UriPartial.Authority));
            }

            var postResp = await session.Http.SendAsync(req, ct);
            var postHtml = await postResp.Content.ReadAsStringAsync(ct);

            var postIssue = MoodleHtmlParser.DetectLoginFailureReason(postHtml, postResp.RequestMessage?.RequestUri);
            if (!string.IsNullOrWhiteSpace(postIssue))
            {
                store.Remove(session.SessionId);
                return (false, postIssue, null);
            }

            if (MoodleHtmlParser.LooksLikeBotChallenge(postHtml))
            {
                store.Remove(session.SessionId);
                return (false, "Moodle blocked automated login with an anti-bot challenge. Use the MoodleSession Cookie / Copy-as-cURL fallback.", null);
            }

            if (MoodleHtmlParser.LooksLikeLoginPage(postHtml))
            {
                var err = MoodleHtmlParser.ExtractLoginError(postHtml);
                store.Remove(session.SessionId);
                return (false, string.IsNullOrWhiteSpace(err) ? "Invalid username or password, or login rejected by Moodle." : err, null);
            }

            return await FinalizeAuthenticatedSessionAsync(session, ct);
        }
        catch (TaskCanceledException)
        {
            store.Remove(session.SessionId);
            return (false, "Moodle server timed out responding (slow network or server load). Retry or use Cookie login.", null);
        }
        catch (Exception ex)
        {
            store.Remove(session.SessionId);
            return (false, $"Failed to reach Moodle ({ex.Message}). You can also try the MoodleSession Cookie / Copy-as-cURL fallback.", null);
        }
    }

    public async Task<(bool Ok, string? Error, AuthSessionResponse? Data)> LoginWithCookieAsync(
        string? rawBaseUrl, string rawCookie, CancellationToken ct)
    {
        var baseUrl = NormalizeBaseUrl(rawBaseUrl);
        var cookieVal = ExtractMoodleSessionCookie(rawCookie);
        if (string.IsNullOrWhiteSpace(cookieVal))
        {
            return (false, "Please paste a valid MoodleSession cookie value.", null);
        }

        var session = store.CreateSession(baseUrl, "cookie");
        try
        {
            var uri = new Uri(baseUrl);
            var basePath = string.IsNullOrEmpty(uri.AbsolutePath) ? "/" : uri.AbsolutePath;
            session.Cookies.Add(new Cookie("MoodleSession", cookieVal, basePath, uri.Host));
            session.Cookies.Add(new Cookie("MoodleSession", cookieVal, "/", uri.Host));

            return await FinalizeAuthenticatedSessionAsync(session, ct);
        }
        catch (Exception ex)
        {
            store.Remove(session.SessionId);
            return (false, $"Failed to validate MoodleSession cookie: {ex.Message}", null);
        }
    }

    private async Task<(bool Ok, string? Error, AuthSessionResponse? Data)> FinalizeAuthenticatedSessionAsync(
        MoodleUserSession session, CancellationToken ct)
    {
        var coursesUrl = $"{session.BaseUrl}/my/courses.php";
        var resp = await session.Http.GetAsync(coursesUrl, ct);
        var html = await resp.Content.ReadAsStringAsync(ct);

        if (MoodleHtmlParser.LooksLikeBotChallenge(html))
        {
            store.Remove(session.SessionId);
            return (false, "Moodle returned a bot verification check on /my/courses.php.", null);
        }

        if (MoodleHtmlParser.LooksLikeLoginPage(html))
        {
            store.Remove(session.SessionId);
            return (false, "Session is not authenticated (redirected to login). Check your credentials or MoodleSession cookie.", null);
        }

        session.SessKey = MoodleHtmlParser.ExtractSessKey(html);
        session.DisplayName = MoodleHtmlParser.ExtractDisplayName(html) ?? "Moodle Student";

        var courses = MoodleHtmlParser.ParseCoursesFromMyCoursesHtml(html, session.BaseUrl);

        // Moodle 4 block_myoverview often populates courses via AJAX when not pre-rendered
        if (!string.IsNullOrEmpty(session.SessKey))
        {
            var ajaxCourses = await FetchCoursesViaAjaxAsync(session, ct);
            foreach (var ac in ajaxCourses)
            {
                if (!courses.Any(c => c.Id == ac.Id))
                {
                    courses.Add(ac);
                }
            }
        }

        if (courses.Count == 0)
        {
            var myResp = await session.Http.GetAsync($"{session.BaseUrl}/my/", ct);
            var myHtml = await myResp.Content.ReadAsStringAsync(ct);
            courses = MoodleHtmlParser.ParseCoursesFromMyCoursesHtml(myHtml, session.BaseUrl);
        }

        return (true, null, new AuthSessionResponse(
            session.SessionId,
            session.BaseUrl,
            session.DisplayName,
            session.AuthMode,
            courses
        ));
    }

    private static async Task<List<CourseSummary>> FetchCoursesViaAjaxAsync(MoodleUserSession session, CancellationToken ct)
    {
        var result = new List<CourseSummary>();
        try
        {
            var ajaxUrl = $"{session.BaseUrl}/lib/ajax/service.php?sesskey={Uri.EscapeDataString(session.SessKey!)}&info=core_course_get_enrolled_courses_by_timeline_classification";
            var payload = """[{"index":0,"methodname":"core_course_get_enrolled_courses_by_timeline_classification","args":{"offset":0,"limit":50,"classification":"all","sort":"fullname","customfieldname":"","customfieldvalue":""}}]""";
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            var resp = await session.Http.PostAsync(ajaxUrl, content, ct);
            if (!resp.IsSuccessStatusCode) return result;

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                return result;

            var first = doc.RootElement[0];
            if (!first.TryGetProperty("data", out var data) || !data.TryGetProperty("courses", out var coursesArr))
                return result;

            foreach (var c in coursesArr.EnumerateArray())
            {
                var id = c.TryGetProperty("id", out var idEl) ? idEl.ToString() : "";
                var name = c.TryGetProperty("fullname", out var fnEl) ? fnEl.GetString() ?? $"Course {id}" : $"Course {id}";
                var cat = c.TryGetProperty("coursecategory", out var catEl) ? catEl.GetString() ?? "" : "";
                if (!string.IsNullOrWhiteSpace(id))
                {
                    result.Add(new CourseSummary(id, name, cat, $"{session.BaseUrl}/course/view.php?id={id}"));
                }
            }
        }
        catch
        {
            // Ignore AJAX fallback failures; HTML courses still apply.
        }

        return result;
    }

    public async Task<(bool Ok, string? Error, CourseDetailResponse? Data)> GetCourseTasksAsync(
        MoodleUserSession session, string courseId, CancellationToken ct)
    {
        try
        {
            var url = $"{session.BaseUrl}/course/view.php?id={Uri.EscapeDataString(courseId)}";
            var resp = await session.Http.GetAsync(url, ct);
            var html = await resp.Content.ReadAsStringAsync(ct);

            if (MoodleHtmlParser.LooksLikeBotChallenge(html))
            {
                return (false, "Moodle returned an anti-bot verification page for this course. Try refreshing your MoodleSession cookie.", null);
            }

            if (MoodleHtmlParser.LooksLikeLoginPage(html))
            {
                return (false, "Moodle session expired. Please sign in again.", null);
            }

            session.SessKey = MoodleHtmlParser.ExtractSessKey(html) ?? session.SessKey;
            var detail = MoodleHtmlParser.ParseCourseDetail(html, courseId, session.BaseUrl);
            return (true, null, detail);
        }
        catch (Exception ex)
        {
            return (false, $"Failed to fetch course {courseId}: {ex.Message}", null);
        }
    }

    public async Task<VplCodeResponse> GetVplDetailsAsync(
        MoodleUserSession session, string cmid, CancellationToken ct)
    {
        try
        {
            var editUrl = $"{session.BaseUrl}/mod/vpl/forms/edit.php?id={Uri.EscapeDataString(cmid)}";
            var subUrl = $"{session.BaseUrl}/mod/vpl/forms/submissionview.php?id={Uri.EscapeDataString(cmid)}";

            var editTask = session.Http.GetAsync(editUrl, ct);
            var subTask = session.Http.GetAsync(subUrl, ct);
            await Task.WhenAll(editTask, subTask);

            var resp = await editTask;
            var html = await resp.Content.ReadAsStringAsync(ct);

            if (MoodleHtmlParser.LooksLikeLoginPage(html))
            {
                return new VplCodeResponse(cmid, false, "Moodle session expired.", null, null, null, false);
            }

            session.SessKey = MoodleHtmlParser.ExtractSessKey(html) ?? session.SessKey;

            var subResp = await subTask;
            var subHtml = subResp.IsSuccessStatusCode ? await subResp.Content.ReadAsStringAsync(ct) : "";
            var subInfo = MoodleHtmlParser.ParseSubmissionView(subHtml);
            var editExpectedFile = MoodleHtmlParser.ExtractExpectedVplFileNameFromEdit(html);
            var descriptionText = MoodleHtmlParser.ExtractVplDescriptionFromHtml(html);

            if (string.IsNullOrWhiteSpace(descriptionText))
            {
                try
                {
                    var viewUrl = $"{session.BaseUrl}/mod/vpl/view.php?id={Uri.EscapeDataString(cmid)}";
                    var viewResp = await session.Http.GetAsync(viewUrl, ct);
                    if (viewResp.IsSuccessStatusCode)
                    {
                        var viewHtml = await viewResp.Content.ReadAsStringAsync(ct);
                        descriptionText = MoodleHtmlParser.ExtractVplDescriptionFromHtml(viewHtml);
                    }
                }
                catch
                {
                    // Ignore optional description fallback failure
                }
            }

            string? loadedFileName = null;
            string? loadedContents = null;

            // Try VPL JSON load action
            if (!string.IsNullOrEmpty(session.SessKey))
            {
                var loadUrl = $"{session.BaseUrl}/mod/vpl/forms/edit.json.php?id={Uri.EscapeDataString(cmid)}&action=load";
                using var req = new HttpRequestMessage(HttpMethod.Post, loadUrl);
                req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                var loadResp = await session.Http.SendAsync(req, ct);
                if (loadResp.IsSuccessStatusCode)
                {
                    var loadJson = await loadResp.Content.ReadAsStringAsync(ct);
                    if (loadJson.TrimStart().StartsWith('{'))
                    {
                        using var doc = JsonDocument.Parse(loadJson);
                        var root = doc.RootElement;
                        if (root.TryGetProperty("success", out var okEl) && okEl.GetBoolean() &&
                            root.TryGetProperty("response", out var resEl) &&
                            resEl.TryGetProperty("files", out var filesEl) &&
                            filesEl.ValueKind == JsonValueKind.Array && filesEl.GetArrayLength() > 0)
                        {
                            var file0 = filesEl[0];
                            loadedFileName = file0.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                            loadedContents = file0.TryGetProperty("contents", out var cEl) ? cEl.GetString() : null;
                        }
                    }
                }
            }

            var effectiveFileName = loadedFileName
                ?? subInfo.FileName
                ?? editExpectedFile
                ?? "main.c";

            var effectiveCode = !string.IsNullOrWhiteSpace(loadedContents)
                ? loadedContents
                : subInfo.Code;

            var isEditable = html.Contains("vpl_ide", StringComparison.OrdinalIgnoreCase);
            var moodleNotice = ExtractMoodleNotice(html);
            var rawInspect = $"[GET {editUrl}] HTTP {(int)resp.StatusCode} · finalUrl={resp.RequestMessage?.RequestUri}\nEditable(vpl_ide)={isEditable} · SessKey={!string.IsNullOrEmpty(session.SessKey)} · ExpectedFile={effectiveFileName}\n{(string.IsNullOrWhiteSpace(moodleNotice) ? "" : $"Moodle Notice: {moodleNotice}\n")}";

            string statusMsg;
            if (!string.IsNullOrWhiteSpace(loadedContents))
            {
                statusMsg = $"Loaded saved file ({effectiveFileName}) from Moodle VPL.";
            }
            else if (!string.IsNullOrWhiteSpace(subInfo.Code))
            {
                statusMsg = $"Loaded submitted file ({effectiveFileName}) from VPL Submission View.";
            }
            else if (isEditable)
            {
                statusMsg = $"VPL editor ready (file: {effectiveFileName}).";
            }
            else if (!string.IsNullOrWhiteSpace(moodleNotice))
            {
                statusMsg = $"Moodle VPL locked/unavailable: {moodleNotice}";
            }
            else
            {
                statusMsg = "VPL edit view may be locked (past due date or unavailable). Use the In-App Runner.";
            }

            return new VplCodeResponse(
                cmid,
                isEditable,
                statusMsg,
                effectiveCode,
                effectiveFileName,
                subInfo.GradeText,
                subInfo.IsDone,
                descriptionText,
                rawInspect);
        }
        catch (Exception ex)
        {
            return new VplCodeResponse(cmid, false, $"Could not inspect VPL activity: {ex.Message}", null, "main.c", null, false);
        }
    }

    public async Task<VplSaveResponse> SaveToVplAsync(
        MoodleUserSession session, string cmid, string code, string? fileName, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(session.SessKey))
        {
            await GetVplDetailsAsync(session, cmid, ct);
        }

        var targetName = string.IsNullOrWhiteSpace(fileName) ? "main.c" : Path.GetFileName(fileName.Trim());
        var first = await SendVplSaveAsync(session, cmid, code, targetName, ct);
        if (first.Success)
        {
            return first;
        }

        var expectedName = MoodleHtmlParser.ExtractExpectedFileNameFromError(first.Message);
        if (!string.IsNullOrWhiteSpace(expectedName) &&
            !expectedName.Equals(targetName, StringComparison.Ordinal))
        {
            var retry = await SendVplSaveAsync(session, cmid, code, expectedName, ct);
            if (retry.Success)
            {
                return new VplSaveResponse(true, expectedName, $"Saved to Moodle VPL as '{expectedName}' (auto-matched expected filename).");
            }
            return retry;
        }

        return first;
    }

    private async Task<VplSaveResponse> SendVplSaveAsync(
        MoodleUserSession session, string cmid, string code, string fileName, CancellationToken ct)
    {
        var saveUrl = $"{session.BaseUrl}/mod/vpl/forms/edit.json.php?id={Uri.EscapeDataString(cmid)}&action=save";
        var savePayload = JsonSerializer.Serialize(new
        {
            files = new[]
            {
                new { name = fileName, contents = code, encoding = 0 }
            }
        });

        using var saveReq = new HttpRequestMessage(HttpMethod.Post, saveUrl)
        {
            Content = new StringContent(savePayload, Encoding.UTF8, "application/json")
        };
        var saveResp = await session.Http.SendAsync(saveReq, ct);
        var saveText = await saveResp.Content.ReadAsStringAsync(ct);
        var rawLog = $"[POST {saveUrl}]\nPayloadFile: {fileName}\nHTTP {(int)saveResp.StatusCode}: {saveText}";

        if (!saveResp.IsSuccessStatusCode || !saveText.TrimStart().StartsWith('{'))
        {
            return new VplSaveResponse(false, fileName,
                $"Moodle VPL rejected save (HTTP {(int)saveResp.StatusCode} — activity may be locked/past due or session expired).",
                rawLog);
        }

        using var saveDoc = JsonDocument.Parse(saveText);
        if (saveDoc.RootElement.TryGetProperty("success", out var sOk) && sOk.GetBoolean())
        {
            return new VplSaveResponse(true, fileName, $"Saved to Moodle VPL as '{fileName}'.", rawLog);
        }

        var rawErr = saveDoc.RootElement.TryGetProperty("error", out var eEl) ? eEl.GetString() ?? saveText : saveText;
        var decodedErr = WebUtility.HtmlDecode(rawErr);
        return new VplSaveResponse(false, fileName, decodedErr, rawLog);
    }

    private static string? ExtractMoodleNotice(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var mAlert = Regex.Match(html, """<div[^>]*class=["'][^"']*alert[^"']*["'][^>]*>([\s\S]*?)</div>""", RegexOptions.IgnoreCase);
        if (mAlert.Success)
        {
            var txt = MoodleHtmlParser.CleanInlineText(MoodleHtmlParser.StripTags(mAlert.Groups[1].Value));
            if (!string.IsNullOrWhiteSpace(txt)) return txt.Length > 260 ? txt[..260] + "..." : txt;
        }
        var mMain = Regex.Match(html, """<div[^>]*role=["']main["'][^>]*>([\s\S]{1,1200})""", RegexOptions.IgnoreCase);
        if (mMain.Success)
        {
            var txt = MoodleHtmlParser.CleanInlineText(MoodleHtmlParser.StripTags(mMain.Groups[1].Value));
            if (!string.IsNullOrWhiteSpace(txt)) return txt.Length > 260 ? txt[..260] + "..." : txt;
        }
        return null;
    }

    private async Task<string> ResolveVplJsonBaseAsync(
        MoodleUserSession session, string cmid, CancellationToken ct)
    {
        var cacheKey = $"{session.SessionId}:{cmid}";
        if (_vplAjaxBaseCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        try
        {
            var editUrl = $"{session.BaseUrl}/mod/vpl/forms/edit.php?id={Uri.EscapeDataString(cmid)}";
            var resp = await session.Http.GetAsync(editUrl, ct);
            if (resp.IsSuccessStatusCode)
            {
                var html = await resp.Content.ReadAsStringAsync(ct);
                session.SessKey = MoodleHtmlParser.ExtractSessKey(html) ?? session.SessKey;
                var m = Regex.Match(html, """["']ajaxurl["']\s*:\s*["']([^"']+)["']""", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    var rawAjax = WebUtility.HtmlDecode(m.Groups[1].Value).Replace(@"\/", "/");
                    if (Uri.TryCreate(new Uri($"{session.BaseUrl}/mod/vpl/forms/"), rawAjax, out var resolved))
                    {
                        var url = resolved.ToString();
                        _vplAjaxBaseCache[cacheKey] = url;
                        return url;
                    }
                }
            }
        }
        catch
        {
            // Fall back to standard endpoint below
        }

        return $"{session.BaseUrl}/mod/vpl/forms/edit.json.php?id={Uri.EscapeDataString(cmid)}&action=";
    }

    public async Task<RunCodeResponse> RunOnVplAsync(
        MoodleUserSession session, string cmid, string code, string? fileName, string action, string? stdin, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var rawTrace = new StringBuilder();

        try
        {
            var saveRes = await SaveToVplAsync(session, cmid, code, fileName, ct);
            if (!string.IsNullOrWhiteSpace(saveRes.RawResponse))
            {
                rawTrace.AppendLine(saveRes.RawResponse).AppendLine();
            }
            if (!saveRes.Success)
            {
                sw.Stop();
                return new RunCodeResponse(false, "vpl-save", "Moodle VPL", 1, "", saveRes.Message, saveRes.Message,
                    sw.ElapsedMilliseconds, RawResponse: rawTrace.ToString());
            }

            var isEvaluate = action.Equals("evaluate", StringComparison.OrdinalIgnoreCase);
            var vplAction = isEvaluate ? "evaluate" : "run";
            var ajaxBase = await ResolveVplJsonBaseAsync(session, cmid, ct);
            var editReferer = $"{session.BaseUrl}/mod/vpl/forms/edit.php?id={Uri.EscapeDataString(cmid)}";
            var runUrl = $"{ajaxBase}{vplAction}";
            var actionPayload = isEvaluate ? "{}" : """{"terminal":1}""";
            using var runReq = new HttpRequestMessage(HttpMethod.Post, runUrl)
            {
                Content = new StringContent(actionPayload, Encoding.UTF8, "application/json")
            };
            runReq.Headers.TryAddWithoutValidation("Referer", editReferer);
            rawTrace.AppendLine($"[Endpoint] {runUrl}");
            var runResp = await session.Http.SendAsync(runReq, ct);
            var runText = await runResp.Content.ReadAsStringAsync(ct);
            rawTrace.AppendLine($"[POST action={vplAction}]").AppendLine(runText);

            if (!runText.TrimStart().StartsWith('{'))
            {
                sw.Stop();
                return new RunCodeResponse(false, "vpl-" + vplAction, "Moodle VPL", 1, "",
                    "Unexpected response from Moodle VPL.", "Unexpected response from Moodle VPL. Use Verbose to inspect.",
                    sw.ElapsedMilliseconds, RawResponse: rawTrace.ToString());
            }

            using var runDoc = JsonDocument.Parse(runText);
            var root = runDoc.RootElement;
            if (!root.TryGetProperty("success", out var rOk) || !rOk.GetBoolean())
            {
                var err = root.TryGetProperty("error", out var rErr) ? rErr.GetString() ?? runText : runText;
                err = WebUtility.HtmlDecode(err);
                sw.Stop();
                return new RunCodeResponse(false, "vpl-" + vplAction, "Moodle VPL", 1, "", err, err,
                    sw.ElapsedMilliseconds, RawResponse: rawTrace.ToString());
            }

            root.TryGetProperty("response", out var respObj);
            var monitorUrl = BuildWsUrl(session.BaseUrl, respObj, "monitorURL", "monitorPath");
            var execUrl = BuildWsUrl(session.BaseUrl, respObj, "executionURL", "executionPath");
            var retrievePayload = BuildRetrievePayload(respObj);

            // Step 1: Listen on VPL monitor WebSocket so jail triggers & completes execution/grading
            bool monitorSawExecute = false;
            if (!string.IsNullOrEmpty(monitorUrl))
            {
                rawTrace.AppendLine().AppendLine($"[WS monitorURL] {monitorUrl}");
                var (monitorLog, sawExecute) = await ListenVplMonitorAsync(monitorUrl, session.BaseUrl, !isEvaluate, ct);
                monitorSawExecute = sawExecute;
                if (!string.IsNullOrWhiteSpace(monitorLog))
                {
                    rawTrace.AppendLine(monitorLog);
                }
            }

            // Step 2: For interactive VPL Run (not Evaluate), connect to executionURL to capture program output
            string terminalOut = "";
            if (!isEvaluate && !string.IsNullOrEmpty(execUrl))
            {
                rawTrace.AppendLine().AppendLine($"[WS executionURL] {execUrl}");
                terminalOut = await RunVplExecutionWsAsync(execUrl, session.BaseUrl, stdin, ct);
                if (!string.IsNullOrWhiteSpace(terminalOut))
                {
                    rawTrace.AppendLine(terminalOut);
                    terminalOut = StripAnsiCodes(terminalOut).Trim();
                }
            }

            // Step 3: Retrieve compilation / evaluation / grade from Moodle VPL
            string compilation = "", evaluation = "", execution = "", gradeRaw = "";
            int maxPolls = isEvaluate ? 14 : 4;
            for (int poll = 0; poll < maxPolls; poll++)
            {
                if (poll > 0) await Task.Delay(isEvaluate ? 1000 : 600, ct);
                var retUrl = $"{ajaxBase}retrieve";
                using var retReq = new HttpRequestMessage(HttpMethod.Post, retUrl)
                {
                    Content = new StringContent(retrievePayload, Encoding.UTF8, "application/json")
                };
                retReq.Headers.TryAddWithoutValidation("Referer", editReferer);
                var retResp = await session.Http.SendAsync(retReq, ct);
                var retText = await retResp.Content.ReadAsStringAsync(ct);
                rawTrace.AppendLine().AppendLine($"[POST action=retrieve #{poll + 1}]").AppendLine(retText);

                if (retText.TrimStart().StartsWith('{'))
                {
                    using var retDoc = JsonDocument.Parse(retText);
                    if (retDoc.RootElement.TryGetProperty("success", out var retOk) && retOk.GetBoolean() &&
                        retDoc.RootElement.TryGetProperty("response", out var retObj) &&
                        retObj.ValueKind == JsonValueKind.Object)
                    {
                        var comp = GetJsonString(retObj, "compilation");
                        var eval = GetJsonString(retObj, "evaluation");
                        var exec = GetJsonString(retObj, "execution");
                        var grade = GetJsonString(retObj, "grade");

                        if (!string.IsNullOrWhiteSpace(comp)) compilation = comp;
                        if (!string.IsNullOrWhiteSpace(eval)) evaluation = eval;
                        if (!string.IsNullOrWhiteSpace(exec)) execution = exec;
                        if (!string.IsNullOrWhiteSpace(grade)) gradeRaw = grade;

                        // During Evaluate, do not break early solely because compilation contains a cached/partial message;
                        // wait until evaluation or grade arrives (unless real compiler errors halted compilation).
                        bool hasRealCompilerError = !string.IsNullOrWhiteSpace(compilation) &&
                            (compilation.Contains("error:", StringComparison.OrdinalIgnoreCase) ||
                             compilation.Contains("fatal error", StringComparison.OrdinalIgnoreCase));
                        bool hasEvalResult = !string.IsNullOrWhiteSpace(gradeRaw) ||
                                             !string.IsNullOrWhiteSpace(evaluation) ||
                                             (hasRealCompilerError && poll >= 1);
                        bool hasRunResult = !isEvaluate && (monitorSawExecute || !string.IsNullOrWhiteSpace(terminalOut) || !string.IsNullOrWhiteSpace(execution) || !string.IsNullOrWhiteSpace(compilation));

                        if (hasEvalResult || hasRunResult)
                        {
                            break;
                        }
                    }
                }
            }

            // Step 4: For Evaluate, always inspect submissionview.php if score or assessment report is still missing
            MoodleHtmlParser.VplSubmissionViewInfo? subInfo = null;
            var (score, maxScore, gradeText) = MoodleHtmlParser.ParseScoreFraction(
                !string.IsNullOrWhiteSpace(gradeRaw) ? gradeRaw : $"{evaluation}\n{execution}");

            if (isEvaluate && (score is null || string.IsNullOrWhiteSpace(evaluation)))
            {
                for (int svPoll = 0; svPoll < 4; svPoll++)
                {
                    if (svPoll > 0) await Task.Delay(1100, ct);
                    var subUrl = $"{session.BaseUrl}/mod/vpl/forms/submissionview.php?id={Uri.EscapeDataString(cmid)}";
                    var subResp = await session.Http.GetAsync(subUrl, ct);
                    if (!subResp.IsSuccessStatusCode) continue;

                    var subHtml = await subResp.Content.ReadAsStringAsync(ct);
                    subInfo = MoodleHtmlParser.ParseSubmissionView(subHtml);
                    if (score is null && subInfo.Score.HasValue)
                    {
                        score = subInfo.Score;
                        maxScore = subInfo.MaxScore;
                        gradeText = subInfo.GradeText;
                    }
                    if (string.IsNullOrWhiteSpace(evaluation) && !string.IsNullOrWhiteSpace(subInfo.AssessmentReport))
                    {
                        evaluation = subInfo.AssessmentReport;
                    }
                    if (score.HasValue && !string.IsNullOrWhiteSpace(evaluation))
                    {
                        break;
                    }
                }
            }

            sw.Stop();
            var rawFull = rawTrace.ToString();
            var cleanComp = CleanVplSection(compilation);
            var cleanEval = CleanVplSection(evaluation);
            var cleanExec = CleanVplSection(execution);

            if (string.IsNullOrWhiteSpace(cleanEval) && !string.IsNullOrWhiteSpace(cleanExec) &&
                (cleanExec.Contains("--- Expected output", StringComparison.OrdinalIgnoreCase) ||
                 cleanExec.Contains("Failed tests", StringComparison.OrdinalIgnoreCase) ||
                 cleanExec.Contains("Incorrect program output", StringComparison.OrdinalIgnoreCase)))
            {
                cleanEval = cleanExec;
                cleanExec = "";
            }

            if (isEvaluate)
            {
                bool hasCompileError = !string.IsNullOrWhiteSpace(cleanComp) &&
                    (cleanComp.Contains("error:", StringComparison.OrdinalIgnoreCase) ||
                     cleanComp.Contains("fatal error", StringComparison.OrdinalIgnoreCase) ||
                     cleanComp.Contains("undefined reference", StringComparison.OrdinalIgnoreCase) ||
                     cleanComp.Contains("SyntaxError", StringComparison.OrdinalIgnoreCase) ||
                     cleanComp.Contains("compilation terminated", StringComparison.OrdinalIgnoreCase) ||
                     (score is null && cleanComp.Contains("error", StringComparison.OrdinalIgnoreCase)));

                bool hasFailedTestsText =
                    cleanEval.Contains("Failed tests", StringComparison.OrdinalIgnoreCase) ||
                    cleanEval.Contains("Incorrect program output", StringComparison.OrdinalIgnoreCase) ||
                    cleanEval.Contains("0 tests passed", StringComparison.OrdinalIgnoreCase);

                bool passedFull = !hasCompileError &&
                    !hasFailedTestsText &&
                    score.HasValue && maxScore.HasValue && maxScore.Value > 0 &&
                    score.Value >= maxScore.Value - 0.001;

                var reportParts = new List<string>();
                if (!string.IsNullOrWhiteSpace(gradeText))
                    reportParts.Add($"Points: {gradeText}");
                else if (!string.IsNullOrWhiteSpace(gradeRaw))
                    reportParts.Add(CleanVplSection(gradeRaw));
                if (!string.IsNullOrWhiteSpace(cleanComp))
                    reportParts.Add($"Compilation:\n{cleanComp}");
                if (!string.IsNullOrWhiteSpace(cleanEval))
                    reportParts.Add(cleanEval);
                if (!string.IsNullOrWhiteSpace(cleanExec))
                    reportParts.Add($"Execution:\n{cleanExec}");

                var reportBody = string.Join("\n\n", reportParts.Where(p => !string.IsNullOrWhiteSpace(p)));
                if (string.IsNullOrWhiteSpace(reportBody))
                {
                    reportBody = $"Saved as '{saveRes.FileName}' and triggered Moodle VPL Evaluate, but no evaluation report was returned yet. Open Verbose below to inspect raw Moodle response, or click Load Saved VPL to check Submission View.";
                }

                if (passedFull)
                {
                    return new RunCodeResponse(true, "vpl-evaluate", "Moodle VPL Evaluate", 0,
                        reportBody, "", "", sw.ElapsedMilliseconds, score, maxScore, gradeText, rawFull);
                }

                var stage = hasCompileError ? "vpl-compile" : "vpl-evaluate";
                return new RunCodeResponse(false, stage, "Moodle VPL Evaluate", 1,
                    "", reportBody, reportBody, sw.ElapsedMilliseconds, score, maxScore, gradeText, rawFull);
            }

            // VPL Run response (clean, verbose separated)
            var compileErrRun = CleanVplSection(compilation);
            if (!string.IsNullOrWhiteSpace(compileErrRun) &&
                compileErrRun.Contains("error", StringComparison.OrdinalIgnoreCase))
            {
                if (compileErrRun.Contains("executable", StringComparison.OrdinalIgnoreCase))
                {
                    compileErrRun += "\n\nTip: Click '✅ Evaluate in Moodle (Get Points)' (instead of '▶ Run in Moodle') if this activity uses Moodle automated test cases.";
                }
                return new RunCodeResponse(false, "vpl-compile", "Moodle VPL Run", 1,
                    "", compileErrRun, compileErrRun, sw.ElapsedMilliseconds, null, null, null, rawFull);
            }

            var outParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(terminalOut)) outParts.Add(terminalOut);
            if (!string.IsNullOrWhiteSpace(cleanExec)) outParts.Add(cleanExec);
            if (!string.IsNullOrWhiteSpace(cleanComp)) outParts.Add($"Compiler notes:\n{cleanComp}");

            var runOut = outParts.Count > 0
                ? string.Join("\n\n", outParts)
                : $"Saved '{saveRes.FileName}' & executed on Moodle VPL. (Click Verbose below to inspect raw server response, or click Evaluate in Moodle to run test cases & get your points /10.)";

            return new RunCodeResponse(true, "vpl-run", "Moodle VPL Run", 0,
                runOut, "", "", sw.ElapsedMilliseconds, score, maxScore, gradeText, rawFull);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new RunCodeResponse(false, "vpl", "Moodle VPL", 1, "", ex.Message, ex.Message,
                sw.ElapsedMilliseconds, RawResponse: rawTrace.ToString());
        }
    }

    private static string BuildRetrievePayload(JsonElement respObj)
    {
        if (respObj.ValueKind == JsonValueKind.Object && respObj.TryGetProperty("processid", out var pidEl))
        {
            if (pidEl.ValueKind == JsonValueKind.Number && pidEl.TryGetInt64(out var num))
                return $"{{\"processid\":{num}}}";
            if (pidEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(pidEl.GetString()))
                return JsonSerializer.Serialize(new { processid = pidEl.GetString() });
        }
        return "{}";
    }

    private static string? BuildWsUrl(string baseUrl, JsonElement respObj, params string[] keys)
    {
        if (respObj.ValueKind != JsonValueKind.Object) return null;
        foreach (var k in keys)
        {
            if (respObj.TryGetProperty(k, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                var raw = prop.GetString()?.Trim();
                if (string.IsNullOrEmpty(raw)) continue;
                if (raw.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) ||
                    raw.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
                {
                    return raw;
                }
                if (Uri.TryCreate(new Uri(baseUrl + "/"), raw, out var resolved))
                {
                    var b = new UriBuilder(resolved);
                    b.Scheme = resolved.Scheme == "https" ? "wss" : "ws";
                    return b.Uri.ToString();
                }
            }
        }
        return null;
    }

    private static async Task<(string Log, bool SawExecute)> ListenVplMonitorAsync(
        string wsUrl, string baseUrl, bool stopOnExecute, CancellationToken ct)
    {
        var log = new StringBuilder();
        bool sawExecute = false;
        try
        {
            using var ws = new ClientWebSocket();
            if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri))
            {
                ws.Options.SetRequestHeader("Origin", baseUri.GetLeftPart(UriPartial.Authority));
            }
            ws.Options.SetRequestHeader("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(25));

            await ws.ConnectAsync(new Uri(wsUrl), cts.Token);
            var buf = new byte[4096];
            while (ws.State == WebSocketState.Open && !cts.IsCancellationRequested)
            {
                var res = await ws.ReceiveAsync(buf, cts.Token);
                if (res.MessageType == WebSocketMessageType.Close) break;
                var msg = Encoding.UTF8.GetString(buf, 0, res.Count);
                log.AppendLine(msg);

                var trimmed = msg.TrimStart();
                if (trimmed.StartsWith("execute", StringComparison.OrdinalIgnoreCase))
                {
                    sawExecute = true;
                    if (stopOnExecute) break;
                }
                if (trimmed.StartsWith("retrieve", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("close:", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Equals("close", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            log.AppendLine($"monitor note: {ex.GetType().Name}: {ex.Message}");
        }
        return (log.ToString(), sawExecute);
    }

    private static async Task<string> RunVplExecutionWsAsync(
        string wsUrl, string baseUrl, string? stdin, CancellationToken ct)
    {
        var sb = new StringBuilder();
        try
        {
            using var ws = new ClientWebSocket();
            if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri))
            {
                ws.Options.SetRequestHeader("Origin", baseUri.GetLeftPart(UriPartial.Authority));
            }
            ws.Options.SetRequestHeader("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));

            await ws.ConnectAsync(new Uri(wsUrl), cts.Token);
            if (!string.IsNullOrEmpty(stdin))
            {
                var inputPayload = stdin.EndsWith('\n') ? stdin : stdin + "\n";
                var bytes = Encoding.UTF8.GetBytes(inputPayload);
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, cts.Token);
            }

            var buf = new byte[4096];
            while (ws.State == WebSocketState.Open && !cts.IsCancellationRequested)
            {
                using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                readTimeout.CancelAfter(TimeSpan.FromMilliseconds(2200));
                var res = await ws.ReceiveAsync(buf, readTimeout.Token);
                if (res.MessageType == WebSocketMessageType.Close) break;
                sb.Append(Encoding.UTF8.GetString(buf, 0, res.Count));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException)
        {
            // Expected timeout once program finishes writing output
        }
        catch (Exception ex)
        {
            sb.AppendLine($"[execution ws: {ex.Message}]");
        }
        return sb.ToString();
    }

    private static string GetJsonString(JsonElement obj, string propName)
    {
        if (obj.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.String)
            return el.GetString() ?? "";
        return "";
    }

    private static string CleanVplSection(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        if (raw.Contains('<') && raw.Contains('>'))
            return MoodleHtmlParser.ConvertHtmlToReadableText(raw);
        return WebUtility.HtmlDecode(raw).Trim();
    }

    private static string StripAnsiCodes(string text) =>
        Regex.Replace(text, @"\x1B\[[0-9;?]*[ -/]*[@-~]", "");

    public async Task<(bool Ok, string? Error, List<TaskGradeDto> Grades)> GetCourseGradesAsync(
        MoodleUserSession session, string courseId, CancellationToken ct)
    {
        try
        {
            string[] urls =
            [
                $"{session.BaseUrl}/grade/report/user/index.php?id={Uri.EscapeDataString(courseId)}",
                $"{session.BaseUrl}/grade/report/index.php?id={Uri.EscapeDataString(courseId)}"
            ];

            foreach (var url in urls)
            {
                var resp = await session.Http.GetAsync(url, ct);
                if (!resp.IsSuccessStatusCode) continue;
                var html = await resp.Content.ReadAsStringAsync(ct);
                if (MoodleHtmlParser.LooksLikeLoginPage(html))
                {
                    return (false, "Moodle session expired.", []);
                }

                var grades = MoodleHtmlParser.ParseGradesFromUserReport(html);
                if (grades.Count > 0)
                {
                    return (true, null, grades);
                }
            }

            return (true, null, []);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, []);
        }
    }

    public async Task<(bool Ok, string? Error, string? DisplayName)> KeepAliveAsync(
        MoodleUserSession session, CancellationToken ct)
    {
        try
        {
            var pingUrl = $"{session.BaseUrl}/my/";
            var resp = await session.Http.GetAsync(pingUrl, ct);
            var html = await resp.Content.ReadAsStringAsync(ct);
            if (MoodleHtmlParser.LooksLikeLoginPage(html))
            {
                return (false, "Moodle session expired.", null);
            }
            session.SessKey = MoodleHtmlParser.ExtractSessKey(html) ?? session.SessKey;
            session.DisplayName = MoodleHtmlParser.ExtractDisplayName(html) ?? session.DisplayName;
            return (true, null, session.DisplayName);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    public async Task<QuizDetailsResponse> GetQuizDetailsAsync(
        MoodleUserSession session, string cmid, bool startAttempt, CancellationToken ct)
    {
        var rawLog = new StringBuilder();
        var viewUrl = $"{session.BaseUrl}/mod/quiz/view.php?id={Uri.EscapeDataString(cmid)}";
        try
        {
            var viewResp = await session.Http.GetAsync(viewUrl, ct);
            var viewHtml = await viewResp.Content.ReadAsStringAsync(ct);
            rawLog.AppendLine($"GET {viewUrl} -> {(int)viewResp.StatusCode}");

            if (MoodleHtmlParser.LooksLikeLoginPage(viewHtml))
            {
                return new QuizDetailsResponse(cmid, $"Quiz {cmid}", null, "error", null, false, null,
                    "Moodle session expired. Please sign in again.", [], rawLog.ToString());
            }

            session.SessKey = MoodleHtmlParser.ExtractSessKey(viewHtml) ?? session.SessKey;
            var (reviewUrl, attemptUrl, startActionUrl, startHidden, introText, gradeText) =
                MoodleHtmlParser.ParseQuizViewHtml(viewHtml, session.BaseUrl);

            string? targetUrl = attemptUrl ?? reviewUrl;
            string attemptMode = attemptUrl is not null ? "attempt" : (reviewUrl is not null ? "review" : "not_started");
            string? firstPageHtml = null;

            if (startAttempt && startActionUrl is not null)
            {
                var formFields = new Dictionary<string, string>(startHidden)
                {
                    ["cmid"] = cmid
                };
                if (!formFields.ContainsKey("sesskey") && !string.IsNullOrEmpty(session.SessKey))
                {
                    formFields["sesskey"] = session.SessKey;
                }

                using var postContent = new FormUrlEncodedContent(formFields);
                var startResp = await session.Http.PostAsync(startActionUrl, postContent, ct);
                firstPageHtml = await startResp.Content.ReadAsStringAsync(ct);
                targetUrl = startResp.RequestMessage?.RequestUri?.ToString() ?? startActionUrl;
                attemptMode = "attempt";
                rawLog.AppendLine($"POST {startActionUrl} -> {(int)startResp.StatusCode} ({targetUrl})");
            }

            var questions = new List<QuizQuestionDto>();
            string? attemptId = null;
            if (!string.IsNullOrWhiteSpace(targetUrl))
            {
                var attMatch = Regex.Match(targetUrl, @"[?&]attempt=(\d+)", RegexOptions.IgnoreCase);
                if (attMatch.Success) attemptId = attMatch.Groups[1].Value;

                if (firstPageHtml is null)
                {
                    var pageResp = await session.Http.GetAsync(targetUrl, ct);
                    firstPageHtml = await pageResp.Content.ReadAsStringAsync(ct);
                    rawLog.AppendLine($"GET {targetUrl} -> {(int)pageResp.StatusCode}");
                }

                questions.AddRange(MoodleHtmlParser.ParseQuizQuestionsFromHtml(firstPageHtml));
                var extraPages = MoodleHtmlParser.ExtractQuizPageUrls(firstPageHtml, targetUrl).Take(20);
                foreach (var pageUrl in extraPages)
                {
                    var pResp = await session.Http.GetAsync(pageUrl, ct);
                    if (!pResp.IsSuccessStatusCode) continue;
                    var pHtml = await pResp.Content.ReadAsStringAsync(ct);
                    rawLog.AppendLine($"GET {pageUrl} -> {(int)pResp.StatusCode}");
                    var pageQs = MoodleHtmlParser.ParseQuizQuestionsFromHtml(pHtml);
                    foreach (var q in pageQs)
                    {
                        if (!questions.Any(existing => existing.Slot == q.Slot))
                            questions.Add(q);
                    }
                }
            }

            var statusMsg = questions.Count > 0
                ? $"Loaded {questions.Count} question(s) ({attemptMode})."
                : (startActionUrl is not null
                    ? "Quiz has not been started yet. Click 'Start / Load Attempt' to open questions."
                    : "No questions visible on this quiz page yet (may be closed or restricted).");

            return new QuizDetailsResponse(
                cmid,
                $"Quiz {cmid}",
                introText,
                attemptMode,
                attemptId,
                startActionUrl is not null,
                gradeText,
                statusMsg,
                questions,
                rawLog.ToString()
            );
        }
        catch (Exception ex)
        {
            rawLog.AppendLine($"Exception: {ex.Message}");
            return new QuizDetailsResponse(cmid, $"Quiz {cmid}", null, "error", null, false, null,
                $"Failed to load quiz: {ex.Message}", [], rawLog.ToString());
        }
    }

    private static string ExtractMoodleSessionCookie(string raw)
    {
        var trimmed = raw.Trim();
        // Handles raw cookie value, "MoodleSession=xyz", browser Cookie header, or pasted Chrome "Copy as cURL" command
        var match = Regex.Match(trimmed, @"MoodleSession\s*=\s*([A-Za-z0-9,_-]+)", RegexOptions.IgnoreCase);
        if (match.Success) return match.Groups[1].Value;
        return trimmed.Trim('"', '\'', ';');
    }
}
