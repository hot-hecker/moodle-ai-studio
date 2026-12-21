using System.IO.Compression;
using System.Text;
using System.Xml;
using MoodleAiStudio.Models;

namespace MoodleAiStudio.Services;

public sealed class DocxExportService
{
    private const string WNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    public byte[] BuildCourseDocx(string courseTitle, IReadOnlyList<DocxExportItemDto> items)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteZipEntry(zip, "[Content_Types].xml", BuildContentTypesXml());
            WriteZipEntry(zip, "_rels/.rels", BuildRootRelsXml());
            WriteZipEntry(zip, "word/_rels/document.xml.rels", BuildDocumentRelsXml());
            WriteZipEntry(zip, "word/styles.xml", BuildStylesXml());

            var docEntry = zip.CreateEntry("word/document.xml", CompressionLevel.Optimal);
            using var docStream = docEntry.Open();
            WriteDocumentXml(docStream, courseTitle, items);
        }

        return ms.ToArray();
    }

    private static void WriteZipEntry(ZipArchive zip, string path, string content)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static string BuildContentTypesXml() =>
        """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
          <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
          <Default Extension="xml" ContentType="application/xml"/>
          <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
          <Override PartName="/word/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml"/>
        </Types>
        """;

    private static string BuildRootRelsXml() =>
        """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
          <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>
        </Relationships>
        """;

    private static string BuildDocumentRelsXml() =>
        """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
          <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>
        </Relationships>
        """;

    private static string BuildStylesXml() =>
        """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <w:styles xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
          <w:docDefaults>
            <w:rPrDefault>
              <w:rPr>
                <w:rFonts w:ascii="Calibri" w:hAnsi="Calibri" w:cs="Calibri"/>
                <w:sz w:val="22"/>
                <w:szCs w:val="22"/>
                <w:color w:val="1E293B"/>
              </w:rPr>
            </w:rPrDefault>
          </w:docDefaults>
          <w:style w:type="paragraph" w:default="1" w:styleId="Normal">
            <w:name w:val="Normal"/>
            <w:pPr><w:spacing w:after="100" w:line="260" w:lineRule="auto"/></w:pPr>
          </w:style>
        </w:styles>
        """;

    private static void WriteDocumentXml(Stream outputStream, string courseTitle, IReadOnlyList<DocxExportItemDto> items)
    {
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            OmitXmlDeclaration = false,
            Indent = false
        };

        using var xw = XmlWriter.Create(outputStream, settings);
        xw.WriteStartDocument(true);
        xw.WriteStartElement("w", "document", WNs);
        xw.WriteStartElement("w", "body", WNs);

        // Cover Header
        WriteStyledParagraph(xw, SanitizeXml(courseTitle), fontSizeHalfPts: 34, bold: true, colorHex: "1D4ED8", spaceAfter: 80);
        WriteStyledParagraph(
            xw,
            $"Lab Record Export · {items.Count} Program(s) · Generated {DateTime.Now:dd MMM yyyy, hh:mm tt}",
            fontSizeHalfPts: 20, bold: false, colorHex: "64748B", spaceAfter: 240);

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var unitLabel = !string.IsNullOrWhiteSpace(item.TaskGroup) && item.TaskGroup != item.Title
                ? item.TaskGroup
                : item.SectionTitle;
            var metaParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(unitLabel)) metaParts.Add(unitLabel!);
            if (!string.IsNullOrWhiteSpace(item.FileName)) metaParts.Add($"File: {item.FileName}");
            if (!string.IsNullOrWhiteSpace(item.GradeText)) metaParts.Add($"Grade: {item.GradeText}");

            WriteStyledParagraph(
                xw,
                $"{i + 1}. {SanitizeXml(item.Title)}",
                fontSizeHalfPts: 28,
                bold: true,
                colorHex: "0F172A",
                spaceBefore: i == 0 ? 40 : 120,
                spaceAfter: 40);

            if (metaParts.Count > 0)
            {
                WriteStyledParagraph(
                    xw,
                    SanitizeXml(string.Join("   |   ", metaParts)),
                    fontSizeHalfPts: 19,
                    bold: true,
                    colorHex: "4F46E5",
                    spaceAfter: 100);
            }

            if (item.ModType == "quiz")
            {
                if (!string.IsNullOrWhiteSpace(item.DescriptionText))
                {
                    WriteStyledParagraph(xw, "Quiz Overview", fontSizeHalfPts: 21, bold: true, colorHex: "334155", spaceAfter: 40);
                    WriteMultilineParagraph(xw, item.DescriptionText!, monospace: false, fontSizeHalfPts: 21, colorHex: "1E293B", shaded: false);
                }

                var questions = item.QuizQuestions ?? [];
                if (questions.Count == 0)
                {
                    WriteStyledParagraph(xw, "No quiz questions loaded (open or start an attempt in Moodle first).", fontSizeHalfPts: 20, bold: false, colorHex: "64748B", spaceAfter: 60);
                }
                else
                {
                    foreach (var q in questions)
                    {
                        WriteStyledParagraph(xw, $"Q{SanitizeXml(q.Number)}. {SanitizeXml(q.QuestionText)}", fontSizeHalfPts: 22, bold: true, colorHex: "0F172A", spaceBefore: 100, spaceAfter: 40);
                        if (q.Options is { Count: > 0 })
                        {
                            WriteMultilineParagraph(xw, string.Join("\n", q.Options), monospace: false, fontSizeHalfPts: 20, colorHex: "334155", shaded: false);
                        }
                        if (!string.IsNullOrWhiteSpace(q.UserAnswer))
                        {
                            WriteStyledParagraph(xw, $"Your Answer: {SanitizeXml(q.UserAnswer!)}", fontSizeHalfPts: 20, bold: false, colorHex: "1D4ED8", spaceAfter: 20);
                        }
                        if (!string.IsNullOrWhiteSpace(q.CorrectAnswer))
                        {
                            WriteStyledParagraph(xw, $"Correct Answer: {SanitizeXml(q.CorrectAnswer!)}", fontSizeHalfPts: 20, bold: true, colorHex: "15803D", spaceAfter: 20);
                        }
                        if (!string.IsNullOrWhiteSpace(q.GeminiAnswer))
                        {
                            WriteStyledParagraph(xw, $"Gemini Answer: {SanitizeXml(q.GeminiAnswer!)}", fontSizeHalfPts: 20, bold: true, colorHex: "4F46E5", spaceAfter: 20);
                        }
                        if (!string.IsNullOrWhiteSpace(q.GeminiExplanation))
                        {
                            WriteMultilineParagraph(xw, $"Explanation: {q.GeminiExplanation}", monospace: false, fontSizeHalfPts: 19, colorHex: "475569", shaded: true);
                        }
                    }
                }
            }
            else
            {
                WriteStyledParagraph(xw, "Problem Statement", fontSizeHalfPts: 21, bold: true, colorHex: "334155", spaceAfter: 40);
                var desc = string.IsNullOrWhiteSpace(item.DescriptionText)
                    ? "(No description available)"
                    : item.DescriptionText!;
                WriteMultilineParagraph(xw, desc, monospace: false, fontSizeHalfPts: 21, colorHex: "1E293B", shaded: false);

                WriteStyledParagraph(xw, "Source Code", fontSizeHalfPts: 21, bold: true, colorHex: "334155", spaceBefore: 120, spaceAfter: 40);
                var code = string.IsNullOrWhiteSpace(item.Code)
                    ? "// No saved code or local draft found for this task."
                    : item.Code!;
                WriteMultilineParagraph(xw, code, monospace: true, fontSizeHalfPts: 19, colorHex: "0F172A", shaded: true);
            }

            if (i < items.Count - 1)
            {
                xw.WriteStartElement("w", "p", WNs);
                xw.WriteStartElement("w", "r", WNs);
                xw.WriteStartElement("w", "br", WNs);
                xw.WriteAttributeString("w", "type", WNs, "page");
                xw.WriteEndElement();
                xw.WriteEndElement();
                xw.WriteEndElement();
            }
        }

        // Page margins
        xw.WriteStartElement("w", "sectPr", WNs);
        xw.WriteStartElement("w", "pgMar", WNs);
        xw.WriteAttributeString("w", "top", WNs, "1080");
        xw.WriteAttributeString("w", "right", WNs, "1080");
        xw.WriteAttributeString("w", "bottom", WNs, "1080");
        xw.WriteAttributeString("w", "left", WNs, "1080");
        xw.WriteEndElement();
        xw.WriteEndElement();

        xw.WriteEndElement(); // w:body
        xw.WriteEndElement(); // w:document
        xw.WriteEndDocument();
        xw.Flush();
    }

    private static void WriteStyledParagraph(
        XmlWriter xw,
        string text,
        int fontSizeHalfPts,
        bool bold,
        string colorHex,
        int spaceBefore = 0,
        int spaceAfter = 80)
    {
        xw.WriteStartElement("w", "p", WNs);
        xw.WriteStartElement("w", "pPr", WNs);
        xw.WriteStartElement("w", "spacing", WNs);
        if (spaceBefore > 0) xw.WriteAttributeString("w", "before", WNs, spaceBefore.ToString());
        xw.WriteAttributeString("w", "after", WNs, spaceAfter.ToString());
        xw.WriteEndElement();
        xw.WriteEndElement();

        xw.WriteStartElement("w", "r", WNs);
        xw.WriteStartElement("w", "rPr", WNs);
        if (bold)
        {
            xw.WriteStartElement("w", "b", WNs);
            xw.WriteEndElement();
        }
        xw.WriteStartElement("w", "color", WNs);
        xw.WriteAttributeString("w", "val", WNs, colorHex);
        xw.WriteEndElement();
        xw.WriteStartElement("w", "sz", WNs);
        xw.WriteAttributeString("w", "val", WNs, fontSizeHalfPts.ToString());
        xw.WriteEndElement();
        xw.WriteStartElement("w", "szCs", WNs);
        xw.WriteAttributeString("w", "val", WNs, fontSizeHalfPts.ToString());
        xw.WriteEndElement();
        xw.WriteEndElement();

        xw.WriteStartElement("w", "t", WNs);
        xw.WriteAttributeString("xml", "space", null, "preserve");
        xw.WriteString(SanitizeXml(text));
        xw.WriteEndElement();

        xw.WriteEndElement();
        xw.WriteEndElement();
    }

    private static void WriteMultilineParagraph(
        XmlWriter xw,
        string rawText,
        bool monospace,
        int fontSizeHalfPts,
        string colorHex,
        bool shaded)
    {
        var lines = SanitizeXml(rawText).Replace("\r\n", "\n").Split('\n');
        xw.WriteStartElement("w", "p", WNs);
        xw.WriteStartElement("w", "pPr", WNs);

        if (shaded)
        {
            xw.WriteStartElement("w", "shd", WNs);
            xw.WriteAttributeString("w", "val", WNs, "clear");
            xw.WriteAttributeString("w", "color", WNs, "auto");
            xw.WriteAttributeString("w", "fill", WNs, "F1F5F9");
            xw.WriteEndElement();

            xw.WriteStartElement("w", "pBdr", WNs);
            xw.WriteStartElement("w", "left", WNs);
            xw.WriteAttributeString("w", "val", WNs, "single");
            xw.WriteAttributeString("w", "sz", WNs, "18");
            xw.WriteAttributeString("w", "space", WNs, "10");
            xw.WriteAttributeString("w", "color", WNs, "6366F1");
            xw.WriteEndElement();
            xw.WriteEndElement();

            xw.WriteStartElement("w", "ind", WNs);
            xw.WriteAttributeString("w", "left", WNs, "180");
            xw.WriteAttributeString("w", "right", WNs, "120");
            xw.WriteEndElement();
        }

        xw.WriteStartElement("w", "spacing", WNs);
        xw.WriteAttributeString("w", "before", WNs, "40");
        xw.WriteAttributeString("w", "after", WNs, "120");
        xw.WriteAttributeString("w", "line", WNs, monospace ? "240" : "270");
        xw.WriteAttributeString("w", "lineRule", WNs, "auto");
        xw.WriteEndElement();
        xw.WriteEndElement(); // w:pPr

        for (int i = 0; i < lines.Length; i++)
        {
            xw.WriteStartElement("w", "r", WNs);
            xw.WriteStartElement("w", "rPr", WNs);
            if (monospace)
            {
                xw.WriteStartElement("w", "rFonts", WNs);
                xw.WriteAttributeString("w", "ascii", WNs, "Consolas");
                xw.WriteAttributeString("w", "hAnsi", WNs, "Consolas");
                xw.WriteAttributeString("w", "cs", WNs, "Consolas");
                xw.WriteEndElement();
            }
            xw.WriteStartElement("w", "color", WNs);
            xw.WriteAttributeString("w", "val", WNs, colorHex);
            xw.WriteEndElement();
            xw.WriteStartElement("w", "sz", WNs);
            xw.WriteAttributeString("w", "val", WNs, fontSizeHalfPts.ToString());
            xw.WriteEndElement();
            xw.WriteStartElement("w", "szCs", WNs);
            xw.WriteAttributeString("w", "val", WNs, fontSizeHalfPts.ToString());
            xw.WriteEndElement();
            xw.WriteEndElement();

            xw.WriteStartElement("w", "t", WNs);
            xw.WriteAttributeString("xml", "space", null, "preserve");
            xw.WriteString(lines[i]);
            xw.WriteEndElement();

            if (i < lines.Length - 1)
            {
                xw.WriteStartElement("w", "br", WNs);
                xw.WriteEndElement();
            }
            xw.WriteEndElement(); // w:r
        }

        xw.WriteEndElement(); // w:p
    }

    private static string SanitizeXml(string input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            if (XmlConvert.IsXmlChar(ch))
                sb.Append(ch);
        }
        return sb.ToString();
    }
}
