using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Xml.Linq;
using PptNdi.Ppt;

namespace PptNdi.Script;

/// <summary>Editor ⇄ script conversion, plus import (txt/md/rtf/docx/pptx) and export (rtf/txt).</summary>
public static class ScriptIO
{
    public const string OpenFilter = "Scripts|*.rtf;*.txt;*.md;*.docx;*.pptx|Rich text (*.rtf)|*.rtf|Text (*.txt;*.md)|*.txt;*.md|Word (*.docx)|*.docx|PowerPoint notes (*.pptx)|*.pptx|All files|*.*";
    public const string SaveFilter = "Rich text script (*.rtf)|*.rtf|Plain text (*.txt)|*.txt";

    // ------------------------------------------------------------------ editor → script

    public static NotesDoc ToDoc(FlowDocument fd)
    {
        var paras = new List<NotesParagraph>();
        var plain = new StringBuilder();
        foreach (var b in fd.Blocks) AddBlock(b, paras, 1, null);
        foreach (var p in paras) plain.AppendLine(NotesDoc.TextOf(p));
        return new NotesDoc(paras, plain.ToString());
    }

    /// <summary>Every Paragraph in the same order ToDoc emits them (index = script paragraph index).</summary>
    public static List<Paragraph> Flat(FlowDocument fd)
    {
        var list = new List<Paragraph>();
        void Walk(Block b)
        {
            switch (b)
            {
                case Paragraph p: list.Add(p); break;
                case List l: foreach (var li in l.ListItems) foreach (var inner in li.Blocks) Walk(inner); break;
                case Section s: foreach (var inner in s.Blocks) Walk(inner); break;
                case Table t: foreach (var g in t.RowGroups) foreach (var r in g.Rows) foreach (var c in r.Cells) foreach (var inner in c.Blocks) Walk(inner); break;
            }
        }
        foreach (var b in fd.Blocks) Walk(b);
        return list;
    }

    private static void AddBlock(Block b, List<NotesParagraph> outp, int level, string? bullet)
    {
        switch (b)
        {
            case Paragraph p:
                var runs = new List<NotesRun>();
                foreach (var i in p.Inlines) AddInline(i, runs);
                outp.Add(Classify(runs, level, bullet));
                break;
            case List l:
                int n = l.StartIndex;
                foreach (var li in l.ListItems)
                {
                    string bl = l.MarkerStyle is TextMarkerStyle.Decimal ? $"{n++}." : l.MarkerStyle is TextMarkerStyle.None ? "" : "•";
                    bool first = true;
                    foreach (var inner in li.Blocks) { AddBlock(inner, outp, level + 1, first ? (bl.Length > 0 ? bl : null) : null); first = false; }
                }
                break;
            case Section s:
                foreach (var inner in s.Blocks) AddBlock(inner, outp, level, null);
                break;
            case Table t:
                foreach (var g in t.RowGroups) foreach (var r in g.Rows) foreach (var c in r.Cells) foreach (var inner in c.Blocks) AddBlock(inner, outp, level, null);
                break;
        }
    }

    private static void AddInline(Inline i, List<NotesRun> runs)
    {
        switch (i)
        {
            case Run r when r.Text.Length > 0:
                runs.Add(new NotesRun(r.Text, r.FontWeight.ToOpenTypeWeight() >= 600, r.FontStyle == FontStyles.Italic, IsUnderlined(r), ColorOf(r)));
                break;
            case LineBreak:
                runs.Add(new NotesRun("\v", false, false, false));
                break;
            case Span s:
                foreach (var inner in s.Inlines) AddInline(inner, runs);
                break;
        }
    }

    private static bool IsUnderlined(Inline i)
    {
        for (DependencyObject? d = i; d is Inline or Paragraph; d = (d as FrameworkContentElement)?.Parent)
        {
            var td = d is Inline il ? il.TextDecorations : (d as Paragraph)!.TextDecorations;
            if (td != null && td.Any(x => x.Location == TextDecorationLocation.Underline)) return true;
        }
        return false;
    }

    /// <summary>Explicit text colour, or null when it's the editor's default (or too dark to read on black).</summary>
    private static string? ColorOf(TextElement e)
    {
        if (e.ReadLocalValue(TextElement.ForegroundProperty) == DependencyProperty.UnsetValue
            && (e.Parent is not Span sp || sp.ReadLocalValue(TextElement.ForegroundProperty) == DependencyProperty.UnsetValue)) return null;
        if (e.Foreground is not SolidColorBrush b) return null;
        return Readable(b.Color) ? $"#{b.Color.R:X2}{b.Color.G:X2}{b.Color.B:X2}" : null;
    }

    private static double Luma(Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255;
    /// <summary>Colours worth keeping on a black prompter: not near-black, not plain white/grey.</summary>
    private static bool Readable(Color c)
    {
        double l = Luma(c);
        bool grey = Math.Abs(c.R - c.G) < 24 && Math.Abs(c.G - c.B) < 24;
        return l > 0.3 && !grey;
    }

    private static readonly Regex Heading = new(@"^\s*#+\s*", RegexOptions.Compiled);

    private static NotesParagraph Classify(List<NotesRun> runs, int level, string? bullet)
    {
        string text = string.Concat(runs.Select(r => r.Text));
        if (Heading.IsMatch(text))
        {
            // strip the leading "# " from the first run(s)
            int strip = Heading.Match(text).Length;
            var outRuns = new List<NotesRun>();
            foreach (var r in runs)
            {
                if (strip <= 0) { outRuns.Add(r); continue; }
                if (r.Text.Length <= strip) { strip -= r.Text.Length; continue; }
                outRuns.Add(r with { Text = r.Text[strip..] }); strip = 0;
            }
            return new NotesParagraph(level, bullet, outRuns, Heading: true);
        }
        var cue = CueMask(text);
        var split = SplitRuns(runs, cue);
        // a line that is nothing but cue text is a stage direction
        bool direction = text.Trim().Length > 0 && text.Select((ch, i) => char.IsWhiteSpace(ch) || cue[i]).All(x => x);
        return new NotesParagraph(level, bullet, split, Direction: direction);
    }

    /// <summary>
    /// Which characters are cues: from '&gt;' to the end of the line; from a '/' that starts a word
    /// (start of line or after a space, so "and/or" and "24/7" stay spoken) to the end of the line;
    /// '(' … ')' and '[' … ']' (to the end of the line if never closed).
    /// </summary>
    public static bool[] CueMask(string text)
    {
        var m = new bool[text.Length];
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            bool wordStartSlash = c == '/' && (i == 0 || char.IsWhiteSpace(text[i - 1]));
            if (c == '>' || wordStartSlash)
            {
                int e = i; while (e < text.Length && text[e] != '\v' && text[e] != '\n') e++;
                for (int k = i; k < e; k++) m[k] = true;
                i = e; continue;
            }
            if (c == '(' || c == '[')
            {
                char close = c == '(' ? ')' : ']';
                int e = i + 1; while (e < text.Length && text[e] != close && text[e] != '\v' && text[e] != '\n') e++;
                int end = e < text.Length && text[e] == close ? e + 1 : e;
                for (int k = i; k < end; k++) m[k] = true;
                i = end; continue;
            }
            i++;
        }
        return m;
    }

    private static List<NotesRun> SplitRuns(List<NotesRun> runs, bool[] cue)
    {
        var outRuns = new List<NotesRun>();
        int pos = 0;
        foreach (var r in runs)
        {
            int s = 0;
            while (s < r.Text.Length)
            {
                bool c = pos + s < cue.Length && cue[pos + s];
                int e = s; while (e < r.Text.Length && (pos + e < cue.Length && cue[pos + e]) == c) e++;
                outRuns.Add(r with { Text = r.Text[s..e], Cue = c });
                s = e;
            }
            pos += r.Text.Length;
        }
        return outRuns;
    }

    /// <summary>Strip pasted fonts/sizes/backgrounds and unreadable colours so the editor stays tidy.</summary>
    public static void Normalize(FlowDocument fd)
    {
        foreach (var te in Descendants(fd).ToList())
        {
            te.ClearValue(TextElement.FontFamilyProperty);
            te.ClearValue(TextElement.FontSizeProperty);
            te.ClearValue(TextElement.BackgroundProperty);
            if (te.ReadLocalValue(TextElement.ForegroundProperty) is SolidColorBrush b && !Readable(b.Color))
                te.ClearValue(TextElement.ForegroundProperty);
            if (te is Block bl) { bl.ClearValue(Block.MarginProperty); bl.ClearValue(Block.TextAlignmentProperty); bl.ClearValue(Block.LineHeightProperty); }
        }
    }

    private static IEnumerable<TextElement> Descendants(FlowDocument fd)
    {
        var stack = new Stack<TextElement>(fd.Blocks.Reverse());
        while (stack.Count > 0)
        {
            var e = stack.Pop();
            yield return e;
            switch (e)
            {
                case Paragraph p: foreach (var i in p.Inlines.Reverse()) stack.Push(i); break;
                case Span s: foreach (var i in s.Inlines.Reverse()) stack.Push(i); break;
                case List l: foreach (var li in l.ListItems.Reverse()) stack.Push(li); break;
                case ListItem li2: foreach (var b in li2.Blocks.Reverse()) stack.Push(b); break;
                case Section sec: foreach (var b in sec.Blocks.Reverse()) stack.Push(b); break;
            }
        }
    }

    // ------------------------------------------------------------------ import

    public static void Load(FlowDocument fd, string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        fd.Blocks.Clear();
        switch (ext)
        {
            case ".rtf":
                using (var fs = File.OpenRead(path)) new TextRange(fd.ContentStart, fd.ContentEnd).Load(fs, DataFormats.Rtf);
                break;
            case ".docx": LoadDocx(fd, path); break;
            case ".pptx": LoadPptx(fd, path); break;
            default: LoadText(fd, File.ReadAllText(path)); break;
        }
        Normalize(fd);
    }

    private static readonly Regex MdBold = new(@"\*\*(.+?)\*\*|__(.+?)__", RegexOptions.Compiled);
    private static readonly Regex MdItal = new(@"(?<!\*)\*(?!\*)(.+?)(?<!\*)\*(?!\*)|(?<!_)_(?!_)(.+?)(?<!_)_(?!_)", RegexOptions.Compiled);

    public static void LoadText(FlowDocument fd, string text)
    {
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var p = new Paragraph();
            string line = raw.TrimEnd();
            // light markdown: **bold**, *italic*
            int i = 0;
            foreach (Match m in MdBold.Matches(line))
            {
                AddMdItalic(p, line[i..m.Index]);
                p.Inlines.Add(new Bold(new Run(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value)));
                i = m.Index + m.Length;
            }
            AddMdItalic(p, line[i..]);
            fd.Blocks.Add(p);
        }
    }

    private static void AddMdItalic(Paragraph p, string s)
    {
        int i = 0;
        foreach (Match m in MdItal.Matches(s))
        {
            if (m.Index > i) p.Inlines.Add(new Run(s[i..m.Index]));
            p.Inlines.Add(new Italic(new Run(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value)));
            i = m.Index + m.Length;
        }
        if (i < s.Length) p.Inlines.Add(new Run(s[i..]));
    }

    private static readonly XNamespace Wn = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace An = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace Pn = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace Rn = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace RelN = "http://schemas.openxmlformats.org/package/2006/relationships";

    private static bool On(XElement? e) => e != null && (string?)e.Attribute(Wn + "val") is not ("0" or "false" or "none");

    private static void LoadDocx(FlowDocument fd, string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var entry = zip.GetEntry("word/document.xml") ?? throw new InvalidDataException("Not a Word document");
        XDocument x; using (var s = entry.Open()) x = XDocument.Load(s);
        var body = x.Root!.Element(Wn + "body");
        if (body == null) return;
        foreach (var wp in body.Descendants(Wn + "p"))
        {
            var ppr = wp.Element(Wn + "pPr");
            var style = (string?)ppr?.Element(Wn + "pStyle")?.Attribute(Wn + "val") ?? "";
            bool heading = style.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) || style.Equals("Title", StringComparison.OrdinalIgnoreCase);
            bool listItem = ppr?.Element(Wn + "numPr") != null;
            var p = new Paragraph();
            if (heading) p.Inlines.Add(new Run("# "));
            else if (listItem) p.Inlines.Add(new Run("• "));
            foreach (var wr in wp.Descendants(Wn + "r"))
            {
                var rpr = wr.Element(Wn + "rPr");
                foreach (var c in wr.Elements())
                {
                    if (c.Name == Wn + "br" || c.Name == Wn + "cr") { p.Inlines.Add(new LineBreak()); continue; }
                    string? t = c.Name == Wn + "t" ? c.Value : c.Name == Wn + "tab" ? "\t" : null;
                    if (t == null) continue;
                    var run = new Run(t);
                    if (On(rpr?.Element(Wn + "b"))) run.FontWeight = FontWeights.Bold;
                    if (On(rpr?.Element(Wn + "i"))) run.FontStyle = FontStyles.Italic;
                    if (On(rpr?.Element(Wn + "u"))) run.TextDecorations = TextDecorations.Underline;
                    var col = (string?)rpr?.Element(Wn + "color")?.Attribute(Wn + "val");
                    if (col != null && col.Length == 6 && col != "000000")
                        try { run.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#" + col)); } catch { }
                    p.Inlines.Add(run);
                }
            }
            fd.Blocks.Add(p);
        }
    }

    private static XDocument ReadXml(ZipArchive zip, string name)
    {
        var e = zip.GetEntry(name) ?? throw new InvalidDataException("Missing " + name);
        using var s = e.Open();
        return XDocument.Load(s);
    }

    private static string Resolve(string baseDir, string target)
    {
        var parts = new List<string>(baseDir.Split('/', StringSplitOptions.RemoveEmptyEntries));
        foreach (var seg in target.Split('/'))
        {
            if (seg == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); }
            else if (seg != ".") parts.Add(seg);
        }
        return string.Join('/', parts);
    }

    private static Dictionary<string, (string type, string target)> Rels(ZipArchive zip, string part)
    {
        var dir = Path.GetDirectoryName(part)!.Replace('\\', '/');
        var relPath = $"{dir}/_rels/{Path.GetFileName(part)}.rels";
        var map = new Dictionary<string, (string, string)>();
        if (zip.GetEntry(relPath) == null) return map;
        foreach (var r in ReadXml(zip, relPath).Root!.Elements(RelN + "Relationship"))
            map[(string)r.Attribute("Id")!] = ((string)r.Attribute("Type")!, Resolve(dir, (string)r.Attribute("Target")!));
        return map;
    }

    /// <summary>Speaker notes of each visible slide, in order, as a section per slide.</summary>
    private static void LoadPptx(FlowDocument fd, string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var pres = ReadXml(zip, "ppt/presentation.xml");
        var presRels = Rels(zip, "ppt/presentation.xml");
        int num = 0;
        foreach (var sid in pres.Root!.Element(Pn + "sldIdLst")?.Elements(Pn + "sldId") ?? Enumerable.Empty<XElement>())
        {
            num++;
            var rid = (string?)sid.Attribute(Rn + "id");
            if (rid == null || !presRels.TryGetValue(rid, out var sl)) continue;
            var slide = ReadXml(zip, sl.target);
            if ((string?)slide.Root!.Attribute("show") == "0") continue;   // hidden slide
            string title = "";
            foreach (var sp in slide.Descendants(Pn + "sp"))
            {
                var ph = sp.Descendants(Pn + "ph").FirstOrDefault();
                var type = (string?)ph?.Attribute("type");
                if (type is "title" or "ctrTitle") { title = string.Join(" ", sp.Descendants(An + "t").Select(t => t.Value)).Trim(); break; }
            }
            var slideRels = Rels(zip, sl.target);
            var notesRel = slideRels.Values.FirstOrDefault(r => r.type.EndsWith("/notesSlide"));
            var notesParas = new List<Paragraph>();
            if (notesRel.target != null && zip.GetEntry(notesRel.target) != null)
            {
                var notes = ReadXml(zip, notesRel.target);
                foreach (var sp in notes.Descendants(Pn + "sp"))
                {
                    var type = (string?)sp.Descendants(Pn + "ph").FirstOrDefault()?.Attribute("type");
                    if (type != "body") continue;
                    foreach (var ap in sp.Descendants(An + "p"))
                    {
                        var p = new Paragraph();
                        foreach (var c in ap.Elements())
                        {
                            if (c.Name == An + "br") { p.Inlines.Add(new LineBreak()); continue; }
                            if (c.Name != An + "r" && c.Name != An + "fld") continue;
                            var run = new Run(c.Element(An + "t")?.Value ?? "");
                            var rpr = c.Element(An + "rPr");
                            if ((string?)rpr?.Attribute("b") == "1") run.FontWeight = FontWeights.Bold;
                            if ((string?)rpr?.Attribute("i") == "1") run.FontStyle = FontStyles.Italic;
                            if ((string?)rpr?.Attribute("u") is { } u && u != "none") run.TextDecorations = TextDecorations.Underline;
                            p.Inlines.Add(run);
                        }
                        notesParas.Add(p);
                    }
                }
            }
            fd.Blocks.Add(new Paragraph(new Run($"# Slide {num}" + (title.Length > 0 ? $" — {title}" : ""))));
            foreach (var p in notesParas) fd.Blocks.Add(p);
            fd.Blocks.Add(new Paragraph());
        }
    }

    // ------------------------------------------------------------------ export

    public static void Save(FlowDocument fd, string path)
    {
        var range = new TextRange(fd.ContentStart, fd.ContentEnd);
        if (Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(path).Equals(".md", StringComparison.OrdinalIgnoreCase))
        {
            File.WriteAllText(path, range.Text.Replace("\r\n", "\n").TrimEnd() + Environment.NewLine, new UTF8Encoding(false));
            return;
        }
        // save default text as black so the file reads normally in Word (it comes back as "default" on load)
        var old = fd.ReadLocalValue(FlowDocument.ForegroundProperty);
        fd.Foreground = Brushes.Black;
        var tmp = path + ".tmp";
        try { using (var fs = File.Create(tmp)) range.Save(fs, DataFormats.Rtf); }
        finally { if (old == DependencyProperty.UnsetValue) fd.ClearValue(FlowDocument.ForegroundProperty); else fd.SetValue(FlowDocument.ForegroundProperty, old); }
        File.Move(tmp, path, true);
    }
}
