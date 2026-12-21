using MoodleAiStudio.Models;

namespace MoodleAiStudio.Services;

public static class SampleCourseProvider
{
    public static AuthSessionResponse GetSampleSession() =>
        new(
            SessionId: "sample-preview",
            BaseUrl: MoodleClientService.DefaultMoodleBaseUrl,
            DisplayName: "Sample Student (Preview)",
            AuthMode: "preview",
            Courses:
            [
                new CourseSummary(
                    "249",
                    "2026 PPS I SEM CSDS C",
                    "2026 I B TECH I SEM",
                    $"{MoodleClientService.DefaultMoodleBaseUrl}/course/view.php?id=249"
                )
            ]
        );

    public static CourseDetailResponse GetSampleCourse249()
    {
        var taskGroups = new List<TaskGroupDto>
        {
            new("TASK 1", "PPS LAB TASK PROGRAMS 1 TO 15", [
                MakeVpl("44086", "PPSL1A", "TASK 1", "PPS LAB TASK PROGRAMS 1 TO 15",
                    "Write a C program for calculating simple and compound interest."),
                MakeVpl("44087", "PPSL1B", "TASK 1", "PPS LAB TASK PROGRAMS 1 TO 15",
                    "Write a C program to implement relational, logical and bitwise operators."),
                MakeVpl("44088", "PPSL1C", "TASK 1", "PPS LAB TASK PROGRAMS 1 TO 15",
                    "Write a C program for finding the maximum and minimum of three numbers."),
                MakeVpl("44089", "PPSL1D", "TASK 1", "PPS LAB TASK PROGRAMS 1 TO 15",
                    "Write a C program to convert Celsius temperature to Fahrenheit and vice versa using type conversion.")
            ]),
            new("TASK 5", "PPS LAB TASK PROGRAMS 1 TO 15", [
                MakeVpl("44103", "PPSL5A(i)", "TASK 5", "PPS LAB TASK PROGRAMS 1 TO 15",
                    "Write a C program to display the following pattern:\n      1\n     2 3\n    4 5 6\n   7 8 9 10"),
                MakeVpl("44106", "PPSL5B(ii)", "TASK 5", "PPS LAB TASK PROGRAMS 1 TO 15",
                    "Write a C program to display the following pattern:\n    E\n   ED\n  EDC\n EDCB\nEDCBA")
            ]),
            new("TASK 15", "PPS LAB TASK PROGRAMS 1 TO 15", [
                MakeVpl("44140", "PPSL15A", "TASK 15", "PPS LAB TASK PROGRAMS 1 TO 15",
                    "15a) Write a C program to find sum of n numbers using command line arguments."),
                MakeVpl("44141", "PPSL 15B", "TASK 15", "PPS LAB TASK PROGRAMS 1 TO 15",
                    "15 B) Write a C program to implement following pre-processor directives: (i) define (ii) ifdef (iii) undef (iv) ifndef."),
                MakeVpl("44142", "PPSL15C", "TASK 15", "PPS LAB TASK PROGRAMS 1 TO 15",
                    "15c) Write a C program to create a user defined header file to find sum, product and greatest of two numbers.")
            ])
        };

        var sections = new List<CourseSectionDto>
        {
            new("5935", 2, "PPS LAB TASK PROGRAMS 1 TO 15",
                taskGroups.SelectMany(g => g.Programs).ToList())
        };

        return new CourseDetailResponse("249", "2026 PPS I SEM CSDS C (Sample Preview)", sections, taskGroups);
    }

    private static ActivityItemDto MakeVpl(string cmid, string name, string taskGroup, string section, string desc) =>
        new(
            cmid,
            name,
            "vpl",
            taskGroup,
            section,
            $"{MoodleClientService.DefaultMoodleBaseUrl}/mod/vpl/view.php?id={cmid}",
            desc,
            $"<pre>{System.Net.WebUtility.HtmlEncode(desc)}</pre>",
            null
        );
}
