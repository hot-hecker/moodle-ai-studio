using System.Net;
using System.Text.RegularExpressions;
using MoodleAiStudio.Models;

namespace MoodleAiStudio.Services;

public static partial class MoodleHtmlParser
{
    public static string? ExtractLoginToken(string html)
    {
        var match = LoginTokenRegex().Match(html);
        return match.Success ? WebUtility.HtmlDecode(match.Groups[1].Value) : null;
    }

    public static Dictionary<string, string> ExtractHiddenLoginInputs(string html)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(html)) return fields;

        var formMatch = Regex.Match(html, """<form[^>]*id=["']login["'][^>]*>([\s\S]*?)</form>""", RegexOptions.IgnoreCase);
        var scope = formMatch.Success ? formMatch.Groups[1].Value : html;

        foreach (Match input in Regex.Matches(scope, """<input\b([^>]+)>""", RegexOptions.IgnoreCase))
        {
            var attrs = input.Groups[1].Value;
            if (!Regex.IsMatch(attrs, """type\s*=\s*["']hidden["']""", RegexOptions.IgnoreCase)) continue;
            var nameM = Regex.Match(attrs, """name\s*=\s*["']([^"']+)["']""", RegexOptions.IgnoreCase);
            if (!nameM.Success) continue;
            var valM = Regex.Match(attrs, """value\s*=\s*["']([^"']*)["']""", RegexOptions.IgnoreCase);
            fields[WebUtility.HtmlDecode(nameM.Groups[1].Value)] = valM.Success ? WebUtility.HtmlDecode(valM.Groups[1].Value) : "";
        }

        return fields;
    }

    public static string? DetectLoginFailureReason(string html, Uri? finalUri)
    {
        if (finalUri is not null)
        {
            var urlStr = finalUri.ToString();
            if (urlStr.Contains("accounts.google.", StringComparison.OrdinalIgnoreCase) ||
                urlStr.Contains("login.microsoftonline.", StringComparison.OrdinalIgnoreCase) ||
                urlStr.Contains("/auth/oauth2/", StringComparison.OrdinalIgnoreCase) ||
                urlStr.Contains("/auth/oidc/", StringComparison.OrdinalIgnoreCase) ||
                urlStr.Contains("/auth/saml", StringComparison.OrdinalIgnoreCase))
            {
                return "Moodle redirected to external SSO (Google/Microsoft/SAML). Sign into Moodle in your normal browser and paste your MoodleSession cookie or 'Copy as cURL'.";
            }
            if (urlStr.Contains("change_password.php", StringComparison.OrdinalIgnoreCase))
            {
                return "Moodle requires you to change your password in a browser first before logging in here.";
            }
        }

        if (html.Contains("maintenance mode", StringComparison.OrdinalIgnoreCase))
        {
            return "Moodle site is currently in maintenance mode. Try again shortly.";
        }
        return null;
    }

    public static string? ExtractSessKey(string html)
    {
        var match = SessKeyRegex().Match(html);
        return match.Success ? match.Groups[1].Value : null;
    }

    public static string? ExtractDisplayName(string html)
    {
        var loginInfo = LoginInfoRegex().Match(html);
        if (loginInfo.Success)
        {
            return CleanInlineText(loginInfo.Groups[1].Value);
        }

        var profileName = ProfileFullNameRegex().Match(html);
        if (profileName.Success)
        {
            return CleanInlineText(profileName.Groups[1].Value);
        }

        return null;
    }

    public static string? ExtractLoginError(string html)
    {
        var err = LoginErrorRegex().Match(html);
        if (err.Success)
        {
            return CleanInlineText(StripTags(err.Groups[1].Value));
        }

        var alert = AlertDangerRegex().Match(html);
        if (alert.Success)
        {
            return CleanInlineText(StripTags(alert.Groups[1].Value));
        }

        return null;
    }

    public static bool LooksLikeLoginPage(string html)
    {
        return html.Contains("id=\"page-login-index\"", StringComparison.OrdinalIgnoreCase)
            || (html.Contains("id=\"loginbtn\"", StringComparison.OrdinalIgnoreCase)
                && html.Contains("name=\"username\"", StringComparison.OrdinalIgnoreCase));
    }

    public static bool LooksLikeBotChallenge(string html)
    {
        return html.Contains("cf-turnstile", StringComparison.OrdinalIgnoreCase)
            || html.Contains("challenge-platform", StringComparison.OrdinalIgnoreCase)
            || html.Contains("g-recaptcha", StringComparison.OrdinalIgnoreCase)
            || html.Contains("h-captcha", StringComparison.OrdinalIgnoreCase)
            || html.Contains("Just a moment...", StringComparison.OrdinalIgnoreCase);
    }

    public static List<CourseSummary> ParseCoursesFromMyCoursesHtml(string html, string baseUrl)
    {
        var courses = new List<CourseSummary>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        // Primary: Moodle 4 dashboard-card blocks on /my/courses.php
        var cardMatches = DashboardCardRegex().Matches(html);
        foreach (Match m in cardMatches)
        {
            var id = m.Groups[1].Value;
            if (!seenIds.Add(id)) continue;

            var block = m.Value;
            var nameMatch = MultilineNameRegex().Match(block);
            var catMatch = CourseCategoryRegex().Match(block);
            var name = nameMatch.Success ? CleanInlineText(StripTags(nameMatch.Groups[1].Value)) : $"Course {id}";
            var category = catMatch.Success ? CleanInlineText(StripTags(catMatch.Groups[1].Value)) : "";

            courses.Add(new CourseSummary(
                id,
                name,
                category,
                $"{baseUrl.TrimEnd('/')}/course/view.php?id={id}"
            ));
        }

        // Fallback: generic course/view.php?id=... links
        if (courses.Count == 0)
        {
            foreach (Match m in CourseLinkRegex().Matches(html))
            {
                var id = m.Groups[1].Value;
                if (!seenIds.Add(id)) continue;
                var name = CleanInlineText(StripTags(m.Groups[2].Value));
                if (string.IsNullOrWhiteSpace(name) || name.Equals("Course", StringComparison.OrdinalIgnoreCase))
                    continue;

                courses.Add(new CourseSummary(
                    id,
                    name,
                    "",
                    $"{baseUrl.TrimEnd('/')}/course/view.php?id={id}"
                ));
            }
        }

        return courses;
    }

    public static CourseDetailResponse ParseCourseDetail(string html, string courseId, string baseUrl)
    {
        var normalizedBase = baseUrl.TrimEnd('/');
        var titleMatch = CourseHeadingRegex().Match(html);
        var courseTitle = titleMatch.Success
            ? CleanInlineText(StripTags(titleMatch.Groups[1].Value))
            : $"Course {courseId}";

        var sections = new List<CourseSectionDto>();
        var taskGroups = new List<TaskGroupDto>();

        var sectionMatches = SectionHeaderStartRegex().Matches(html);
        for (int i = 0; i < sectionMatches.Count; i++)
        {
            var start = sectionMatches[i].Index;
            var end = (i + 1 < sectionMatches.Count) ? sectionMatches[i + 1].Index : html.Length;
            var sectionHtml = html[start..end];

            var secNumber = int.TryParse(sectionMatches[i].Groups[1].Value, out var n) ? n : i;
            var secIdMatch = DataIdAttrRegex().Match(sectionMatches[i].Value);
            var secId = secIdMatch.Success ? secIdMatch.Groups[1].Value : secNumber.ToString();
            var secNameMatch = SectionNameRegex().Match(sectionHtml);
            var sectionTitle = secNameMatch.Success
                ? CleanInlineText(StripTags(secNameMatch.Groups[1].Value))
                : $"Section {secNumber}";

            var activities = new List<ActivityItemDto>();
            string currentTaskGroup = sectionTitle;
            var activeTaskPrograms = new List<ActivityItemDto>();
            string? pendingTaskTitle = null;

            var actMatches = ActivityStartRegex().Matches(sectionHtml);
            for (int j = 0; j < actMatches.Count; j++)
            {
                var actStart = actMatches[j].Index;
                var actEnd = (j + 1 < actMatches.Count) ? actMatches[j + 1].Index : sectionHtml.Length;
                var actHtml = sectionHtml[actStart..actEnd];

                var liTag = actMatches[j].Value;
                var cmid = actMatches[j].Groups[1].Value;

                var modMatch = ModTypeClassRegex().Match(liTag);
                var linkMatch = ActivityLinkRegex().Match(actHtml);
                var modType = modMatch.Success
                    ? modMatch.Groups[1].Value.ToLowerInvariant()
                    : (linkMatch.Success ? ExtractModFromUrl(linkMatch.Groups[1].Value) : "unknown");

                var nameAttrMatch = ActivityNameAttrRegex().Match(actHtml);
                var rawName = nameAttrMatch.Success ? WebUtility.HtmlDecode(nameAttrMatch.Groups[1].Value).Trim() : "";

                if (modType is "label" or "subsection")
                {
                    var labelText = CleanInlineText(StripTags(ExtractDescriptionHtml(actHtml) ?? rawName));
                    if (!string.IsNullOrWhiteSpace(labelText))
                    {
                        if (pendingTaskTitle is not null && activeTaskPrograms.Count > 0)
                        {
                            taskGroups.Add(new TaskGroupDto(pendingTaskTitle, sectionTitle, [.. activeTaskPrograms]));
                            activeTaskPrograms.Clear();
                        }
                        currentTaskGroup = labelText;
                        pendingTaskTitle = labelText;
                    }
                    continue;
                }

                if (string.IsNullOrWhiteSpace(rawName))
                {
                    var instMatch = InstanceNameRegex().Match(actHtml);
                    rawName = instMatch.Success ? CleanInlineText(StripTags(instMatch.Groups[1].Value)) : $"Activity {cmid}";
                }

                var actUrl = linkMatch.Success
                    ? WebUtility.HtmlDecode(linkMatch.Groups[1].Value)
                    : $"{normalizedBase}/mod/{modType}/view.php?id={cmid}";

                var dueMatch = DueDateRegex().Match(actHtml);
                var dueDate = dueMatch.Success ? CleanInlineText(StripTags(dueMatch.Groups[1].Value)) : null;

                var descHtml = ExtractDescriptionHtml(actHtml) ?? "";
                var descText = ConvertHtmlToReadableText(descHtml);

                var item = new ActivityItemDto(
                    cmid,
                    rawName,
                    modType,
                    currentTaskGroup,
                    sectionTitle,
                    actUrl,
                    descText,
                    descHtml,
                    dueDate
                );

                activities.Add(item);

                if (modType == "vpl")
                {
                    activeTaskPrograms.Add(item);
                }
            }

            if (activeTaskPrograms.Count > 0)
            {
                var groupTitle = pendingTaskTitle ?? sectionTitle;
                taskGroups.Add(new TaskGroupDto(groupTitle, sectionTitle, activeTaskPrograms));
            }

            if (activities.Count > 0)
            {
                sections.Add(new CourseSectionDto(secId, secNumber, sectionTitle, activities));
            }
        }

        // Fallback: if theme omitted standard section/module li wrappers, still collect any VPL links on the page
        if (sections.Count == 0)
        {
            var seenCmids = new HashSet<string>(StringComparer.Ordinal);
            var fallbackItems = new List<ActivityItemDto>();
            foreach (Match vm in VplLinkFallbackRegex().Matches(html))
            {
                var cmid = vm.Groups[1].Value;
                if (!seenCmids.Add(cmid)) continue;
                var name = CleanInlineText(StripTags(vm.Groups[2].Value));
                if (string.IsNullOrWhiteSpace(name)) name = $"VPL {cmid}";
                fallbackItems.Add(new ActivityItemDto(
                    cmid,
                    name,
                    "vpl",
                    "Course Programs",
                    courseTitle,
                    $"{normalizedBase}/mod/vpl/view.php?id={cmid}",
                    "",
                    "",
                    null
                ));
            }

            if (fallbackItems.Count > 0)
            {
                sections.Add(new CourseSectionDto("0", 0, "Course Programs", fallbackItems));
                taskGroups.Add(new TaskGroupDto("Course Programs", courseTitle, fallbackItems));
            }
        }

        return new CourseDetailResponse(courseId, courseTitle, sections, taskGroups);
    }

    private static string? ExtractDescriptionHtml(string activityHtml) =>
        ExtractDivInnerHtmlByMarker(activityHtml, "activity-altcontent");

    private static string? ExtractDivInnerHtmlByMarker(string html, params string[] markers)
    {
        if (string.IsNullOrEmpty(html)) return null;

        int idx = -1;
        foreach (var marker in markers)
        {
            idx = html.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0) break;
        }
        if (idx < 0) return null;

        var openEnd = html.IndexOf('>', idx);
        if (openEnd < 0) return null;

        // Track nested divs so inner collapsible sections do not truncate extraction
        int depth = 1;
        int pos = openEnd + 1;
        while (pos < html.Length && depth > 0)
        {
            var nextOpen = html.IndexOf("<div", pos, StringComparison.OrdinalIgnoreCase);
            var nextClose = html.IndexOf("</div>", pos, StringComparison.OrdinalIgnoreCase);
            if (nextClose < 0) break;

            if (nextOpen >= 0 && nextOpen < nextClose)
            {
                depth++;
                pos = nextOpen + 4;
            }
            else
            {
                depth--;
                if (depth == 0)
                {
                    return html[(openEnd + 1)..nextClose].Trim();
                }
                pos = nextClose + 6;
            }
        }

        return null;
    }

    public static string? ExtractVplDescriptionFromHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;

        // 1. Prefer window.VPLDescription = "..."; embedded on mod/vpl/forms/edit.php
        var marker = "window.VPLDescription";
        var idx = html.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var eqIdx = html.IndexOf('=', idx + marker.Length);
            var firstQuote = eqIdx >= 0 ? html.IndexOf('"', eqIdx) : -1;
            if (firstQuote >= 0)
            {
                bool escaped = false;
                for (int i = firstQuote + 1; i < html.Length; i++)
                {
                    var ch = html[i];
                    if (escaped)
                    {
                        escaped = false;
                        continue;
                    }
                    if (ch == '\\')
                    {
                        escaped = true;
                        continue;
                    }
                    if (ch == '"')
                    {
                        var jsonLiteral = html[firstQuote..(i + 1)];
                        try
                        {
                            var unescapedHtml = System.Text.Json.JsonSerializer.Deserialize<string>(jsonLiteral);
                            var text = ConvertHtmlToReadableText(unescapedHtml ?? "");
                            if (!string.IsNullOrWhiteSpace(text)) return text;
                        }
                        catch
                        {
                            // Fall through to HTML element extraction
                        }
                        break;
                    }
                }
            }
        }

        // 2. Fallback to Moodle VPL view/intro box on mod/vpl/view.php or edit.php accordion
        var inner = ExtractDivInnerHtmlByMarker(
            html,
            "vpl_ide_accordion_c_description",
            "id=\"intro\"",
            "id='intro'",
            "activity-description");

        if (!string.IsNullOrWhiteSpace(inner))
        {
            var text = ConvertHtmlToReadableText(inner);
            if (!string.IsNullOrWhiteSpace(text)) return text;
        }

        return null;
    }

    public static string ConvertHtmlToReadableText(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";

        var text = html;
        text = BrTagRegex().Replace(text, "\n");
        text = BlockCloseRegex().Replace(text, "\n");
        text = LiOpenRegex().Replace(text, "\n• ");
        text = AllTagsRegex().Replace(text, "");
        text = WebUtility.HtmlDecode(text);
        text = text.Replace('\u00A0', ' ');

        var lines = text.Split('\n')
            .Select(l => l.TrimEnd())
            .ToList();

        // Collapse excessive blank lines while preserving pattern indentation
        var result = new List<string>();
        int emptyStreak = 0;
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                emptyStreak++;
                if (emptyStreak <= 1 && result.Count > 0)
                    result.Add("");
            }
            else
            {
                emptyStreak = 0;
                result.Add(line);
            }
        }

        return string.Join("\n", result).Trim();
    }

    public static string StripTags(string html) =>
        AllTagsRegex().Replace(html, " ");

    public static string CleanInlineText(string text) =>
        MultiWhitespaceRegex().Replace(WebUtility.HtmlDecode(text).Replace('\u00A0', ' '), " ").Trim();

    private static string ExtractModFromUrl(string url)
    {
        var m = Regex.Match(url, @"mod/(\w+)/view\.php", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value.ToLowerInvariant() : "unknown";
    }

    public sealed record VplSubmissionViewInfo(
        string? GradeText,
        bool IsDone,
        string? FileName,
        string? Code,
        double? Score = null,
        double? MaxScore = null,
        string? AssessmentReport = null);

    public static (double? Score, double? MaxScore, string? GradeText) ParseScoreFraction(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return (null, null, null);

        var m = SlashGradeRegex().Match(raw);
        if (m.Success &&
            double.TryParse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var num) &&
            double.TryParse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture, out var den) &&
            den > 0)
        {
            return (num, den, $"{num:0.##} / {den:0.##}");
        }

        var vplMark = VplBiGradeRegex().Match(raw);
        if (vplMark.Success &&
            double.TryParse(vplMark.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var biScore))
        {
            return (biScore, 10, $"{biScore:0.##} / 10");
        }

        return (null, null, null);
    }

    public static VplSubmissionViewInfo ParseSubmissionView(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return new VplSubmissionViewInfo(null, false, null, null);

        string? gradeText = null;
        double? score = null;
        double? maxScore = null;
        bool isDone = false;

        // Matches e.g.: <b>Grade</b>: 10.00 / 10.00, Proposed grade: 0 / 10, or Grade: 2 / 10
        var gradeMatch = SubmissionGradeRegex().Match(html);
        if (gradeMatch.Success)
        {
            var rawLeft = gradeMatch.Groups[1].Value.Trim();
            var rawRight = gradeMatch.Groups[2].Value.Trim();
            if (double.TryParse(rawLeft, System.Globalization.CultureInfo.InvariantCulture, out var num) &&
                double.TryParse(rawRight, System.Globalization.CultureInfo.InvariantCulture, out var den) &&
                den > 0)
            {
                score = num;
                maxScore = den;
                gradeText = $"{num:0.##} / {den:0.##}";
                isDone = num >= den - 0.001;
            }
            else
            {
                gradeText = $"{rawLeft} / {rawRight}";
            }
        }
        else if (AssessmentPassedRegex().IsMatch(html))
        {
            isDone = true;
            gradeText = "All tests passed";
        }

        string? assessmentReport = null;
        var reportInner = ExtractDivInnerHtmlByMarker(html, "id=\"vpl_shc0\"", "id='vpl_shc0'");
        if (!string.IsNullOrWhiteSpace(reportInner))
        {
            var text = ConvertHtmlToReadableText(reportInner);
            if (!string.IsNullOrWhiteSpace(text))
                assessmentReport = text;
        }
        else
        {
            var repMatch = SubmissionAssessmentRegex().Match(html);
            if (repMatch.Success)
            {
                var text = ConvertHtmlToReadableText(repMatch.Groups[1].Value);
                if (!string.IsNullOrWhiteSpace(text))
                    assessmentReport = text;
            }
        }

        string? fileName = null;
        var fileMatch = SubmissionFileNameRegex().Match(html);
        if (fileMatch.Success)
        {
            var decoded = CleanInlineText(fileMatch.Groups[1].Value);
            if (!string.IsNullOrWhiteSpace(decoded)) fileName = decoded;
        }

        string? code = null;
        var textLayerMatch = AceTextLayerRegex().Match(html);
        if (textLayerMatch.Success)
        {
            var lines = new List<string>();
            foreach (Match lm in AceLineDivRegex().Matches(textLayerMatch.Groups[1].Value))
            {
                var plain = WebUtility.HtmlDecode(AllTagsRegex().Replace(lm.Groups[1].Value, ""));
                lines.Add(plain);
            }
            if (lines.Count > 0)
            {
                code = string.Join("\n", lines).TrimEnd();
            }
        }

        if (string.IsNullOrWhiteSpace(code))
        {
            var preMatch = SubmissionCodePreRegex().Match(html);
            if (preMatch.Success && !preMatch.Groups[1].Value.Contains("ace_layer", StringComparison.OrdinalIgnoreCase))
            {
                code = WebUtility.HtmlDecode(AllTagsRegex().Replace(preMatch.Groups[1].Value, "")).TrimEnd();
            }
        }

        return new VplSubmissionViewInfo(
            gradeText,
            isDone,
            fileName,
            string.IsNullOrWhiteSpace(code) ? null : code,
            score,
            maxScore,
            assessmentReport);
    }

    public static string? ExtractExpectedVplFileNameFromEdit(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;

        var m1 = VplFilenamesJsonRegex().Match(html);
        if (m1.Success && !string.IsNullOrWhiteSpace(m1.Groups[1].Value))
            return WebUtility.HtmlDecode(m1.Groups[1].Value.Trim());

        var m2 = ExpectedFileErrorRegex().Match(WebUtility.HtmlDecode(html));
        if (m2.Success && !string.IsNullOrWhiteSpace(m2.Groups[1].Value))
            return m2.Groups[1].Value.Trim();

        return null;
    }

    public static string? ExtractExpectedFileNameFromError(string? errorText)
    {
        if (string.IsNullOrWhiteSpace(errorText)) return null;
        var decoded = WebUtility.HtmlDecode(errorText);
        var match = ExpectedFileErrorRegex().Match(decoded);
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    public static List<TaskGradeDto> ParseGradesFromUserReport(string html)
    {
        var results = new List<TaskGradeDto>();
        if (string.IsNullOrWhiteSpace(html)) return results;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match rowMatch in TableRowRegex().Matches(html))
        {
            var rowHtml = rowMatch.Value;
            var linkMatch = GradeRowModLinkRegex().Match(rowHtml);
            if (!linkMatch.Success) continue;

            var cmid = linkMatch.Groups[1].Value;
            if (!seen.Add(cmid)) continue;

            var cells = TableCellRegex().Matches(rowHtml);
            string? gradeCell = null;
            string? rangeCell = null;
            string? pctCell = null;

            foreach (Match cell in cells)
            {
                var attrs = cell.Groups[1].Value.ToLowerInvariant();
                var val = CleanInlineText(AllTagsRegex().Replace(cell.Groups[2].Value, " "));
                if (attrs.Contains("column-grade") || attrs.Contains("headers=\"grade\""))
                    gradeCell = val;
                else if (attrs.Contains("column-range") || attrs.Contains("headers=\"range\""))
                    rangeCell = val;
                else if (attrs.Contains("column-percentage") || attrs.Contains("headers=\"percentage\""))
                    pctCell = val;
            }

            if (string.IsNullOrWhiteSpace(gradeCell) || gradeCell == "-" || gradeCell.Equals("empty", StringComparison.OrdinalIgnoreCase))
                continue;

            bool isDone = false;
            string gradeText = gradeCell;

            if (!string.IsNullOrWhiteSpace(pctCell))
            {
                var pctMatch = FirstNumberRegex().Match(pctCell);
                if (pctMatch.Success &&
                    double.TryParse(pctMatch.Value, System.Globalization.CultureInfo.InvariantCulture, out var pct) &&
                    pct >= 99.9)
                {
                    isDone = true;
                }
            }

            var gradeSlash = SlashGradeRegex().Match(gradeCell);
            if (gradeSlash.Success)
            {
                if (double.TryParse(gradeSlash.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var n) &&
                    double.TryParse(gradeSlash.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture, out var d) &&
                    d > 0)
                {
                    gradeText = $"{n:0.##} / {d:0.##}";
                    if (n >= d - 0.001) isDone = true;
                }
            }
            else
            {
                var gradeNumMatch = FirstNumberRegex().Match(gradeCell);
                if (gradeNumMatch.Success &&
                    double.TryParse(gradeNumMatch.Value, System.Globalization.CultureInfo.InvariantCulture, out var gVal))
                {
                    double? maxVal = null;
                    if (!string.IsNullOrWhiteSpace(rangeCell))
                    {
                        var nums = FirstNumberRegex().Matches(rangeCell);
                        if (nums.Count >= 1 &&
                            double.TryParse(nums[^1].Value, System.Globalization.CultureInfo.InvariantCulture, out var rMax))
                        {
                            maxVal = rMax;
                        }
                    }

                    if (maxVal.HasValue && maxVal.Value > 0)
                    {
                        gradeText = $"{gVal:0.##} / {maxVal.Value:0.##}";
                        if (gVal >= maxVal.Value - 0.001) isDone = true;
                    }
                    else if (gVal >= 10.0)
                    {
                        gradeText = $"{gVal:0.##} / 10";
                        isDone = true;
                    }
                }
            }

            results.Add(new TaskGradeDto(cmid, gradeText, isDone));
        }

        return results;
    }

    [GeneratedRegex("""name=["']logintoken["'][^>]*value=["']([^"']+)["']""", RegexOptions.IgnoreCase)]
    private static partial Regex LoginTokenRegex();

    [GeneratedRegex(""""sesskey":"([^"]+)"""", RegexOptions.IgnoreCase)]
    private static partial Regex SessKeyRegex();

    [GeneratedRegex("""class=["']logininfo["'][^>]*>You are logged in as\s*<a[^>]*>([^<]+)</a>""", RegexOptions.IgnoreCase)]
    private static partial Regex LoginInfoRegex();

    [GeneratedRegex("""class=["']myprofileitem fullname["'][^>]*>\s*([^<]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex ProfileFullNameRegex();

    [GeneratedRegex("""id=["']loginerrormessage["'][^>]*>(.*?)</a>|id=["']loginerrormessage["'][^>]*>(.*?)</div>""", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex LoginErrorRegex();

    [GeneratedRegex("""class=["'][^"']*alert-danger[^"']*["'][^>]*>(.*?)</div>""", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex AlertDangerRegex();

    [GeneratedRegex("""<div\b[^>]*class=["'][^"']*dashboard-card[^"']*["'][^>]*data-course-id=["'](\d+)["'][\s\S]*?(?=<div\b[^>]*dashboard-card|<div class=["']mt-1["']|$)""", RegexOptions.IgnoreCase)]
    private static partial Regex DashboardCardRegex();

    [GeneratedRegex("""<span class=["']multiline["'][^>]*>([\s\S]*?)</span>""", RegexOptions.IgnoreCase)]
    private static partial Regex MultilineNameRegex();

    [GeneratedRegex("""<div class=["']course-category["'][^>]*>([\s\S]*?)</div>""", RegexOptions.IgnoreCase)]
    private static partial Regex CourseCategoryRegex();

    [GeneratedRegex("""href=["'][^"']*course/view\.php\?id=(\d+)["'][^>]*>([\s\S]*?)</a>""", RegexOptions.IgnoreCase)]
    private static partial Regex CourseLinkRegex();

    [GeneratedRegex("""<div class=["']page-header-headings["'][^>]*><h1[^>]*>([\s\S]*?)</h1>""", RegexOptions.IgnoreCase)]
    private static partial Regex CourseHeadingRegex();

    [GeneratedRegex("""<li\b[^>]*\bid=["']section-(\d+)["'][^>]*>""", RegexOptions.IgnoreCase)]
    private static partial Regex SectionHeaderStartRegex();

    [GeneratedRegex("""\bdata-id=["'](\d+)["']""", RegexOptions.IgnoreCase)]
    private static partial Regex DataIdAttrRegex();

    [GeneratedRegex("""<h3 class=["'][^"']*sectionname[^"']*["'][^>]*>([\s\S]*?)</h3>""", RegexOptions.IgnoreCase)]
    private static partial Regex SectionNameRegex();

    [GeneratedRegex("""<li\b[^>]*\bid=["']module-(\d+)["'][^>]*>""", RegexOptions.IgnoreCase)]
    private static partial Regex ActivityStartRegex();

    [GeneratedRegex("""\bmodtype_(\w+)\b""", RegexOptions.IgnoreCase)]
    private static partial Regex ModTypeClassRegex();

    [GeneratedRegex("""<a\b[^>]*href=["'][^"']*mod/vpl/view\.php\?id=(\d+)["'][^>]*>([\s\S]*?)</a>""", RegexOptions.IgnoreCase)]
    private static partial Regex VplLinkFallbackRegex();

    [GeneratedRegex("""data-activityname=["']([^"']*)["']""", RegexOptions.IgnoreCase)]
    private static partial Regex ActivityNameAttrRegex();

    [GeneratedRegex("""<span class=["']instancename["'][^>]*>([\s\S]*?)</span>""", RegexOptions.IgnoreCase)]
    private static partial Regex InstanceNameRegex();

    [GeneratedRegex("""<a href=["']([^"']*mod/[^"']+)["']""", RegexOptions.IgnoreCase)]
    private static partial Regex ActivityLinkRegex();

    [GeneratedRegex("""<strong>Due date:</strong>\s*([^<]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex DueDateRegex();

    [GeneratedRegex("""<br\s*/?>""", RegexOptions.IgnoreCase)]
    private static partial Regex BrTagRegex();

    [GeneratedRegex("""</(?:p|div|h[1-6]|pre|ol|ul|tr)>""", RegexOptions.IgnoreCase)]
    private static partial Regex BlockCloseRegex();

    [GeneratedRegex("""<li[^>]*>""", RegexOptions.IgnoreCase)]
    private static partial Regex LiOpenRegex();

    [GeneratedRegex("""<[^>]+>""")]
    private static partial Regex AllTagsRegex();

    [GeneratedRegex("""\s+""")]
    private static partial Regex MultiWhitespaceRegex();

    [GeneratedRegex("""(?:<b>\s*)?(?:Proposed\s+)?Grade(?:\s*</b>)?\s*:\s*([0-9]+(?:\.[0-9]+)?)\s*/\s*([0-9]+(?:\.[0-9]+)?)""", RegexOptions.IgnoreCase)]
    private static partial Regex SubmissionGradeRegex();

    [GeneratedRegex("""Grade\s*:=>>\s*([0-9]+(?:\.[0-9]+)?)""", RegexOptions.IgnoreCase)]
    private static partial Regex VplBiGradeRegex();

    [GeneratedRegex("""<div[^>]*id=["']vpl_shc0["'][^>]*>([\s\S]*?)</div>\s*</div>\s*</div>""", RegexOptions.IgnoreCase)]
    private static partial Regex SubmissionAssessmentRegex();

    [GeneratedRegex("""([1-9]\d*)\s+tests?\s+run\s*/\s*\1\s+tests?\s+passed""", RegexOptions.IgnoreCase)]
    private static partial Regex AssessmentPassedRegex();

    [GeneratedRegex("""<h4[^>]*id=["']fileid\d+["'][^>]*>([^<]+)</h4>""", RegexOptions.IgnoreCase)]
    private static partial Regex SubmissionFileNameRegex();

    [GeneratedRegex("""<div[^>]*class=["'][^"']*ace_text-layer[^"']*["'][^>]*>([\s\S]*?)</div>(?:\s*</div>)*""", RegexOptions.IgnoreCase)]
    private static partial Regex AceTextLayerRegex();

    [GeneratedRegex("""<div[^>]*class=["'][^"']*ace_line[^"']*["'][^>]*>([\s\S]*?)</div>""", RegexOptions.IgnoreCase)]
    private static partial Regex AceLineDivRegex();

    [GeneratedRegex("""<pre[^>]*id=["']codefileid\d+["'][^>]*>([\s\S]*?)</pre>""", RegexOptions.IgnoreCase)]
    private static partial Regex SubmissionCodePreRegex();

    [GeneratedRegex("""["']filenames["']\s*:\s*\[\s*["']([^"']+)["']""", RegexOptions.IgnoreCase)]
    private static partial Regex VplFilenamesJsonRegex();

    [GeneratedRegex("""expected\s+['"]([^'"]+)['"]""", RegexOptions.IgnoreCase)]
    private static partial Regex ExpectedFileErrorRegex();

    [GeneratedRegex("""<tr[^>]*>[\s\S]*?</tr>""", RegexOptions.IgnoreCase)]
    private static partial Regex TableRowRegex();

    [GeneratedRegex("""mod/\w+/(?:view|grade)\.php\?id=(\d+)""", RegexOptions.IgnoreCase)]
    private static partial Regex GradeRowModLinkRegex();

    [GeneratedRegex("""<td\b([^>]*)>([\s\S]*?)</td>""", RegexOptions.IgnoreCase)]
    private static partial Regex TableCellRegex();

    [GeneratedRegex("""([0-9]+(?:\.[0-9]+)?)\s*/\s*([0-9]+(?:\.[0-9]+)?)""")]
    private static partial Regex SlashGradeRegex();

    [GeneratedRegex("""([0-9]+(?:\.[0-9]+)?)""")]
    private static partial Regex FirstNumberRegex();

    [GeneratedRegex("""href=["']([^"']*mod/quiz/(?:review|attempt)\.php\?[^"']*)["']""", RegexOptions.IgnoreCase)]
    private static partial Regex QuizAttemptOrReviewLinkRegex();

    [GeneratedRegex("""<form[^>]*action=["']([^"']*mod/quiz/startattempt\.php[^"']*)["'][^>]*>([\s\S]*?)</form>""", RegexOptions.IgnoreCase)]
    private static partial Regex QuizStartFormRegex();

    [GeneratedRegex("""<div[^>]*\bid=["']question-(\d+-\d+)["'][^>]*class=["']([^"']*\bque\b[^"']*)["'][^>]*>""", RegexOptions.IgnoreCase)]
    private static partial Regex QuizQuestionStartRegex();

    [GeneratedRegex("""<span[^>]*class=["'][^"']*\bqno\b[^"']*["'][^>]*>([\s\S]*?)</span>""", RegexOptions.IgnoreCase)]
    private static partial Regex QuizQnoRegex();

    [GeneratedRegex("""<div[^>]*class=["'][^"']*\bstate\b[^"']*["'][^>]*>([\s\S]*?)</div>""", RegexOptions.IgnoreCase)]
    private static partial Regex QuizStateRegex();

    [GeneratedRegex("""<input\b([^>]*\btype=["']?(?:radio|checkbox)["']?[^>]*)>([\s\S]*?)(?=<div\b|<input\b|$)""", RegexOptions.IgnoreCase)]
    private static partial Regex QuizChoiceInputRegex();

    [GeneratedRegex("""<input\b[^>]*\btype=["']?text["']?[^>]*\bvalue=["']([^"']*)["']""", RegexOptions.IgnoreCase)]
    private static partial Regex QuizTextInputValueRegex();

    [GeneratedRegex("""<a\b[^>]*href=["']([^"']*mod/quiz/(?:attempt|review)\.php\?[^"']*\bpage=(\d+)[^"']*)["']""", RegexOptions.IgnoreCase)]
    private static partial Regex QuizPageLinkRegex();

    public static (string? ReviewUrl, string? AttemptUrl, string? StartActionUrl, Dictionary<string, string> StartHiddenInputs, string? IntroText, string? GradeText) ParseQuizViewHtml(string html, string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(html))
            return (null, null, null, new Dictionary<string, string>(), null, null);

        string? reviewUrl = null;
        string? attemptUrl = null;

        foreach (Match m in QuizAttemptOrReviewLinkRegex().Matches(html))
        {
            var raw = WebUtility.HtmlDecode(m.Groups[1].Value);
            var full = raw.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? raw
                : $"{baseUrl.TrimEnd('/')}/{(raw.StartsWith('/') ? raw.TrimStart('/') : $"mod/quiz/{raw}")}";

            if (full.Contains("attempt.php", StringComparison.OrdinalIgnoreCase) && attemptUrl is null)
                attemptUrl = full;
            else if (full.Contains("review.php", StringComparison.OrdinalIgnoreCase) && reviewUrl is null)
                reviewUrl = full;
        }

        string? startActionUrl = null;
        var startHidden = new Dictionary<string, string>();
        var formMatch = QuizStartFormRegex().Match(html);
        if (formMatch.Success)
        {
            var rawAction = WebUtility.HtmlDecode(formMatch.Groups[1].Value);
            startActionUrl = rawAction.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? rawAction
                : $"{baseUrl.TrimEnd('/')}/{(rawAction.StartsWith('/') ? rawAction.TrimStart('/') : $"mod/quiz/{rawAction}")}";
            startHidden = ExtractHiddenLoginInputs(formMatch.Groups[2].Value);
        }

        var introHtml = ExtractDivInnerHtmlByMarker(html, "id=\"intro\"", "class=\"box py-3 generalbox\"", "quizinfo");
        var introText = !string.IsNullOrWhiteSpace(introHtml) ? ConvertHtmlToReadableText(introHtml) : null;

        string? gradeText = null;
        var gradeMatch = SubmissionGradeRegex().Match(StripTags(html));
        if (gradeMatch.Success)
        {
            gradeText = $"{gradeMatch.Groups[1].Value} / {gradeMatch.Groups[2].Value}";
        }

        return (reviewUrl, attemptUrl, startActionUrl, startHidden, introText, gradeText);
    }

    public static List<string> ExtractQuizPageUrls(string html, string currentUrl)
    {
        var urls = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { currentUrl };
        foreach (Match m in QuizPageLinkRegex().Matches(html))
        {
            var raw = WebUtility.HtmlDecode(m.Groups[1].Value);
            if (!Uri.TryCreate(new Uri(currentUrl), raw, out var resolved)) continue;
            var full = resolved.ToString();
            if (seen.Add(full)) urls.Add(full);
        }
        return urls;
    }

    public static List<QuizQuestionDto> ParseQuizQuestionsFromHtml(string html)
    {
        var list = new List<QuizQuestionDto>();
        if (string.IsNullOrWhiteSpace(html)) return list;

        var starts = QuizQuestionStartRegex().Matches(html);
        for (int i = 0; i < starts.Count; i++)
        {
            var startIdx = starts[i].Index;
            var endIdx = (i + 1 < starts.Count) ? starts[i + 1].Index : html.Length;
            var qHtml = html[startIdx..endIdx];

            var slot = starts[i].Groups[1].Value;
            var cls = starts[i].Groups[2].Value;
            var qType = "question";
            foreach (var token in cls.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (token is not "que" and not "deferredfeedback" and not "interactive" and not "immediatefeedback"
                    and not "notyetanswered" and not "answersaved" and not "complete" and not "correct" and not "incorrect" and not "partiallycorrect")
                {
                    qType = token;
                    break;
                }
            }

            var qnoMatch = QuizQnoRegex().Match(qHtml);
            var qNum = qnoMatch.Success ? CleanInlineText(StripTags(qnoMatch.Groups[1].Value)) : (list.Count + 1).ToString();

            var stateMatch = QuizStateRegex().Match(qHtml);
            var stateText = stateMatch.Success ? CleanInlineText(StripTags(stateMatch.Groups[1].Value)) : null;

            var qTextHtml = ExtractDivInnerHtmlByMarker(qHtml, "class=\"qtext\"", "qtext");
            var qText = !string.IsNullOrWhiteSpace(qTextHtml) ? ConvertHtmlToReadableText(qTextHtml) : "";

            var options = new List<QuizOptionDto>();
            string? userAnswer = null;

            var answerHtml = ExtractDivInnerHtmlByMarker(qHtml, "class=\"answer\"", "answer");
            if (!string.IsNullOrWhiteSpace(answerHtml))
            {
                var choiceMatches = QuizChoiceInputRegex().Matches(answerHtml);
                int optIdx = 0;
                foreach (Match cm in choiceMatches)
                {
                    var attrs = cm.Groups[1].Value;
                    var isSelected = attrs.Contains("checked", StringComparison.OrdinalIgnoreCase);
                    var rawChoiceText = CleanInlineText(StripTags(cm.Groups[2].Value));
                    if (string.IsNullOrWhiteSpace(rawChoiceText)) continue;

                    var label = ((char)('A' + (optIdx % 26))).ToString();
                    options.Add(new QuizOptionDto(label, rawChoiceText, isSelected, null));
                    if (isSelected)
                    {
                        userAnswer = userAnswer is null ? $"{label}) {rawChoiceText}" : $"{userAnswer}; {label}) {rawChoiceText}";
                    }
                    optIdx++;
                }

                if (options.Count == 0)
                {
                    var textVal = QuizTextInputValueRegex().Match(answerHtml);
                    if (textVal.Success && !string.IsNullOrWhiteSpace(textVal.Groups[1].Value))
                    {
                        userAnswer = WebUtility.HtmlDecode(textVal.Groups[1].Value).Trim();
                    }
                }
            }

            var rightHtml = ExtractDivInnerHtmlByMarker(qHtml, "class=\"rightanswer\"", "rightanswer");
            var rightAns = !string.IsNullOrWhiteSpace(rightHtml) ? CleanInlineText(StripTags(rightHtml)) : null;

            var feedbackHtml = ExtractDivInnerHtmlByMarker(qHtml, "class=\"specificfeedback\"", "class=\"generalfeedback\"");
            var feedback = !string.IsNullOrWhiteSpace(feedbackHtml) ? CleanInlineText(StripTags(feedbackHtml)) : null;

            if (!string.IsNullOrWhiteSpace(qText) || options.Count > 0)
            {
                list.Add(new QuizQuestionDto(qNum, slot, qType, qText, options, userAnswer, rightAns, stateText, feedback));
            }
        }

        return list;
    }
}
