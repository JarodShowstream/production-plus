using System.Text;
using System.Text.RegularExpressions;

namespace CaptionsPlus;

/// <summary>One word (or sound tag) on screen.</summary>
public sealed record Word(string Text, bool IsTag = false);

/// <summary>
/// Turns Whisper's text into caption words: sound tags normalised (or dropped), known hallucinations removed,
/// glossary applied (whole words, multi-word, acronyms however Whisper spelled them), censor list masked.
/// Applied only to confirmed text; nothing is ever sent to Whisper as a prompt (that makes it invent words).
/// </summary>
public sealed class TextRules
{
    public const string DefaultCensor = "fuck*, shit*, cunt*, motherfuck*, bullshit, asshole*, bitch*, bastard*, dick, dickhead*, prick*, piss, pissed, wank*, twat*, cock, cocksuck*, slut*, whore*, fag, faggot*, nigger*, nigga*, retard*";

    readonly bool _tags, _censor;
    readonly List<(string[] keys, string joined, string written)> _gloss = new();
    readonly List<(string stem, bool prefix)> _bad = new();

    public TextRules(Settings s)
    {
        _tags = s.SoundTags; _censor = s.Censor;
        foreach (var raw in s.Glossary.Split('\n'))
        {
            var line = raw.Trim(); int i = line.IndexOf('=');
            string heard = (i > 0 ? line[..i] : line).Trim(), written = (i > 0 ? line[(i + 1)..] : line).Trim();
            if (heard.Length == 0) continue;
            if (written.Length == 0) written = heard;
            var keys = heard.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Key).Where(k => k.Length > 0).ToArray();
            if (keys.Length == 0) continue;
            _gloss.Add((keys, string.Concat(keys), written));
        }
        _gloss.Sort((a, b) => b.keys.Length.CompareTo(a.keys.Length));
        foreach (var w in (DefaultCensor + "," + s.CensorWords).Split(new[] { ',', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var t = w.Trim().ToLowerInvariant(); if (t.Length == 0) continue;
            _bad.Add(t.EndsWith('*') ? (Key(t[..^1]), true) : (Key(t), false));
        }
    }

    /// <summary>Lower-case letters and digits only: "N.D.I." -> "ndi", "Don't," -> "dont".</summary>
    public static string Key(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s) if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    static readonly Regex TagRx = new(@"\[[^\]]*\]|\([^)]*\)|\*[^*]+\*|[♪♫]+", RegexOptions.Compiled);

    /// <summary>Whisper text -> raw tokens (words keep their punctuation; tags become one token).</summary>
    public List<Word> Tokens(string text)
    {
        var list = new List<Word>();
        int last = 0;
        foreach (Match m in TagRx.Matches(text))
        {
            Words(text[last..m.Index], list);
            var tag = Tag(m.Value);
            if (tag != null && _tags && (list.Count == 0 || list[^1].Text != tag)) list.Add(new Word(tag, true));
            last = m.Index + m.Length;
        }
        Words(text[last..], list);
        return list;
    }

    static void Words(string s, List<Word> into)
    {
        foreach (var w in s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            if (w.Any(char.IsLetterOrDigit) || into.Count == 0) into.Add(new Word(w));
            else into[^1] = new Word(into[^1].Text + w);       // stray punctuation joins the word before
    }

    static string? Tag(string raw)
    {
        var k = raw.ToLowerInvariant();
        if (k.Contains('♪') || k.Contains('♫') || k.Contains("music") || k.Contains("singing")) return "[MUSIC]";
        if (k.Contains("applau") || k.Contains("clap") || k.Contains("cheer")) return "[APPLAUSE]";
        if (k.Contains("laugh") || k.Contains("chuckl")) return "[LAUGHTER]";
        if (k.Contains("inaudible") || k.Contains("indistinct") || k.Contains("muffled")) return "[INAUDIBLE]";
        if (k.Contains("blank_audio") || k.Contains("silence") || k.Contains("no speech") || k.Contains("pause")) return null;
        var inner = Key(raw.Replace('_', ' ')).Length == 0 ? "" : Regex.Replace(raw.Trim('[', ']', '(', ')', '*', ' '), @"\s+", " ").ToUpperInvariant();
        return inner.Length is > 0 and <= 24 ? $"[{inner}]" : null;
    }

    // phrases Whisper invents from silence, noise or the end of audio (from subtitled training data)
    static readonly string[] Hallucinations = { "thank you for watching", "thanks for watching", "please subscribe", "subtitles by", "amara.org",
        "see you in the next video", "i'll see you next time", "like and subscribe", "transcription by", "captioning by" };

    /// <summary>True if a whole phrase is a known invention (only "thank you." from a tiny noise, an outro line, …).</summary>
    public static bool IsHallucination(string text, double speechSec)
    {
        var t = text.ToLowerInvariant().Trim().Trim('.', '!', '?', ' ');
        if (t.Length == 0) return true;
        if (Hallucinations.Any(h => t.Contains(h))) return true;
        // single short "thank you" / "you" / "bye" from under a second of sound is almost always noise
        return speechSec < 0.9 && t is "you" or "thank you" or "thanks" or "bye" or "okay" or "so" or "uh" or "um";
    }

    /// <summary>
    /// Glossary and censor over raw[from..]. Returns the caption words and how many raw words that used. Words at the
    /// end are held back (unless final) only while they could still be the start of a glossary entry.
    /// </summary>
    public (List<Word> words, int used) Apply(IReadOnlyList<Word> raw, int from, bool final)
    {
        var outp = new List<Word>();
        int i = from;
        while (i < raw.Count)
        {
            if (!final && MayGrow(raw, i)) break;
            if (raw[i].IsTag) { outp.Add(raw[i]); i++; continue; }
            bool hit = false;
            foreach (var (keys, joined, written) in _gloss)
            {
                // as separate words ("smith field" -> "Smithfield")
                if (Match(raw, i, keys, out int n1)) { outp.Add(Keep(written, raw[i + n1 - 1].Text)); i += n1; hit = true; break; }
                // spelled out ("N D I", "N. D. I.") -> one entry
                if (joined.Length <= 6 && Spelled(raw, i, joined, out int n2)) { outp.Add(Keep(written, raw[i + n2 - 1].Text)); i += n2; hit = true; break; }
            }
            if (hit) continue;
            outp.Add(new Word(Mask(raw[i].Text)));
            i++;
        }
        return (outp, i);
    }

    /// <summary>True if everything from raw[i] on is the unfinished start of a glossary entry.</summary>
    bool MayGrow(IReadOnlyList<Word> raw, int i)
    {
        var rest = raw.Skip(i).Select(w => w.IsTag ? "[" : Key(w.Text)).ToArray();
        var all = string.Concat(rest);
        return _gloss.Any(g => rest.Length < g.keys.Length && g.keys.Take(rest.Length).SequenceEqual(rest)
            || g.joined.Length <= 6 && all.Length < g.joined.Length && g.joined.StartsWith(all, StringComparison.Ordinal));
    }

    static bool Match(IReadOnlyList<Word> raw, int i, string[] keys, out int n)
    {
        n = keys.Length;
        if (i + n > raw.Count) return false;
        for (int k = 0; k < n; k++) if (raw[i + k].IsTag || Key(raw[i + k].Text) != keys[k]) return false;
        return true;
    }

    static bool Spelled(IReadOnlyList<Word> raw, int i, string joined, out int n)
    {
        var sb = new StringBuilder();
        for (n = 1; i + n - 1 < raw.Count && n <= joined.Length; n++)
        {
            var w = raw[i + n - 1]; if (w.IsTag) return false;
            sb.Append(Key(w.Text));
            if (sb.Length > joined.Length || !joined.StartsWith(sb.ToString(), StringComparison.Ordinal)) return false;
            if (sb.Length == joined.Length) return n > 1 || true;
        }
        return false;
    }

    /// <summary>Glossary spelling, keeping the punctuation Whisper put after the last word.</summary>
    static Word Keep(string written, string lastRaw)
    {
        int j = lastRaw.Length; while (j > 0 && !char.IsLetterOrDigit(lastRaw[j - 1])) j--;
        return new Word(written + lastRaw[j..]);
    }

    string Mask(string word)
    {
        if (!_censor) return word;
        var k = Key(word);
        if (k.Length == 0) return word;
        foreach (var (stem, prefix) in _bad)
            if (prefix ? k.StartsWith(stem, StringComparison.Ordinal) : k == stem)
            {
                // keep the first letter and any punctuation: "fucking," -> "f******,"
                var sb = new StringBuilder(); bool first = true;
                foreach (var c in word) { if (char.IsLetterOrDigit(c)) { sb.Append(first ? c : '*'); first = false; } else sb.Append(c); }
                return sb.ToString();
            }
        return word;
    }
}
