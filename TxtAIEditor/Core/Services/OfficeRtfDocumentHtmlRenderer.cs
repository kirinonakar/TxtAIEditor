using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using static TxtAIEditor.Core.Services.OfficeDocumentHtmlRendererUtilities;
using static TxtAIEditor.Core.Services.OfficeHtmlEncoder;

namespace TxtAIEditor.Core.Services
{
    /// <summary>
    /// Renders RTF (Rich Text Format) documents as HTML so they open in the same read-only
    /// document viewer as DOCX files. The parser keeps paragraph formatting (alignment,
    /// indents, spacing, list markers, tables) and character formatting (font, size, bold,
    /// italic, underline, colors, super/subscript) instead of showing the raw RTF source.
    /// </summary>
    internal static class OfficeRtfDocumentHtmlRenderer
    {
        private const int MaxPictureBytes = 15_000_000;
        private static readonly Regex FontFamilyPattern = new Regex(@"^[\p{L}\p{M}\p{N} ._+\-]{1,128}$", RegexOptions.Compiled);
        private static readonly ConcurrentDictionary<int, Encoding> EncodingCache = new ConcurrentDictionary<int, Encoding>();

        public static Task<string> BuildAsync(string filePath, Func<string, string, string> getString)
        {
            return Task.Run(() =>
            {
                RtfDocument document;
                try
                {
                    document = RtfReader.Read(filePath);
                }
                catch (Exception ex) when (ex is IOException || ex is InvalidDataException ||
                    ex is NotSupportedException || ex is UnauthorizedAccessException || ex is ArgumentException)
                {
                    System.Diagnostics.Debug.WriteLine($"Failed to read the RTF document {filePath}: {ex.Message}");
                    return BuildErrorHtml(getString("OfficeViewerRtfReadError", "Could not read the RTF document."));
                }

                return BuildHtml(document, Path.GetFileName(filePath), getString);
            });
        }

        /// <summary>
        /// Reads the document text of an RTF file for folder search and AI text extraction.
        /// </summary>
        public static string ExtractPlainText(string filePath)
        {
            RtfDocument document = RtfReader.Read(filePath);
            var builder = new StringBuilder();
            AppendPlainText(builder, document.Blocks);
            return builder.ToString().TrimEnd();
        }

        private static string BuildHtml(RtfDocument document, string title, Func<string, string, string> getString)
        {
            if (document.Blocks.Count == 0)
            {
                return BuildErrorHtml(getString("OfficeViewerNoContent", "No content to display."));
            }

            var content = new StringBuilder();
            foreach (RtfBlock block in document.Blocks)
            {
                content.Append(block switch
                {
                    RtfParagraph paragraph => RenderParagraph(paragraph, document),
                    RtfTable table => RenderTable(table, document),
                    _ => PageBreakHtml
                });
            }

            return BuildDocumentHtml(
                title,
                content.ToString(),
                pageWidth: document.PageWidth,
                pagePadding: document.PagePadding,
                pageHeight: document.PageHeight);
        }

        private static string RenderParagraph(RtfParagraph paragraph, RtfDocument document)
        {
            var styles = new List<string>();
            RtfParagraphFormat format = paragraph.Format;
            if (format.Alignment.Length > 0)
            {
                styles.Add("text-align:" + format.Alignment);
            }

            if (format.LeftIndent != 0)
            {
                styles.Add("margin-left:" + TwipsToCss(format.LeftIndent));
            }

            if (format.RightIndent != 0)
            {
                styles.Add("margin-right:" + TwipsToCss(format.RightIndent));
            }

            if (format.FirstLineIndent != 0)
            {
                styles.Add("text-indent:" + TwipsToCss(format.FirstLineIndent));
            }

            if (format.SpaceBefore != 0)
            {
                styles.Add("margin-top:" + TwipsToCss(format.SpaceBefore));
            }

            if (format.SpaceAfter != 0)
            {
                styles.Add("margin-bottom:" + TwipsToCss(format.SpaceAfter));
            }

            if (format.LineSpacing > 0)
            {
                styles.Add("line-height:" + (format.LineSpacingMultiple != 0
                    ? (format.LineSpacing / 240.0).ToString("0.###", CultureInfo.InvariantCulture)
                    : TwipsToCss(format.LineSpacing)));
            }

            var builder = new StringBuilder();
            if (!string.IsNullOrEmpty(paragraph.Marker))
            {
                builder.Append("<span class=\"word-list-marker\" style=\"white-space:pre\">")
                    .Append(Html(paragraph.Marker))
                    .Append("</span>");
            }

            foreach (RtfInline inline in paragraph.Inlines)
            {
                AppendInlineHtml(builder, inline, document);
            }

            string styleAttribute = styles.Count == 0
                ? string.Empty
                : " style=\"" + Html(string.Join(';', styles)) + "\"";
            bool empty = builder.Length == 0 || (paragraph.Marker == null && paragraph.Inlines.Count == 0);
            return "<p class=\"doc-paragraph" + (empty ? " empty-paragraph" : string.Empty) + "\"" +
                styleAttribute + ">" + (empty ? string.Empty : builder.ToString()) + "</p>";
        }

        private static void AppendInlineHtml(StringBuilder builder, RtfInline inline, RtfDocument document)
        {
            if (inline.Format.Hidden)
            {
                return;
            }

            if (!string.IsNullOrEmpty(inline.ImageDataUri))
            {
                builder.Append("<span class=\"doc-image\"><img src=\"")
                    .Append(Html(inline.ImageDataUri))
                    .Append("\" alt=\"\"");
                if (!string.IsNullOrWhiteSpace(inline.ImageStyle))
                {
                    builder.Append(" style=\"").Append(Html(inline.ImageStyle)).Append('"');
                }

                builder.Append("></span>");
                return;
            }

            string style = BuildRunStyle(inline.Format, document);
            if (style.Length == 0)
            {
                AppendText(builder, inline.Text);
                return;
            }

            builder.Append("<span style=\"").Append(Html(style)).Append("\">");
            AppendText(builder, inline.Text);
            builder.Append("</span>");
        }

        private static void AppendText(StringBuilder builder, string text)
        {
            int start = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] != '\n')
                {
                    continue;
                }

                builder.Append(Html(text.Substring(start, i - start))).Append("<br>");
                start = i + 1;
            }

            if (start < text.Length)
            {
                builder.Append(Html(text.Substring(start)));
            }
        }

        private static string BuildRunStyle(RtfRunFormat format, RtfDocument document)
        {
            var styles = new List<string>();
            string? fontFamily = ResolveFontFamily(format.FontIndex, document);
            if (fontFamily != null)
            {
                styles.Add("font-family:" + fontFamily + ",serif");
            }

            if (format.FontSizeHalfPoints > 0)
            {
                styles.Add("font-size:" +
                    (format.FontSizeHalfPoints / 2.0).ToString("0.###", CultureInfo.InvariantCulture) + "pt");
            }

            if (format.Bold)
            {
                styles.Add("font-weight:700");
            }

            if (format.Italic)
            {
                styles.Add("font-style:italic");
            }

            var decorations = new List<string>();
            if (format.Underline)
            {
                decorations.Add("underline");
            }

            if (format.Strike)
            {
                decorations.Add("line-through");
            }

            if (decorations.Count > 0)
            {
                styles.Add("text-decoration:" + string.Join(' ', decorations));
            }

            if (format.SuperScript)
            {
                styles.Add("vertical-align:super;font-size:smaller");
            }
            else if (format.SubScript)
            {
                styles.Add("vertical-align:sub;font-size:smaller");
            }

            if (format.SmallCaps)
            {
                styles.Add("font-variant:small-caps");
            }

            if (format.AllCaps)
            {
                styles.Add("text-transform:uppercase");
            }

            string? color = ColorAt(format.ColorIndex, document);
            if (color != null)
            {
                styles.Add("color:" + color);
            }

            string? highlight = ColorAt(format.HighlightIndex, document);
            if (highlight != null)
            {
                styles.Add("background-color:" + highlight);
            }

            return string.Join(';', styles);
        }

        private static string? ResolveFontFamily(int fontIndex, RtfDocument document)
        {
            string name = fontIndex >= 0 && fontIndex < document.FontNames.Count
                ? document.FontNames[fontIndex]
                : string.Empty;
            if (name.Length == 0)
            {
                // Korean RTF files often rely on the font charset instead of a usable family name.
                if (fontIndex >= 0 && document.FontCharSets.TryGetValue(fontIndex, out int charset) && charset == 129)
                {
                    return "'Malgun Gothic'";
                }

                return null;
            }

            return FontFamilyPattern.IsMatch(name) ? "'" + name + "'" : null;
        }

        private static string? ColorAt(int index, RtfDocument document)
        {
            return index >= 0 && index < document.Colors.Count && document.Colors[index].Length > 0
                ? document.Colors[index]
                : null;
        }

        private static string RenderTable(RtfTable table, RtfDocument document)
        {
            var builder = new StringBuilder("<div class=\"doc-table-wrap\"><table class=\"doc-table rtf-table\"><tbody>");
            foreach (RtfTableRow row in table.Rows)
            {
                builder.Append("<tr>");
                int totalWidth = row.Cells.Sum(cell => cell.WidthTwips);
                foreach (RtfTableCell cell in row.Cells)
                {
                    var styles = new List<string>();
                    if (totalWidth > 0 && cell.WidthTwips > 0)
                    {
                        styles.Add("width:" +
                            (cell.WidthTwips * 100.0 / totalWidth).ToString("0.##", CultureInfo.InvariantCulture) + "%");
                    }

                    if (cell.HasBorder)
                    {
                        styles.Add("border:1px solid var(--line)");
                    }

                    if (!string.IsNullOrEmpty(cell.ShadingColor))
                    {
                        styles.Add("background-color:" + cell.ShadingColor);
                    }

                    builder.Append("<td");
                    if (styles.Count > 0)
                    {
                        builder.Append(" style=\"").Append(Html(string.Join(';', styles))).Append('"');
                    }

                    builder.Append('>');
                    foreach (RtfParagraph paragraph in cell.Paragraphs)
                    {
                        builder.Append(RenderParagraph(paragraph, document));
                    }

                    builder.Append("</td>");
                }

                builder.Append("</tr>");
            }

            builder.Append("</tbody></table></div>");
            return builder.ToString();
        }

        private static void AppendPlainText(StringBuilder builder, IEnumerable<RtfBlock> blocks)
        {
            foreach (RtfBlock block in blocks)
            {
                switch (block)
                {
                    case RtfParagraph paragraph:
                        AppendParagraphText(builder, paragraph);
                        builder.Append('\n');
                        break;
                    case RtfTable table:
                        foreach (RtfTableRow row in table.Rows)
                        {
                            bool first = true;
                            foreach (RtfTableCell cell in row.Cells)
                            {
                                if (!first)
                                {
                                    builder.Append('\t');
                                }

                                first = false;
                                foreach (RtfParagraph paragraph in cell.Paragraphs)
                                {
                                    AppendParagraphText(builder, paragraph);
                                }
                            }

                            builder.Append('\n');
                        }

                        break;
                }
            }
        }

        private static void AppendParagraphText(StringBuilder builder, RtfParagraph paragraph)
        {
            if (!string.IsNullOrEmpty(paragraph.Marker))
            {
                builder.Append(paragraph.Marker);
            }

            foreach (RtfInline inline in paragraph.Inlines)
            {
                if (inline.Format.Hidden || !string.IsNullOrEmpty(inline.ImageDataUri))
                {
                    continue;
                }

                builder.Append(inline.Text.Replace('\n', ' '));
            }
        }

        private static string TwipsToCss(int twips)
        {
            return (twips / 20.0).ToString("0.###", CultureInfo.InvariantCulture) + "pt";
        }

        private static Encoding GetCodePage(int codePage)
        {
            return EncodingCache.GetOrAdd(codePage, static value =>
            {
                try
                {
                    Encoding? encoding = CodePagesEncodingProvider.Instance.GetEncoding(value);
                    if (encoding != null)
                    {
                        return encoding;
                    }
                }
                catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException)
                {
                    System.Diagnostics.Debug.WriteLine($"Unsupported RTF code page {value}: {ex.Message}");
                }

                return CodePagesEncodingProvider.Instance.GetEncoding(1252) ?? Encoding.Latin1;
            });
        }

        private static int CharsetToCodePage(int charset)
        {
            return charset switch
            {
                128 => 932,
                129 => 949,
                134 => 936,
                136 => 950,
                161 => 1253,
                162 => 1254,
                163 => 1258,
                177 => 1255,
                178 => 1256,
                186 => 1257,
                204 => 1251,
                222 => 874,
                238 => 1250,
                _ => 0
            };
        }

        private enum RtfDestination
        {
            None,
            FontTable,
            ColorTable,
            Picture
        }

        private abstract class RtfBlock
        {
        }

        private sealed class RtfPageBreak : RtfBlock
        {
            public static readonly RtfPageBreak Instance = new RtfPageBreak();
        }

        private sealed class RtfParagraph : RtfBlock
        {
            public RtfParagraph(RtfParagraphFormat format, string? marker, IReadOnlyList<RtfInline> inlines)
            {
                Format = format;
                Marker = marker;
                Inlines = inlines;
            }

            public RtfParagraphFormat Format { get; }

            public string? Marker { get; }

            public IReadOnlyList<RtfInline> Inlines { get; }
        }

        private sealed class RtfTable : RtfBlock
        {
            public List<RtfTableRow> Rows { get; } = new List<RtfTableRow>();
        }

        private sealed class RtfTableRow
        {
            public List<RtfTableCell> Cells { get; } = new List<RtfTableCell>();
        }

        private sealed class RtfTableCell
        {
            public List<RtfParagraph> Paragraphs { get; } = new List<RtfParagraph>();

            public int WidthTwips { get; set; }

            public bool HasBorder { get; set; }

            public string? ShadingColor { get; set; }
        }

        private sealed class RtfInline
        {
            public RtfInline(RtfRunFormat format, string text)
            {
                Format = format;
                Text = text;
            }

            private RtfInline(RtfRunFormat format, string imageDataUri, string? imageStyle)
            {
                Format = format;
                ImageDataUri = imageDataUri;
                ImageStyle = imageStyle;
            }

            public RtfRunFormat Format { get; }

            public string Text { get; } = string.Empty;

            public string? ImageDataUri { get; }

            public string? ImageStyle { get; }

            public static RtfInline CreateImage(RtfRunFormat format, string imageDataUri, string? imageStyle) =>
                new RtfInline(format, imageDataUri, imageStyle);
        }

        private sealed class RtfRunFormat
        {
            public bool Bold { get; set; }

            public bool Italic { get; set; }

            public bool Underline { get; set; }

            public bool Strike { get; set; }

            public bool SuperScript { get; set; }

            public bool SubScript { get; set; }

            public bool AllCaps { get; set; }

            public bool SmallCaps { get; set; }

            public bool Hidden { get; set; }

            public int FontIndex { get; set; } = -1;

            public int FontSizeHalfPoints { get; set; }

            public int ColorIndex { get; set; } = -1;

            public int HighlightIndex { get; set; } = -1;

            public RtfRunFormat Clone() => (RtfRunFormat)MemberwiseClone();

            public void Reset()
            {
                Bold = false;
                Italic = false;
                Underline = false;
                Strike = false;
                SuperScript = false;
                SubScript = false;
                AllCaps = false;
                SmallCaps = false;
                Hidden = false;
                FontIndex = -1;
                FontSizeHalfPoints = 0;
                ColorIndex = -1;
                HighlightIndex = -1;
            }
        }

        private sealed class RtfParagraphFormat
        {
            public string Alignment { get; set; } = string.Empty;

            public int LeftIndent { get; set; }

            public int RightIndent { get; set; }

            public int FirstLineIndent { get; set; }

            public int SpaceBefore { get; set; }

            public int SpaceAfter { get; set; }

            public int LineSpacing { get; set; }

            public int LineSpacingMultiple { get; set; }

            public bool InTable { get; set; }

            public RtfParagraphFormat Clone() => (RtfParagraphFormat)MemberwiseClone();

            public void Reset()
            {
                Alignment = string.Empty;
                LeftIndent = 0;
                RightIndent = 0;
                FirstLineIndent = 0;
                SpaceBefore = 0;
                SpaceAfter = 0;
                LineSpacing = 0;
                LineSpacingMultiple = 0;
                InTable = false;
            }
        }

        private sealed class RtfDocument
        {
            public RtfDocument(
                List<RtfBlock> blocks,
                List<string> fontNames,
                Dictionary<int, int> fontCharSets,
                List<string> colors,
                string? pageWidth,
                string? pagePadding,
                string? pageHeight)
            {
                Blocks = blocks;
                FontNames = fontNames;
                FontCharSets = fontCharSets;
                Colors = colors;
                PageWidth = pageWidth;
                PagePadding = pagePadding;
                PageHeight = pageHeight;
            }

            public List<RtfBlock> Blocks { get; }

            public List<string> FontNames { get; }

            public Dictionary<int, int> FontCharSets { get; }

            public List<string> Colors { get; }

            public string? PageWidth { get; }

            public string? PagePadding { get; }

            public string? PageHeight { get; }
        }

        private sealed class RtfGroupFrame
        {
            public bool ParentSkip { get; set; }

            public RtfDestination ParentDestination { get; set; }

            public int ParentUcSkip { get; set; } = 1;

            public RtfRunFormat Run { get; set; } = new RtfRunFormat();

            public RtfParagraphFormat Paragraph { get; set; } = new RtfParagraphFormat();

            public bool IgnorePending { get; set; }

            public StringBuilder? ParentCapture { get; set; }

            public StringBuilder? ParentPicture { get; set; }

            public StringBuilder? OwnCapture { get; set; }

            public StringBuilder? OwnPicture { get; set; }
        }

        private sealed class RtfReader
        {
            private readonly byte[] _data;
            private readonly Stack<RtfGroupFrame> _frames = new Stack<RtfGroupFrame>();
            private readonly List<RtfBlock> _blocks = new List<RtfBlock>();
            private readonly List<RtfInline> _inlines = new List<RtfInline>();
            private readonly List<byte> _textBytes = new List<byte>();
            private readonly StringBuilder _text = new StringBuilder();
            private readonly List<string> _fontNames = new List<string>();
            private readonly Dictionary<int, int> _fontCharSets = new Dictionary<int, int>();
            private readonly List<string> _colors = new List<string>();
            private readonly List<int> _boundaries = new List<int>();

            private int _index;
            private RtfRunFormat _run = new RtfRunFormat();
            private RtfParagraphFormat _paragraph = new RtfParagraphFormat();
            private RtfRunFormat? _textFormat;
            private bool _skip;
            private RtfDestination _destination;
            private int _ucSkip = 1;
            private int _pendingSkip;
            private StringBuilder? _capture;
            private StringBuilder? _picture;
            private readonly List<byte> _captureBytes = new List<byte>();
            private readonly List<byte> _fontNameBytes = new List<byte>();
            private string? _pendingMarker;
            private int _currentFontIndex = -1;
            private int _currentFontCharset;
            private int _red;
            private int _green;
            private int _blue;
            private bool _sawColor;
            private string? _pictureFormat;
            private int _pictureWidthTwips;
            private int _pictureHeightTwips;
            private RtfTable? _table;
            private RtfTableRow? _row;
            private RtfTableCell? _cell;
            private bool _rowHasBorder;
            private string? _rowShading;
            private Encoding _ansi = GetCodePage(1252);
            private int _paperWidthTwips;
            private int _paperHeightTwips;
            private int _marginLeftTwips;
            private int _marginRightTwips;
            private int _marginTopTwips;
            private int _marginBottomTwips;

            private RtfReader(byte[] data)
            {
                _data = data;
            }

            public static RtfDocument Read(string filePath)
            {
                byte[] data = File.ReadAllBytes(filePath);
                var reader = new RtfReader(data);
                return reader.Parse();
            }

            private RtfDocument Parse()
            {
                if (!LooksLikeRtf())
                {
                    return BuildPlainTextDocument();
                }

                _frames.Push(new RtfGroupFrame());
                while (_index < _data.Length)
                {
                    byte value = _data[_index];
                    switch (value)
                    {
                        case (byte)'{':
                            _index++;
                            PushFrame();
                            break;
                        case (byte)'}':
                            _index++;
                            PopFrame();
                            break;
                        case (byte)'\\':
                            _index++;
                            ReadControl();
                            break;
                        case (byte)'\r':
                        case (byte)'\n':
                            _index++;
                            break;
                        default:
                            _index++;
                            AppendLiteral(value);
                            break;
                    }
                }

                FlushDocumentEnd();
                return new RtfDocument(
                    _blocks,
                    _fontNames,
                    _fontCharSets,
                    _colors,
                    _paperWidthTwips > 0 ? TwipsToCss(_paperWidthTwips) : null,
                    BuildPagePadding(),
                    _paperHeightTwips > 0 ? TwipsToCss(_paperHeightTwips) : null);
            }

            private string? BuildPagePadding()
            {
                if (_marginLeftTwips == 0 && _marginRightTwips == 0 && _marginTopTwips == 0 && _marginBottomTwips == 0)
                {
                    return null;
                }

                return string.Join(
                    ' ',
                    TwipsToCss(_marginTopTwips),
                    TwipsToCss(_marginRightTwips),
                    TwipsToCss(_marginBottomTwips),
                    TwipsToCss(_marginLeftTwips));
            }

            private bool LooksLikeRtf()
            {
                int length = Math.Min(_data.Length, 64);
                string head = Encoding.ASCII.GetString(_data, 0, length);
                // Skip a UTF-8 BOM, leading whitespace, or any stray byte before the RTF header.
                int start = head.IndexOf('{');
                if (start < 0)
                {
                    return false;
                }

                return head.AsSpan(start).StartsWith("{\\rtf", StringComparison.Ordinal);
            }

            private RtfDocument BuildPlainTextDocument()
            {
                // Some tools save plain text with an .rtf extension, so show the text as paragraphs.
                Encoding encoding = TextEncodingService.GetTextEncoding(_data, "Auto");
                string text = encoding.GetString(_data);
                foreach (string line in text.Replace("\r\n", "\n").Split('\n'))
                {
                    var inlines = line.Length == 0
                        ? Array.Empty<RtfInline>()
                        : new[] { new RtfInline(new RtfRunFormat(), line) };
                    _blocks.Add(new RtfParagraph(new RtfParagraphFormat(), null, inlines));
                }

                return new RtfDocument(
                    _blocks,
                    _fontNames,
                    _fontCharSets,
                    _colors,
                    null,
                    null,
                    null);
            }

            private void FlushDocumentEnd()
            {
                CloseRun();
                if (_inlines.Count > 0 || _pendingMarker != null || _cell != null || _table != null)
                {
                    EndParagraph();
                }

                CloseTable();
                while (_blocks.Count > 0)
                {
                    if (_blocks[^1] is RtfPageBreak)
                    {
                        _blocks.RemoveAt(_blocks.Count - 1);
                        continue;
                    }

                    if (_blocks[^1] is RtfParagraph trailing && trailing.Inlines.Count == 0 && trailing.Marker == null)
                    {
                        _blocks.RemoveAt(_blocks.Count - 1);
                        continue;
                    }

                    break;
                }
            }

            private void PushFrame()
            {
                _frames.Push(new RtfGroupFrame
                {
                    ParentSkip = _skip,
                    ParentDestination = _destination,
                    ParentUcSkip = _ucSkip,
                    Run = _run.Clone(),
                    Paragraph = _paragraph.Clone(),
                    ParentCapture = _capture,
                    ParentPicture = _picture
                });
            }

            private void PopFrame()
            {
                if (_frames.Count <= 1)
                {
                    return;
                }

                RtfGroupFrame frame = _frames.Pop();
                if (frame.OwnCapture != null)
                {
                    if (_captureBytes.Count > 0)
                    {
                        frame.OwnCapture.Append(_ansi.GetString(_captureBytes.ToArray()));
                        _captureBytes.Clear();
                    }

                    string marker = frame.OwnCapture.ToString();
                    if (!string.IsNullOrWhiteSpace(marker))
                    {
                        _pendingMarker = marker;
                    }
                }

                if (frame.OwnPicture != null)
                {
                    AddPictureInline(frame.OwnPicture);
                    _picture = null;
                }

                CloseRun();
                _run = frame.Run;
                _paragraph = frame.Paragraph;
                _skip = frame.ParentSkip;
                _destination = frame.ParentDestination;
                _ucSkip = frame.ParentUcSkip;
                _capture = frame.ParentCapture;
                _picture = frame.ParentPicture;
            }

            private void ReadControl()
            {
                if (_index >= _data.Length)
                {
                    return;
                }

                byte first = _data[_index];
                if (IsAsciiLetter(first))
                {
                    int start = _index;
                    while (_index < _data.Length && IsAsciiLetter(_data[_index]))
                    {
                        _index++;
                    }

                    string word = Encoding.ASCII.GetString(_data, start, _index - start);
                    bool hasParameter = false;
                    int parameter = 0;
                    bool negative = false;
                    if (_index < _data.Length && (_data[_index] == (byte)'-' || IsAsciiDigit(_data[_index])))
                    {
                        negative = _data[_index] == (byte)'-';
                        if (negative)
                        {
                            _index++;
                        }

                        int numberStart = _index;
                        while (_index < _data.Length && IsAsciiDigit(_data[_index]))
                        {
                            _index++;
                        }

                        if (_index > numberStart)
                        {
                            hasParameter = int.TryParse(
                                Encoding.ASCII.GetString(_data, numberStart, _index - numberStart),
                                NumberStyles.Integer,
                                CultureInfo.InvariantCulture,
                                out parameter);
                            if (negative)
                            {
                                parameter = -parameter;
                            }
                        }
                    }

                    if (_index < _data.Length && _data[_index] == (byte)' ')
                    {
                        _index++;
                    }

                    HandleControlWord(word, hasParameter, parameter);
                    return;
                }

                _index++;
                HandleControlSymbol((char)first);
            }

            private void HandleControlWord(string word, bool hasParameter, int parameter)
            {
                RtfGroupFrame frame = _frames.Peek();
                if (frame.IgnorePending)
                {
                    frame.IgnorePending = false;
                    if (word == "shppict")
                    {
                        return;
                    }

                    _skip = true;
                    return;
                }

                if (word == "bin")
                {
                    if (hasParameter && parameter > 0)
                    {
                        _index = Math.Min(_data.Length, _index + parameter);
                    }

                    return;
                }

                if (_skip)
                {
                    return;
                }

                switch (_destination)
                {
                    case RtfDestination.FontTable:
                        HandleFontTableWord(word, hasParameter, parameter);
                        return;
                    case RtfDestination.ColorTable:
                        HandleColorTableWord(word, hasParameter, parameter);
                        return;
                    case RtfDestination.Picture:
                        HandlePictureWord(word, hasParameter, parameter);
                        return;
                }

                switch (word)
                {
                    case "rtf":
                    case "ansi":
                    case "mac":
                    case "pc":
                    case "pca":
                        return;
                    case "ansicpg":
                        if (hasParameter && parameter > 0)
                        {
                            _ansi = GetCodePage(parameter);
                        }

                        return;
                    case "uc":
                        if (hasParameter)
                        {
                            _ucSkip = Math.Clamp(parameter, 0, 8);
                        }

                        return;
                    case "u":
                        if (hasParameter)
                        {
                            AppendUnicode(parameter);
                        }

                        return;
                    case "par":
                        EndParagraph();
                        return;
                    case "line":
                        AppendTextChar('\n');
                        return;
                    case "tab":
                        AppendTextChar('\t');
                        return;
                    case "bullet":
                        AppendTextChar('\u2022');
                        return;
                    case "endash":
                        AppendTextChar('\u2013');
                        return;
                    case "emdash":
                        AppendTextChar('\u2014');
                        return;
                    case "lquote":
                        AppendTextChar('\u2018');
                        return;
                    case "rquote":
                        AppendTextChar('\u2019');
                        return;
                    case "ldblquote":
                        AppendTextChar('\u201C');
                        return;
                    case "rdblquote":
                        AppendTextChar('\u201D');
                        return;
                    case "pard":
                        CloseRun();
                        _paragraph.Reset();
                        return;
                    case "plain":
                        CloseRun();
                        _run.Reset();
                        return;
                    case "b":
                        ApplyRunFormat(() => _run.Bold = IsToggleOn(hasParameter, parameter));
                        return;
                    case "i":
                        ApplyRunFormat(() => _run.Italic = IsToggleOn(hasParameter, parameter));
                        return;
                    case "ul":
                        ApplyRunFormat(() => _run.Underline = IsToggleOn(hasParameter, parameter));
                        return;
                    case "ulnone":
                        ApplyRunFormat(() => _run.Underline = false);
                        return;
                    case "strike":
                    case "striked":
                        ApplyRunFormat(() => _run.Strike = IsToggleOn(hasParameter, parameter));
                        return;
                    case "super":
                        ApplyRunFormat(() =>
                        {
                            _run.SuperScript = true;
                            _run.SubScript = false;
                        });
                        return;
                    case "sub":
                        ApplyRunFormat(() =>
                        {
                            _run.SubScript = true;
                            _run.SuperScript = false;
                        });
                        return;
                    case "nosupersub":
                        ApplyRunFormat(() =>
                        {
                            _run.SuperScript = false;
                            _run.SubScript = false;
                        });
                        return;
                    case "caps":
                        ApplyRunFormat(() => _run.AllCaps = IsToggleOn(hasParameter, parameter));
                        return;
                    case "scaps":
                        ApplyRunFormat(() => _run.SmallCaps = IsToggleOn(hasParameter, parameter));
                        return;
                    case "v":
                        ApplyRunFormat(() => _run.Hidden = IsToggleOn(hasParameter, parameter));
                        return;
                    case "fs":
                        if (hasParameter)
                        {
                            ApplyRunFormat(() => _run.FontSizeHalfPoints = parameter);
                        }

                        return;
                    case "f":
                        if (hasParameter)
                        {
                            ApplyRunFormat(() => _run.FontIndex = parameter);
                        }

                        return;
                    case "cf":
                        if (hasParameter)
                        {
                            ApplyRunFormat(() => _run.ColorIndex = parameter);
                        }

                        return;
                    case "cb":
                    case "highlight":
                    case "chcbpat":
                        if (hasParameter)
                        {
                            ApplyRunFormat(() => _run.HighlightIndex = parameter);
                        }

                        return;
                    case "ql":
                        _paragraph.Alignment = string.Empty;
                        return;
                    case "qr":
                        _paragraph.Alignment = "right";
                        return;
                    case "qc":
                        _paragraph.Alignment = "center";
                        return;
                    case "qj":
                    case "qd":
                        _paragraph.Alignment = "justify";
                        return;
                    case "li":
                        _paragraph.LeftIndent = hasParameter ? parameter : 0;
                        return;
                    case "ri":
                        _paragraph.RightIndent = hasParameter ? parameter : 0;
                        return;
                    case "fi":
                        _paragraph.FirstLineIndent = hasParameter ? parameter : 0;
                        return;
                    case "sa":
                        _paragraph.SpaceAfter = hasParameter ? parameter : 0;
                        return;
                    case "sb":
                        _paragraph.SpaceBefore = hasParameter ? parameter : 0;
                        return;
                    case "sl":
                        _paragraph.LineSpacing = hasParameter ? parameter : 0;
                        return;
                    case "slmult":
                        _paragraph.LineSpacingMultiple = hasParameter ? parameter : 0;
                        return;
                    case "sect":
                    case "page":
                        BeginPageBreak();
                        return;
                    case "trowd":
                        BeginRow();
                        return;
                    case "cellx":
                        if (hasParameter)
                        {
                            _boundaries.Add(parameter);
                        }

                        return;
                    case "intbl":
                        _paragraph.InTable = true;
                        return;
                    case "cell":
                    case "nestcell":
                        EndCell();
                        return;
                    case "row":
                    case "nestrow":
                        EndRow();
                        return;
                    case "clcbpat":
                        _rowShading = ColorAt(parameter);
                        return;
                    case "clbrdrt":
                    case "clbrdrl":
                    case "clbrdrb":
                    case "clbrdrr":
                        _rowHasBorder = true;
                        return;
                    case "fonttbl":
                        _destination = RtfDestination.FontTable;
                        return;
                    case "colortbl":
                        _destination = RtfDestination.ColorTable;
                        return;
                    case "pict":
                        BeginPicture();
                        return;
                    case "listtext":
                    case "pntext":
                        BeginCapture();
                        return;
                    case "paperw":
                        if (hasParameter)
                        {
                            _paperWidthTwips = parameter;
                        }

                        return;
                    case "paperh":
                        if (hasParameter)
                        {
                            _paperHeightTwips = parameter;
                        }

                        return;
                    case "margl":
                        if (hasParameter)
                        {
                            _marginLeftTwips = Math.Abs(parameter);
                        }

                        return;
                    case "margr":
                        if (hasParameter)
                        {
                            _marginRightTwips = Math.Abs(parameter);
                        }

                        return;
                    case "margt":
                        if (hasParameter)
                        {
                            _marginTopTwips = Math.Abs(parameter);
                        }

                        return;
                    case "margb":
                        if (hasParameter)
                        {
                            _marginBottomTwips = Math.Abs(parameter);
                        }

                        return;
                    case "stylesheet":
                    case "info":
                    case "header":
                    case "headerl":
                    case "headerr":
                    case "headerf":
                    case "footer":
                    case "footerl":
                    case "footerr":
                    case "footerf":
                    case "footnote":
                    case "annotation":
                    case "atnid":
                    case "atnauthor":
                    case "fldinst":
                    case "object":
                    case "objdata":
                    case "objclass":
                    case "objname":
                    case "themedata":
                    case "datastore":
                    case "latentstyles":
                    case "listtable":
                    case "listoverridetable":
                    case "rsidtbl":
                    case "generator":
                    case "xmlnstbl":
                    case "pgptbl":
                    case "pn":
                    case "pntxta":
                    case "pntxtb":
                    case "filetbl":
                    case "revtbl":
                    case "protusertbl":
                    case "docvar":
                    case "userprops":
                    case "colorschememapping":
                    case "mmathPr":
                    case "shpinst":
                    case "nonshppict":
                    case "pictdata":
                    case "ic":
                        _skip = true;
                        return;
                    default:
                        return;
                }
            }

            private void HandleFontTableWord(string word, bool hasParameter, int parameter)
            {
                switch (word)
                {
                    case "f":
                        if (hasParameter)
                        {
                            FinishFontEntry();
                            _currentFontIndex = parameter;
                        }

                        return;
                    case "fcharset":
                        if (hasParameter)
                        {
                            _currentFontCharset = parameter;
                        }

                        return;
                    default:
                        return;
                }
            }

            private void HandleColorTableWord(string word, bool hasParameter, int parameter)
            {
                switch (word)
                {
                    case "red":
                        _red = hasParameter ? parameter : 0;
                        _sawColor = true;
                        return;
                    case "green":
                        _green = hasParameter ? parameter : 0;
                        _sawColor = true;
                        return;
                    case "blue":
                        _blue = hasParameter ? parameter : 0;
                        _sawColor = true;
                        return;
                    default:
                        return;
                }
            }

            private void HandlePictureWord(string word, bool hasParameter, int parameter)
            {
                switch (word)
                {
                    case "pngblip":
                        _pictureFormat = "image/png";
                        return;
                    case "jpegblip":
                        _pictureFormat = "image/jpeg";
                        return;
                    case "emfblip":
                    case "wmetafile":
                    case "macpict":
                        _pictureFormat = null;
                        return;
                    case "picwgoal":
                        if (hasParameter)
                        {
                            _pictureWidthTwips = parameter;
                        }

                        return;
                    case "pichgoal":
                        if (hasParameter)
                        {
                            _pictureHeightTwips = parameter;
                        }

                        return;
                    default:
                        return;
                }
            }

            private void HandleControlSymbol(char symbol)
            {
                switch (symbol)
                {
                    case '\'':
                        ReadHexByte();
                        return;
                    case '*':
                        if (!_skip)
                        {
                            _frames.Peek().IgnorePending = true;
                        }

                        return;
                    case '\\':
                    case '{':
                    case '}':
                        AppendTextChar(symbol);
                        return;
                    case '~':
                        AppendTextChar('\u00A0');
                        return;
                    case '_':
                        AppendTextChar('\u2011');
                        return;
                    case '-':
                        return;
                    case '\r':
                    case '\n':
                        EndParagraph();
                        return;
                    default:
                        return;
                }
            }

            private void ReadHexByte()
            {
                if (_index + 1 >= _data.Length)
                {
                    _index = Math.Min(_data.Length, _index + 2);
                    return;
                }

                int high = HexValue(_data[_index]);
                int low = HexValue(_data[_index + 1]);
                _index += 2;
                if (high < 0 || low < 0)
                {
                    return;
                }

                AppendLiteral((byte)((high << 4) | low));
            }

            private void AppendLiteral(byte value)
            {
                if (value == 0 || _skip)
                {
                    return;
                }

                if (_destination == RtfDestination.Picture)
                {
                    if (_picture != null && HexValue(value) >= 0)
                    {
                        _picture.Append((char)value);
                    }

                    return;
                }

                if (ConsumePendingSkip())
                {
                    return;
                }

                if (_destination == RtfDestination.FontTable)
                {
                    if (value == (byte)';')
                    {
                        FinishFontEntry();
                    }
                    else
                    {
                        _fontNameBytes.Add(value);
                    }

                    return;
                }

                if (_destination == RtfDestination.ColorTable)
                {
                    if (value == (byte)';')
                    {
                        FinishColorEntry();
                    }

                    return;
                }

                if (_capture != null)
                {
                    _captureBytes.Add(value);
                    return;
                }

                if (value == (byte)'\t')
                {
                    AppendTextChar('\t');
                    return;
                }

                AppendTextByte(value);
            }

            private void AppendTextByte(byte value)
            {
                _textFormat ??= _run.Clone();
                _textBytes.Add(value);
            }

            private void AppendTextChar(char value)
            {
                if (_skip)
                {
                    return;
                }

                if (_capture != null)
                {
                    FlushCaptureBytes();
                    _capture.Append(value);
                    return;
                }

                _textFormat ??= _run.Clone();
                FlushTextBytes();
                _text.Append(value);
            }

            private void AppendUnicode(int value)
            {
                if (_skip)
                {
                    return;
                }

                int codeUnit = value < 0 ? value + 65536 : value;
                if (codeUnit < 0 || codeUnit > 0xFFFF)
                {
                    return;
                }

                AppendTextChar((char)codeUnit);
                _pendingSkip = _ucSkip;
            }

            private bool ConsumePendingSkip()
            {
                if (_pendingSkip <= 0)
                {
                    return false;
                }

                _pendingSkip--;
                return true;
            }

            private void FlushTextBytes()
            {
                if (_textBytes.Count == 0)
                {
                    return;
                }

                _text.Append(ResolveTextEncoding().GetString(_textBytes.ToArray()));
                _textBytes.Clear();
            }

            private void FlushCaptureBytes()
            {
                if (_captureBytes.Count == 0)
                {
                    return;
                }

                _capture?.Append(_ansi.GetString(_captureBytes.ToArray()));
                _captureBytes.Clear();
            }

            private Encoding ResolveTextEncoding()
            {
                if (_run.FontIndex >= 0 &&
                    _fontCharSets.TryGetValue(_run.FontIndex, out int charset))
                {
                    int codePage = CharsetToCodePage(charset);
                    if (codePage > 0)
                    {
                        return GetCodePage(codePage);
                    }
                }

                return _ansi;
            }

            private void ApplyRunFormat(Action change)
            {
                CloseRun();
                change();
            }

            private void CloseRun()
            {
                FlushTextBytes();
                if (_text.Length == 0)
                {
                    return;
                }

                _inlines.Add(new RtfInline(_textFormat ?? _run.Clone(), _text.ToString()));
                _text.Clear();
                _textFormat = null;
            }

            private RtfParagraph TakeParagraph()
            {
                CloseRun();
                var paragraph = new RtfParagraph(_paragraph.Clone(), _pendingMarker, _inlines.ToArray());
                _pendingMarker = null;
                _inlines.Clear();
                return paragraph;
            }

            private void EndParagraph()
            {
                if (_table != null && _paragraph.InTable && _cell != null)
                {
                    _cell.Paragraphs.Add(TakeParagraph());
                    return;
                }

                RtfParagraph paragraph = TakeParagraph();
                CloseTable();
                _blocks.Add(paragraph);
            }

            private void BeginPageBreak()
            {
                CloseRun();
                if (_table != null || _cell != null)
                {
                    EndParagraph();
                    return;
                }

                if (_inlines.Count > 0 || _pendingMarker != null)
                {
                    EndParagraph();
                }
                else
                {
                    _inlines.Clear();
                    _pendingMarker = null;
                }

                if (_blocks.Count > 0 && _blocks[^1] is RtfPageBreak)
                {
                    return;
                }

                _blocks.Add(RtfPageBreak.Instance);
            }

            private void BeginRow()
            {
                if (_table == null)
                {
                    _table = new RtfTable();
                }

                if (_cell != null && _row != null && _cell.Paragraphs.Count > 0)
                {
                    EndCell();
                }

                if (_row != null && _row.Cells.Count > 0)
                {
                    _table.Rows.Add(_row);
                }

                _boundaries.Clear();
                _rowHasBorder = false;
                _rowShading = null;
                _cell = new RtfTableCell();
                _row = new RtfTableRow();
            }

            private void BeginCapture()
            {
                _capture = new StringBuilder();
                _captureBytes.Clear();
                _frames.Peek().OwnCapture = _capture;
            }

            private void BeginPicture()
            {
                _picture = new StringBuilder();
                _pictureFormat = null;
                _pictureWidthTwips = 0;
                _pictureHeightTwips = 0;
                _destination = RtfDestination.Picture;
                _frames.Peek().OwnPicture = _picture;
            }

            private void EndCell()
            {
                if (_cell == null || _row == null)
                {
                    return;
                }

                _cell.Paragraphs.Add(TakeParagraph());
                int index = _row.Cells.Count;
                int start = index == 0
                    ? 0
                    : (index - 1 < _boundaries.Count ? _boundaries[index - 1] : 0);
                int end = index < _boundaries.Count ? _boundaries[index] : start;
                _cell.WidthTwips = Math.Max(0, end - start);
                _cell.HasBorder = _rowHasBorder;
                _cell.ShadingColor = _rowShading;
                _row.Cells.Add(_cell);
                _cell = new RtfTableCell();
            }

            private void EndRow()
            {
                if (_table == null)
                {
                    return;
                }

                if (_cell != null && _cell.Paragraphs.Count > 0)
                {
                    EndCell();
                }

                if (_row != null && _row.Cells.Count > 0)
                {
                    _table.Rows.Add(_row);
                }

                _cell = null;
                _row = null;
                _boundaries.Clear();
            }

            private void CloseTable()
            {
                if (_table == null)
                {
                    _cell = null;
                    _row = null;
                    _boundaries.Clear();
                    return;
                }

                if (_cell != null && _cell.Paragraphs.Count > 0 && _row != null)
                {
                    EndCell();
                }

                if (_row != null && _row.Cells.Count > 0)
                {
                    _table.Rows.Add(_row);
                }

                if (_table.Rows.Count > 0)
                {
                    _blocks.Add(_table);
                }

                _table = null;
                _cell = null;
                _row = null;
                _boundaries.Clear();
            }

            private void FinishFontEntry()
            {
                string name = _fontNameBytes.Count == 0 ? string.Empty : _ansi.GetString(_fontNameBytes.ToArray());
                _fontNameBytes.Clear();
                if (_currentFontIndex >= 0)
                {
                    while (_fontNames.Count <= _currentFontIndex)
                    {
                        _fontNames.Add(string.Empty);
                    }

                    _fontNames[_currentFontIndex] = name.Trim();
                    _fontCharSets[_currentFontIndex] = _currentFontCharset;
                }

                _currentFontIndex = -1;
                _currentFontCharset = 0;
            }

            private void FinishColorEntry()
            {
                if (_sawColor)
                {
                    _colors.Add(string.Format(
                        CultureInfo.InvariantCulture,
                        "#{0:X2}{1:X2}{2:X2}",
                        Math.Clamp(_red, 0, 255),
                        Math.Clamp(_green, 0, 255),
                        Math.Clamp(_blue, 0, 255)));
                }
                else
                {
                    _colors.Add(string.Empty);
                }

                _red = 0;
                _green = 0;
                _blue = 0;
                _sawColor = false;
            }

            private void AddPictureInline(StringBuilder hex)
            {
                if (string.IsNullOrEmpty(_pictureFormat) || hex.Length < 2)
                {
                    return;
                }

                byte[]? bytes = ParseHexBytes(hex);
                if (bytes == null || bytes.Length == 0 || bytes.Length > MaxPictureBytes)
                {
                    return;
                }

                string dataUri = "data:" + _pictureFormat + ";base64," + Convert.ToBase64String(bytes);
                string? style = _pictureWidthTwips > 0 ? "width:" + TwipsToCss(_pictureWidthTwips) : null;
                CloseRun();
                _inlines.Add(RtfInline.CreateImage(_run.Clone(), dataUri, style));
            }

            private static byte[]? ParseHexBytes(StringBuilder hex)
            {
                int length = hex.Length / 2;
                if (length == 0)
                {
                    return null;
                }

                byte[] bytes = new byte[length];
                for (int i = 0; i < length; i++)
                {
                    int high = HexValue((byte)hex[i * 2]);
                    int low = HexValue((byte)hex[i * 2 + 1]);
                    if (high < 0 || low < 0)
                    {
                        return null;
                    }

                    bytes[i] = (byte)((high << 4) | low);
                }

                return bytes;
            }

            private string? ColorAt(int index)
            {
                return index >= 0 && index < _colors.Count && _colors[index].Length > 0
                    ? _colors[index]
                    : null;
            }

            private static int HexValue(int value)
            {
                if (value >= '0' && value <= '9')
                {
                    return value - '0';
                }

                if (value >= 'a' && value <= 'f')
                {
                    return value - 'a' + 10;
                }

                if (value >= 'A' && value <= 'F')
                {
                    return value - 'A' + 10;
                }

                return -1;
            }

            private static bool IsAsciiLetter(byte value) =>
                (value >= (byte)'a' && value <= (byte)'z') || (value >= (byte)'A' && value <= (byte)'Z');

            private static bool IsAsciiDigit(byte value) => value >= (byte)'0' && value <= (byte)'9';

            private static bool IsToggleOn(bool hasParameter, int parameter) => !hasParameter || parameter != 0;
        }
    }
}
