using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace FypTracker.Services
{
    public record ExtractedDocument(string Title, string Description, bool FoundAbstract = false);

    // Raw text + whether OCR was used, or the file was scanned but OCR was not available
    public record RawText(string Text, bool UsedOcr, bool ScannedButNoOcr);

    // Ready-made result returned to the controller. Message: an error when Ok=false, a note when Ok=true.
    public record FileExtractionResult(bool Ok, string Title, string Description, string Message);

    // Extracts text from an uploaded file (PDF, DOCX, TXT) and produces a Title + Description.
    // Used by both the student page and the admin form.
    public static class DocumentTextExtractor
    {
        private const int MaxPdfPages = 30;            // avoid wasting time on a very large PDF
        private const int MaxOcrPages = 8;             // OCR is slow, so fewer pages
        private const int MinLettersForTextLayer = 80; // fewer letters than this = the PDF has no real text (it is a scan)
        private const long MaxXmlBytes = 20 * 1024 * 1024;
        private const long MaxFileBytes = 5 * 1024 * 1024;
        private const int MaxTitleLength = 150;
        private const int MaxDescriptionLength = 3000;
        private const int TitleSearchLines = 25;       // the title is searched for in this many leading lines

        // ---------- Lines to remove from the title (cover-page junk) ----------
        // You can change this list to suit your needs.

        // A line containing these words is ALWAYS junk (university name, certificate, etc.)
        private static readonly Regex StrongJunk = new(
            @"\b(universit\w*|department|faculty|institute|college|campus|numl|thesis|dissertation|certificate|" +
            @"declaration|acknowledg\w*|approval|approved|submitted|supervis\w*|abstract|contents|prepared|dedication)\b" +
            @"|\b(bachelor|master)s?\s+(of|in)\b|\bfinal\s+year\b|\bpartial\s+fulfil\w*|\bsession\s*[:\-]?\s*\d{4}" +
            @"|\broll\s*(no|number)\b|\breg(istration)?\.?\s*(no|number)\b|\b(19|20)\d{2}\s*[-–/]\s*(19|20)?\d{2}\b" +
            @"|^\s*(by|name|names|id|students?|members?|group|team|date|advisor|co-?supervisor|roll|reg)\s*[:\-]|^\s*(table|list)\s+of\b" +
            @"|^\s*date\s*[:\-]?\s*\d|\b\d{1,2}(st|nd|rd|th)?\s+(jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)[a-z]*\.?,?\s+(19|20)\d{2}\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Lines made ONLY of words like "Project Report" / "Proposal" / "Documentation".
        // A real title such as "Parking Report Generator" does not match (it contains other words).
        private static readonly Regex WeakJunk = new(
            @"^\s*(a\s+|the\s+)?(project\s+|fyp\s+)?(report|proposal|documentation|document|synopsis|project)(\s+(report|proposal|documentation|document))?\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Headings such as "1. Introduction", "Chapter 1", "Keywords: ..." are not titles
        private static readonly Regex HeadingLine = new(
            @"^\s*((chapter|section)\s*\w+|(\d+\.?\s+)?introduction|key\s*words?\s*[:\-].*|index\s+terms.*)\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // A line like "FINAL YEAR PROJECT REPORT". On a cover page the real title usually comes AFTER it.
        private static readonly Regex ReportMarker = new(
            @"^\s*(a\s+|the\s+)?((final\s+year|fyp)\s+)?(project\s+)?(report|thesis|dissertation|proposal|synopsis)\s*$" +
            @"|^\s*(final\s+year|fyp)\s+project(\s+(report|proposal|thesis))?\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // A line like "Title: Smart Parking System"
        private static readonly Regex TitleLabel = new(
            @"^(project\s+)?title\s*[:\-–—]\s*(.+)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // ---------- Running headers / footers (repeat on every page of a PDF) ----------

        // "Mehngai Alert - Project Proposal | Page 1": the "| Page 1" part is a page marker
        private static readonly Regex PageSuffix = new(
            @"\s*\|\s*page\b.*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // A line that is only "Page 3" or "Page 3 of 10"
        private static readonly Regex PageOnly = new(
            @"^\W*page\s*\d+(\s*(of|/)\s*\d+)?\W*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // "AI Lab - Semester Project Proposal": a course header line, not a title
        private static readonly Regex CourseHeader = new(
            @"^(?=.{0,80}$).*\b(semester|course)\s+project\s+(proposal|report)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // "Mehngai Alert - Project Proposal" -> "Mehngai Alert" (a document type after a dash is not part of the title)
        private static readonly Regex DocTypeSuffix = new(
            @"\s*[–—\-:]\s*(a\s+|the\s+)?((final\s+year|fyp|semester|course)\s+)?(project\s+)?(proposal|report|documentation|synopsis)\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // ---------- Rules for finding the abstract ----------

        // "Abstract", "ABSTRACT:", "Abstract - text..." or "Executive Summary"
        private static readonly Regex AbstractHeading = new(
            @"^\s*(abstract|executive\s+summary)\b[\s.:\-–—]*(.*)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // The abstract ends here
        private static readonly Regex AbstractEnd = new(
            @"^\s*(key\s*words?|index\s+terms|table\s+of\s+contents|contents|acknowledg\w*|dedication|" +
            @"list\s+of\s+\w+|chapter\s*(1|one|i)\b|1\.?\s+introduction|introduction)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // "Abstract ........ iii" (a table-of-contents line) is not an abstract
        private static readonly Regex PageNumberOnly = new(
            @"^(\d{1,3}|[ivxlc]{1,6})$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly HashSet<string> ConnectorWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "of", "for", "and", "in", "on", "using", "with", "to", "the", "a", "an", "by", "based", "via", "&", "at", "from"
        };

        // =====================================================================
        // 0. File validation (size, type)
        // =====================================================================
        public static string? Validate(IFormFile? file)
        {
            if (file == null)
            {
                return "Please choose a file.";
            }

            var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (extension is not (".pdf" or ".docx" or ".txt"))
            {
                return "Only PDF, Word (.docx) or text (.txt) files are allowed.";
            }

            if (file.Length == 0)
            {
                return "The file is empty.";
            }

            if (file.Length > MaxFileBytes)
            {
                return "The file is too big. Maximum size is 5 MB.";
            }

            return null;
        }

        // =====================================================================
        // 1. Single call: file -> Title + Description (+ clear message)
        // =====================================================================
        public static async Task<FileExtractionResult> ExtractAsync(IFormFile file, OcrService? ocr, string manualHint)
        {
            var raw = await ReadTextAsync(file, ocr);

            if (LetterCount(raw.Text) < 20)
            {
                string message;

                if (raw.ScannedButNoOcr)
                {
                    message = "This PDF is a scanned picture and OCR (text reading from pictures) is not set up on the server. " + manualHint;
                }
                else if (raw.UsedOcr)
                {
                    message = "We tried to read this scan with OCR but found no readable text. Try a clearer, straight scan. " + manualHint;
                }
                else
                {
                    message = "No readable text was found in this file. " + manualHint;
                }

                return new FileExtractionResult(false, string.Empty, string.Empty, message);
            }

            var document = Split(raw.Text, file.FileName);

            if (string.IsNullOrWhiteSpace(document.Description))
            {
                return new FileExtractionResult(false, string.Empty, string.Empty,
                    "No readable text was found in this file. " + manualHint);
            }

            var note = new StringBuilder();

            if (raw.UsedOcr)
            {
                note.Append("This file was a scan, so we read it with OCR. OCR can make spelling mistakes. ");
            }

            note.Append(document.FoundAbstract
                ? "We found the Abstract and used it as the description. Please check the title and description."
                : "We could not find an Abstract heading, so we used the first text of the file. Please check the title and description.");

            return new FileExtractionResult(true, document.Title, document.Description, note.ToString());
        }

        // =====================================================================
        // 2. Raw text from the file
        // =====================================================================
        public static async Task<RawText> ReadTextAsync(IFormFile file, OcrService? ocr = null)
        {
            var extension = Path.GetExtension(file.FileName).ToLowerInvariant();

            // Copy into memory: the PDF reader needs seekable data
            using var memory = new MemoryStream();
            await file.CopyToAsync(memory);
            var bytes = memory.ToArray();

            switch (extension)
            {
                case ".pdf":
                    return await ReadPdfAsync(bytes, ocr);
                case ".docx":
                    return new RawText(ReadDocx(new MemoryStream(bytes)), false, false);
                case ".txt":
                    return new RawText(ReadTxt(new MemoryStream(bytes)), false, false);
                default:
                    throw new NotSupportedException("Unsupported file type.");
            }
        }

        // =====================================================================
        // 3. Raw text -> Title + Description
        // =====================================================================
        public static ExtractedDocument Split(string rawText, string fileName)
        {
            var lines = rawText
                .Replace("\r", string.Empty)
                .Split('\n')
                .Select(line => Regex.Replace(line, @"\s+", " ").Trim())
                .Select(CleanLine)
                .Where(line => line.Length > 0)
                .ToList();

            if (lines.Count == 0)
            {
                return new ExtractedDocument(TitleFromFileName(fileName), string.Empty);
            }

            // --- Title ---
            var (foundTitle, titleIndex) = FindTitle(lines);
            var title = foundTitle ?? TitleFromFileName(fileName);

            // --- Description: look for the "Abstract" first ---
            var abstractText = FindAbstract(lines);
            if (abstractText != null)
            {
                return new ExtractedDocument(title, Cut(abstractText, MaxDescriptionLength), true);
            }

            // --- No abstract found: use the text after the title, minus cover-page junk ---
            var after = lines.Skip(titleIndex + 1)
                .Where(line => !IsJunkLine(line) && !line.Equals(title, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var description = string.Join(" ", after);

            if (description.Length < 50)
            {
                description = string.Join(" ", lines.Where(line => !IsJunkLine(line)));
            }

            if (description.Length < 50)
            {
                description = string.Join(" ", lines);
            }

            return new ExtractedDocument(title, Cut(description, MaxDescriptionLength));
        }

        // ---------- title ----------

        // (title, its line number). If not found, (null, -1).
        private static (string? Title, int Index) FindTitle(List<string> lines)
        {
            int limit = Math.Min(lines.Count, TitleSearchLines);

            // 1. If "Title: ..." is present, it is the most reliable
            for (int i = 0; i < limit; i++)
            {
                var label = TitleLabel.Match(lines[i]);
                if (label.Success && IsTitleLike(label.Groups[2].Value, 1))
                {
                    return Extend(lines, i, label.Groups[2].Value.Trim());
                }
            }

            // 2. Cover page: the university name (often split across 2 lines) comes before "FINAL YEAR PROJECT REPORT".
            //    So we start searching after that line.
            int start = 0;
            for (int i = 0; i < limit; i++)
            {
                if (!ReportMarker.IsMatch(lines[i]))
                {
                    continue;
                }

                if (lines.Take(i).Any(line => StrongJunk.IsMatch(line)))
                {
                    start = i + 1;
                }

                break;
            }

            var found = FindFrom(lines, start, limit);
            if (found.Title == null && start > 0)
            {
                found = FindFrom(lines, 0, limit);   // if nothing is found after the marker, search from the start
            }

            return found;
        }

        // The first line that looks like a title and is not cover-page junk
        private static (string? Title, int Index) FindFrom(List<string> lines, int from, int limit)
        {
            for (int i = from; i < limit; i++)
            {
                var line = lines[i];

                if (IsTitleLike(line) && !IsJunkLine(line))
                {
                    return Extend(lines, i, line);
                }
            }

            return (null, -1);
        }

        // A long title often breaks across 2-3 lines in a PDF: join the following lines too (only when confident)
        private static (string? Title, int Index) Extend(List<string> lines, int index, string first)
        {
            string title = first;
            int last = index;

            for (int step = 0; step < 2 && last + 1 < lines.Count; step++)
            {
                var next = lines[last + 1];

                bool endsWithConnector = ConnectorWords.Contains(title.Split(' ').Last());
                bool nextStartsLower = char.IsLower(next[0]);
                bool lineWasFull = title.Length >= 30 && next.Split(' ').Length <= 6;

                if ((endsWithConnector || nextStartsLower || lineWasFull)
                    && IsTitleLike(next, 1) && !IsJunkLine(next)
                    && title.Length + 1 + next.Length <= MaxTitleLength)
                {
                    title += " " + next;
                    last++;
                }
                else
                {
                    break;
                }
            }

            return (Tidy(title, forceTitleCase: IsAllCaps(first)), last);
        }

        private static bool IsTitleLike(string line, int minWords = 2)
        {
            int words = line.Split(' ').Length;

            return line.Length >= 5
                   && line.Length <= MaxTitleLength
                   && words >= minWords
                   && words <= 20
                   && !line.EndsWith('.')
                   && line.Count(char.IsLetter) >= 4
                   && !PageNumberOnly.IsMatch(line);
        }

        private static bool IsJunkLine(string line)
        {
            return StrongJunk.IsMatch(line) || WeakJunk.IsMatch(line) || HeadingLine.IsMatch(line);
        }

        private static bool IsAllCaps(string text)
        {
            return text.Any(char.IsLetter) && text == text.ToUpperInvariant();
        }

        // Convert an ALL-CAPS title to Title Case: "SMART PARKING" -> "Smart Parking"
        private static string Tidy(string title, bool forceTitleCase = false)
        {
            title = title.Trim().Trim('"', '“', '”');

            if (forceTitleCase || IsAllCaps(title))
            {
                title = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(title.ToLowerInvariant());
            }

            return Cut(title, MaxTitleLength);
        }

        // ---------- abstract ----------

        private static string? FindAbstract(List<string> lines)
        {
            for (int i = 0; i < lines.Count; i++)
            {
                var heading = AbstractHeading.Match(lines[i]);
                if (!heading.Success)
                {
                    continue;
                }

                var inline = heading.Groups[2].Value.Trim();

                // "Abstract ..... iii" is a table-of-contents line, not the real abstract
                if (PageNumberOnly.IsMatch(inline))
                {
                    continue;
                }

                var parts = new List<string>();
                if (inline.Length > 0)
                {
                    parts.Add(inline);
                }

                int total = inline.Length;

                for (int j = i + 1; j < lines.Count; j++)
                {
                    if (AbstractEnd.IsMatch(lines[j]))
                    {
                        break;
                    }

                    parts.Add(lines[j]);
                    total += lines[j].Length + 1;

                    if (total > MaxDescriptionLength)
                    {
                        break;
                    }
                }

                var text = string.Join(" ", parts).Trim();

                // If it is this short it is not the real abstract; look for the next "Abstract"
                if (text.Length >= 80)
                {
                    return text;
                }
            }

            return null;
        }

        // ---------- readers ----------

        private static async Task<RawText> ReadPdfAsync(byte[] bytes, OcrService? ocr)
        {
            var layerText = ReadPdfTextLayer(bytes);

            // The PDF contains real text
            if (LetterCount(layerText) >= MinLettersForTextLayer)
            {
                return new RawText(layerText, false, false);
            }

            // No text (scan / CamScanner): try OCR
            if (ocr == null || !ocr.IsAvailable)
            {
                return new RawText(layerText, false, true);
            }

            var ocrText = await ocr.ReadScannedPdfAsync(bytes, MaxOcrPages);
            return new RawText(layerText + "\n" + ocrText, true, false);
        }

        private static string ReadPdfTextLayer(byte[] bytes)
        {
            var text = new StringBuilder();

            using var pdf = PdfDocument.Open(bytes);
            foreach (var page in pdf.GetPages().Take(MaxPdfPages))
            {
                text.AppendLine(ContentOrderTextExtractor.GetText(page));

                if (text.Length > 20000)
                {
                    break;   // the description limit is 3000, so this is enough
                }
            }

            return text.ToString();
        }

        private static string ReadDocx(Stream stream)
        {
            // .docx is really a zip file. The text is in word/document.xml.
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            var entry = zip.GetEntry("word/document.xml")
                        ?? throw new InvalidDataException("This is not a valid .docx file.");

            if (entry.Length > MaxXmlBytes)
            {
                throw new InvalidDataException("The document is too large to read.");
            }

            XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

            using var xmlStream = entry.Open();
            var document = XDocument.Load(xmlStream);

            var text = new StringBuilder();

            foreach (var paragraph in document.Descendants(w + "p"))
            {
                foreach (var node in paragraph.Descendants())
                {
                    if (node.Name == w + "t") text.Append(node.Value);
                    else if (node.Name == w + "tab" || node.Name == w + "br") text.Append(' ');
                }

                text.AppendLine();
            }

            return text.ToString();
        }

        private static string ReadTxt(Stream stream)
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }

        // Removes page markers and document-type suffixes from one line. Returns "" if the whole line is junk.
        private static string CleanLine(string line)
        {
            line = PageSuffix.Replace(line, string.Empty).Trim();

            if (line.Length == 0 || PageOnly.IsMatch(line) || CourseHeader.IsMatch(line))
            {
                return string.Empty;
            }

            var stripped = DocTypeSuffix.Replace(line, string.Empty).Trim();
            return stripped.Length >= 3 ? stripped : line;
        }

        // ---------- helpers ----------

        private static int LetterCount(string? text)
        {
            return string.IsNullOrEmpty(text) ? 0 : text.Count(char.IsLetter);
        }

        private static string TitleFromFileName(string fileName)
        {
            var name = Path.GetFileNameWithoutExtension(fileName);
            name = Regex.Replace(name, @"[_\-]+", " ").Trim();
            name = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(name);
            name = Cut(name, MaxTitleLength);

            return name.Length >= 5 ? name : "Untitled project";
        }

        private static string Cut(string value, int maxLength)
        {
            if (value.Length <= maxLength)
            {
                return value;
            }

            var cut = value[..maxLength];
            var lastSpace = cut.LastIndexOf(' ');
            return (lastSpace > maxLength / 2 ? cut[..lastSpace] : cut).Trim();
        }
    }
}