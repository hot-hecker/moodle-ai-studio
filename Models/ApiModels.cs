namespace MoodleAiStudio.Models;

public sealed record LoginRequest(
    string? BaseUrl,
    string? Username,
    string? Password,
    string? MoodleSessionCookie
);

public sealed record AuthSessionResponse(
    string SessionId,
    string BaseUrl,
    string DisplayName,
    string AuthMode,
    List<CourseSummary> Courses
);

public sealed record CourseSummary(
    string Id,
    string Name,
    string Category,
    string Url
);

public sealed record CourseDetailResponse(
    string CourseId,
    string CourseTitle,
    List<CourseSectionDto> Sections,
    List<TaskGroupDto> TaskGroups
);

public sealed record CourseSectionDto(
    string Id,
    int Number,
    string Title,
    List<ActivityItemDto> Activities
);

public sealed record TaskGroupDto(
    string GroupTitle,
    string SectionTitle,
    List<ActivityItemDto> Programs
);

public sealed record ActivityItemDto(
    string Cmid,
    string Name,
    string ModType,
    string TaskGroup,
    string SectionTitle,
    string Url,
    string DescriptionText,
    string DescriptionHtml,
    string? DueDate
);

public sealed record RunCodeRequest(
    string Code,
    string? Stdin,
    string? Mode,
    string? Cmid,
    string? Language,
    string? FileName
);

public sealed record RunCodeResponse(
    bool Success,
    string Stage,
    string Provider,
    int ExitCode,
    string Stdout,
    string Stderr,
    string CombinedError,
    long DurationMs,
    double? Score = null,
    double? MaxScore = null,
    string? GradeText = null,
    string? RawResponse = null
);

public sealed record GeminiFixRequest(
    string Code,
    string? Language,
    string? ProblemTitle,
    string? ProblemDescription,
    string? ErrorOutput,
    string? Stdin,
    bool IncludeExplanation,
    string? Model,
    string? UserInstruction
);

public sealed record GeminiFixResponse(
    string Code,
    string? Explanation,
    string ModelUsed,
    int ApiCallsMade = 1
);

public sealed record VplCodeResponse(
    string Cmid,
    bool Editable,
    string? StatusMessage,
    string? ExistingCode,
    string? FileName,
    string? GradeText,
    bool IsDone,
    string? DescriptionText = null,
    string? RawResponse = null
);

public sealed record VplSaveRunRequest(
    string Cmid,
    string Code,
    string? FileName,
    string? Action
);

public sealed record VplSaveResponse(
    bool Success,
    string FileName,
    string Message,
    string? RawResponse = null
);

public sealed record TaskGradeDto(
    string Cmid,
    string GradeText,
    bool IsDone
);

public sealed record QuizOptionDto(
    string Label,
    string Text,
    bool IsSelected,
    bool? IsCorrect = null
);

public sealed record QuizQuestionDto(
    string Number,
    string Slot,
    string QuestionType,
    string QuestionText,
    List<QuizOptionDto> Options,
    string? UserAnswer = null,
    string? CorrectAnswer = null,
    string? StateText = null,
    string? FeedbackText = null
);

public sealed record QuizDetailsResponse(
    string Cmid,
    string Title,
    string? IntroText,
    string AttemptMode,
    string? AttemptId,
    bool CanStartAttempt,
    string? GradeText,
    string? StatusMessage,
    List<QuizQuestionDto> Questions,
    string? RawResponse = null
);

public sealed record GeminiQuizRequest(
    string? QuizTitle,
    string QuestionNumber,
    string QuestionText,
    List<string> Options,
    string? QuestionType,
    string? Model,
    string? UserInstruction
);

public sealed record GeminiQuizResponse(
    string BestAnswer,
    string Explanation,
    string ModelUsed,
    int ApiCallsMade = 1
);

public sealed record QuizExportQuestionDto(
    string Number,
    string QuestionText,
    List<string> Options,
    string? UserAnswer,
    string? CorrectAnswer,
    string? GeminiAnswer,
    string? GeminiExplanation
);

public sealed record DocxExportItemDto(
    string Cmid,
    string Title,
    string? TaskGroup,
    string? SectionTitle,
    string? DescriptionText,
    string? Code,
    string? FileName,
    string? GradeText,
    string? ModType = null,
    List<QuizExportQuestionDto>? QuizQuestions = null
);

public sealed record DocxExportRequest(
    string? CourseTitle,
    bool FetchMissingFromMoodle,
    List<DocxExportItemDto> Items
);
