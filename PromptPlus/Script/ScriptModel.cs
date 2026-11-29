namespace PptNdi.Ppt;

// Same shape PPT+ uses for speaker notes, so the voice-follow and remote code can be shared.

/// <param name="Color">#RRGGBB, or null for the feed's text colour</param>
/// <param name="Cue">Tech cue / stage prompt text (after &gt;, after a word-initial /, or inside ( ) or [ ]): shown dimmed, never spoken</param>
public sealed record NotesRun(string Text, bool Bold, bool Italic, bool Underline, string? Color = null, bool Cue = false);

/// <param name="Heading">Section marker (typed as a line starting with #)</param>
/// <param name="Direction">Stage direction (a line in [square brackets]): shown dimmed, never spoken</param>
public sealed record NotesParagraph(int IndentLevel, string? Bullet, IReadOnlyList<NotesRun> Runs,
    bool Heading = false, bool Direction = false);

public sealed class NotesDoc
{
    public static readonly NotesDoc Empty = new(new List<NotesParagraph>(), "");
    public IReadOnlyList<NotesParagraph> Paragraphs { get; }
    public string PlainText { get; }
    public NotesDoc(IReadOnlyList<NotesParagraph> p, string plain) { Paragraphs = p; PlainText = plain; }

    public static string TextOf(NotesParagraph p) => string.Concat(p.Runs.Select(r => r.Text)).Replace('\v', '\n');
}
