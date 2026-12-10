using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PptNdi.Ndi;
using PptNdi.Ppt;

namespace PptNdi.Outputs;

public sealed record NotesStatus(double Scroll, double MaxScroll, double ViewHeight, double ContentHeight,
    double FontSize, bool AutoPlaying, double AutoSpeed, int Slide, int SlideCount, int OutW, int OutH, bool HasNotes,
    bool PrompterOn, bool FlipH, bool FlipV, double PrompterMargin,
    bool VoiceOn = false, bool VoiceSpeaking = false, double VoiceWpm = 0, double VoiceLevel = -90,
    bool WordMode = false, string VoiceText = "", int FollowWord = 0, int FollowTotal = 0);

/// <summary>
/// Renders the speaker notes to two NDI feeds that share one scroll/size state:
///  • Notes        – plain notes (optional header + scroll bar)
///  • Teleprompter – same text, own side margin, optional horizontal / vertical flip
/// </summary>
public sealed class NotesOutput : IDisposable
{
    private sealed class View
    {
        public required NdiVideoPump Pump;
        public OffscreenSurface? Surface;
        public bool IsPrompter;
        public readonly List<(FormattedText text, FormattedText? bullet, double x, double bx, double y)> Layout = new();
        public double ContentHeight;
        public readonly List<int> ParaOf = new();   // paragraph index of each layout item
    }

    private readonly RenderThread _rt;
    private readonly View? _notes, _prompter;
    private readonly int _w, _h;
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastTick, _lastThumb;

    private Settings _style;               // render thread only
    private NotesDoc _doc = NotesDoc.Empty;
    private int _slide, _count;
    private double _scroll, _target;       // in PRIMARY view pixels
    private bool _autoPlaying;
    private double _autoSpeed = 60;
    private bool _dirty = true, _layoutDirty = true;
    private string _lastClock = "";
    private string _font = "Segoe UI";

    // voice follow (render thread only)
    private bool _voiceOn, _voiceSpeaking;
    private double _voiceScale = 1, _voiceWps, _voiceLevel = -90, _voiceSpeed, _lastVoiceStatus;
    private int _wordCount;

    // word follow (speech recognition): y of every script word in the primary feed
    private bool _wordMode;
    private string _voiceText = "";
    private double[] _wordY = Array.Empty<double>();
    private int _followWord = -1;
    private List<Capture.ScriptToken> _tokens = new();
    // voice follow: glide past lines that aren't spoken once the line before them is finished
    private int _skipTo = -1;
    private double _skipAt;
    private double _glideUntil;
    private const double ReadLine = 0.25;   // matched word sits a quarter of the way down the view
    /// <summary>Operator moved the text by hand: the word now at the reading line (for re-syncing the matcher).</summary>
    public event Action<int>? UserMoved;

    public event Action<NotesStatus>? StatusChanged;
    public event Action<byte[]>? ThumbnailReady;
    private volatile bool _thumbWanted;
    /// <summary>Set by the web remote while a page that shows the preview is open. Turning it on sends a fresh preview at once.</summary>
    public bool ThumbnailWanted
    {
        get => _thumbWanted;
        set { bool was = _thumbWanted; _thumbWanted = value; if (value && !was) Post(() => { _lastThumb = 0; _dirty = true; }); }
    }
    public NotesStatus Status { get; private set; }
    public int NotesConnections => _notes?.Pump.Sender.Connections ?? 0;
    public int PrompterConnections => _prompter?.Pump.Sender.Connections ?? 0;
    public bool HasNotesFeed => _notes != null;
    public bool HasPrompterFeed => _prompter != null;
    /// <summary>Latest style values (including changes made from the remote).</summary>
    public Settings CurrentStyle { get; private set; }

    private View Primary => (_notes ?? _prompter)!;

    public NotesOutput(Settings s, RenderThread rt)
    {
        _rt = rt; _w = s.OutputWidth; _h = s.OutputHeight;
        _style = s.Clone();
        CurrentStyle = _style.Clone();
        var (n, d) = Settings.ParseFps(s.StaticFps);
        try
        {
            if (s.NotesEnabled) _notes = new View { Pump = new NdiVideoPump(s.NotesName, n, d, _w, _h) };
            if (s.PrompterEnabled) _prompter = new View { Pump = new NdiVideoPump(s.PrompterName, n, d, _w, _h), IsPrompter = true };
        }
        catch { _notes?.Pump.Dispose(); throw; }
        Status = MakeStatus();
        _timer = _rt.Dispatcher.Invoke(() =>
        {
            // tick at the feed's own frame rate: drawing more often than it sends was wasted work
            var t = new DispatcherTimer(DispatcherPriority.Render, _rt.Dispatcher) { Interval = TimeSpan.FromSeconds((double)d / n) };
            t.Tick += (_, _) => Tick();
            t.Start();
            return t;
        });
    }

    private void Post(Action a) => _rt.Dispatcher.InvokeAsync(a);

    // ---------- public API (thread-safe) ----------
    public void SetNotes(NotesDoc doc, int slide, int count, bool slideChanged) => Post(() =>
    {
        _doc = doc; _slide = slide; _count = count;
        if (slideChanged) { _followWord = -1; _skipTo = -1; }
        if (slideChanged && _style.NotesResetOnSlide) { _scroll = _target = 0; _autoPlaying = false; }
        _layoutDirty = _dirty = true;
    });

    public void ApplyStyle(Settings s) { var c = s.Clone(); Post(() => { _style = c; _layoutDirty = _dirty = true; PublishStyle(); }); }

    public void ScrollBy(double dy, bool immediate) => Post(() =>
    {
        _target = Clamp(_target + dy);
        if (immediate) _scroll = _target;
        _dirty = true; Moved();
    });
    public void ScrollFraction(double f) => Post(() => { _target = Clamp(f * MaxScroll); _scroll = _target; _dirty = true; Moved(); });
    public void Page(int dir) => Post(() => { _target = Clamp(_target + dir * ViewHeight(Primary) * 0.85); _dirty = true; Moved(); });
    public void Line(int dir) => Post(() => { _target = Clamp(_target + dir * _style.NotesFontSize * _style.NotesLineSpacing); _dirty = true; Moved(); });
    public void Top() => Post(() => { _target = 0; _dirty = true; Moved(); });
    public void Bottom() => Post(() => { _target = MaxScroll; _dirty = true; Moved(); });

    public void SetFontSize(double px) => Post(() => SetFontSizeCore(px));
    public void FontStep(int dir) => Post(() => SetFontSizeCore(Math.Round(_style.NotesFontSize * (dir > 0 ? 1.1 : 1 / 1.1))));

    public void SetAuto(bool? playing, double? speed) => Post(() =>
    {
        if (playing.HasValue) _autoPlaying = playing.Value;
        if (speed.HasValue) _autoSpeed = Math.Clamp(speed.Value, -1000, 1000);
        _dirty = true;
    });

    public void SetPrompter(bool? flipH, bool? flipV, double? margin) => Post(() =>
    {
        if (flipH.HasValue) _style.PrompterFlipH = flipH.Value;
        if (flipV.HasValue) _style.PrompterFlipV = flipV.Value;
        if (margin.HasValue) _style.PrompterSideMargin = Math.Clamp(margin.Value, 0, _w * 0.4);
        if (margin.HasValue) _layoutDirty = true;
        _dirty = true;
        PublishStyle();
    });

    /// <summary>Turn speaker-paced scrolling on/off. Scale multiplies the derived speed.</summary>
    public void SetVoice(bool on, double scale) => Post(() =>
    {
        if (on && !_voiceOn) _autoPlaying = false;
        _voiceOn = on; _voiceScale = Math.Clamp(scale, 0.2, 4); _dirty = true;
    });

    /// <summary>Live cadence from the analyzer (~20 Hz).</summary>
    public void VoiceInput(bool speaking, double wordsPerSec, double levelDb) => Post(() =>
    {
        if (speaking != _voiceSpeaking) _dirty = true;
        _voiceSpeaking = speaking; _voiceWps = wordsPerSec; _voiceLevel = levelDb;
    });

    /// <summary>Word-follow mode on/off (speech recognition drives the scroll; shows a reading-line marker).</summary>
    public void SetWordMode(bool on) => Post(() => { if (on && !_wordMode) _autoPlaying = false; _wordMode = on; _dirty = true; });

    /// <summary>Recognised speech matched this script word: glide it to the reading line.</summary>
    public void FollowWord(int index) => Post(() =>
    {
        if (!_wordMode || index < 0 || index >= _wordY.Length) return;
        _followWord = index;
        _target = Clamp(_wordY[index] - ViewHeight(Primary) * ReadLine);
        int next = index + 1;
        double fs = _style.NotesFontSize, lineH = fs * _style.NotesLineSpacing;
        _skipTo = next < _wordY.Length && _wordY[next] - _wordY[index] > lineH + fs * 0.35 + lineH * 0.5 ? next : -1;
        _skipAt = _clock.Elapsed.TotalSeconds + 0.5;
        _glideUntil = _clock.Elapsed.TotalSeconds + 1.0;
        _dirty = true;
    });

    /// <summary>Last heard words + match score, for the status line.</summary>
    public void SetVoiceText(string text) => Post(() => _voiceText = text);

    private void Moved()
    {
        if (!_wordMode || _wordY.Length == 0) return;
        double line = _target + ViewHeight(Primary) * ReadLine;
        int idx = Array.FindIndex(_wordY, y => y >= line - _style.NotesFontSize * 0.5);
        UserMoved?.Invoke(idx < 0 ? _wordY.Length : idx);
    }

    private void ComputeWordY()
    {
        var v = Primary;
        var tokens = Capture.ScriptTokens.Tokenize(_doc);
        _tokens = tokens;
        var ys = new double[tokens.Count];
        for (int i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            int li = v.ParaOf.IndexOf(t.Para);
            if (li < 0) { ys[i] = i > 0 ? ys[i - 1] : 0; continue; }
            var item = v.Layout[li];
            try
            {
                var g = item.text.BuildHighlightGeometry(new Point(0, 0), t.Char, t.Len);
                ys[i] = item.y + (g?.Bounds.Top ?? 0);
            }
            catch { ys[i] = item.y; }
        }
        _wordY = ys;
    }

    // ---------- render thread ----------
    private void PublishStyle() => CurrentStyle = _style.Clone();

    private void SetFontSizeCore(double px)
    {
        px = Math.Clamp(px, 12, 400);
        double ratio = Primary.ContentHeight > 0 ? _target / Primary.ContentHeight : 0;
        _style.NotesFontSize = px;
        LayoutAll();
        _scroll = _target = Clamp(ratio * Primary.ContentHeight);
        _dirty = true;
        PublishStyle();
    }

    private double HeaderHeight(View v) => !v.IsPrompter && _style.NotesHeader ? _h * 0.07 : 0;
    private double SideMargin(View v) => v.IsPrompter ? _style.PrompterSideMargin : _style.NotesMargin;
    private double VMargin => _style.NotesMargin * 0.5;
    private double ViewTop(View v) => VMargin + HeaderHeight(v);
    private double ViewHeight(View v) => _h - ViewTop(v) - VMargin;
    private double MaxScrollOf(View v) => Math.Max(0, v.ContentHeight - ViewHeight(v));
    private double MaxScroll => MaxScrollOf(Primary);
    private double Clamp(double y) => Math.Clamp(y, 0, MaxScroll);

    private static Brush ParseBrush(string s, Brush fallback)
    {
        try { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(s)); b.Freeze(); return b; }
        catch { return fallback; }
    }

    /// <summary>False for icon/symbol fonts that have no normal Latin letters.</summary>
    public static bool HasLetters(Typeface tf)
    {
        try
        {
            if (!tf.TryGetGlyphTypeface(out var g)) return false;
            if (g.Symbol) return false;
            return "AaZz09".All(c => g.CharacterToGlyphMap.ContainsKey(c));
        }
        catch { return false; }
    }

    private void LayoutAll()
    {
        _layoutDirty = false;
        _font = _style.NotesFont;
        var tf = new Typeface(new FontFamily(_font), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        if (!HasLetters(tf)) { _font = "Segoe UI"; tf = new Typeface(new FontFamily(_font), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal); }
        _wordCount = _doc.PlainText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        if (_notes != null) Layout(_notes, tf);
        if (_prompter != null) Layout(_prompter, tf);
        ComputeWordY();
        if (_followWord >= 0 && _followWord < _wordY.Length) _target = _wordY[_followWord] - ViewHeight(Primary) * ReadLine;
        _target = Clamp(_target);
        _scroll = Clamp(_scroll);
    }

    private void Layout(View v, Typeface tf)
    {
        v.Layout.Clear(); v.ParaOf.Clear();
        var fg = ParseBrush(v.IsPrompter ? _style.PrompterTextColor : _style.NotesTextColor, Brushes.White);
        double fs = _style.NotesFontSize, margin = SideMargin(v);
        double width = _w - 2 * margin - (!v.IsPrompter && _style.NotesScrollbar ? 20 : 0);
        double y = 0, lineH = fs * _style.NotesLineSpacing;
        for (int pi = 0; pi < _doc.Paragraphs.Count; pi++)
        {
            var p = _doc.Paragraphs[pi];
            string text = string.Concat(p.Runs.Select(r => r.Text)).Replace('\v', '\n');
            if (text.Trim().Length == 0) { y += lineH; continue; }
            double indent = (p.IndentLevel - 1) * fs * 1.2;
            FormattedText? bullet = null;
            double bulletW = 0;
            if (p.Bullet != null)
            {
                bullet = new FormattedText(p.Bullet, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, tf, fs, fg, 1.0);
                bulletW = Math.Max(fs * 1.1, bullet.Width + fs * 0.4);
            }
            var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, tf, fs, fg, 1.0)
            {
                MaxTextWidth = Math.Max(50, width - indent - bulletW),
                LineHeight = lineH,
            };
            int pos = 0;
            foreach (var r in p.Runs)
            {
                if (r.Text.Length == 0) continue;
                if (r.Bold) ft.SetFontWeight(FontWeights.Bold, pos, r.Text.Length);
                if (r.Italic) ft.SetFontStyle(FontStyles.Italic, pos, r.Text.Length);
                if (r.Underline) ft.SetTextDecorations(TextDecorations.Underline, pos, r.Text.Length);
                pos += r.Text.Length;
            }
            v.Layout.Add((ft, bullet, margin + indent + bulletW, margin + indent, y)); v.ParaOf.Add(pi);
            y += ft.Height + fs * 0.35;
        }
        v.ContentHeight = y;
    }

    private void Tick()
    {
        double now = _clock.Elapsed.TotalSeconds;
        double dt = Math.Min(0.1, now - _lastTick);
        _lastTick = now;

        if (_layoutDirty) LayoutAll();
        if (_autoPlaying && _autoSpeed != 0)
        {
            _target = Clamp(_target + _autoSpeed * dt);
            _scroll = _target;
            _dirty = true;
        }
        if (_voiceOn && !_wordMode)
        {
            // px per word for the primary feed, so scroll speed matches the words being spoken
            double pxPerWord = _wordCount > 0 ? Primary.ContentHeight / _wordCount : 0;
            double want = _voiceSpeaking ? _voiceWps * pxPerWord * _voiceScale : 0;
            _voiceSpeed += (want - _voiceSpeed) * Math.Min(1, dt * (want > _voiceSpeed ? 2.5 : 4)); // ease in, stop a bit quicker
            if (_voiceSpeed > 0.3) { _target = Clamp(_target + _voiceSpeed * dt); _scroll = _target; _dirty = true; }
            if (now - _lastVoiceStatus > 0.5) { _lastVoiceStatus = now; _dirty = true; }
        }
        else _voiceSpeed = 0;
        double ease = now < _glideUntil ? 4.5 : 14;   // word-follow moves glide; manual moves snap
        if (Math.Abs(_target - _scroll) > 0.5) { _scroll += (_target - _scroll) * Math.Min(1, dt * ease); _dirty = true; }
        else if (_scroll != _target) { _scroll = _target; _dirty = true; }

        if (_style.NotesHeader && _notes != null)
        {
            var c = DateTime.Now.ToString("h:mm:ss tt");
            if (c != _lastClock) { _lastClock = c; _dirty = true; }
        }

        if (_skipTo >= 0 && now >= _skipAt)
        {
            if (_wordMode && _voiceOn && _skipTo < _wordY.Length)
            {
                _target = Clamp(_wordY[_skipTo] - ViewHeight(Primary) * ReadLine);
                _glideUntil = now + 1.0; _dirty = true;
            }
            _skipTo = -1;
        }

        if (!_dirty) return;
        _dirty = false;
        try
        {
            double frac = MaxScroll > 0 ? _scroll / MaxScroll : 0;
            if (_notes != null) Render(_notes, _notes == Primary ? _scroll : frac * MaxScrollOf(_notes));
            if (_prompter != null) Render(_prompter, _prompter == Primary ? _scroll : frac * MaxScrollOf(_prompter));
        }
        catch (Exception ex) { Log.Write("NotesRender", ex); }

        Status = MakeStatus();
        StatusChanged?.Invoke(Status);

        if (_thumbWanted && ThumbnailReady != null && now - _lastThumb > 0.033 && Primary.Surface != null)
        {
            _lastThumb = now;
            BitmapSource src = Primary.Surface.Bitmap;
            if (_w > 2560) { double sc = 2560.0 / _w; src = new TransformedBitmap(src, new ScaleTransform(sc, sc)); }
            var enc = new JpegBitmapEncoder { QualityLevel = 92 };
            enc.Frames.Add(BitmapFrame.Create(src));
            using var ms = new MemoryStream();
            enc.Save(ms);
            ThumbnailReady?.Invoke(ms.ToArray());
        }
    }

    private NotesStatus MakeStatus() => new(_scroll, MaxScroll, _notes != null || _prompter != null ? ViewHeight(Primary) : 0,
        _notes != null || _prompter != null ? Primary.ContentHeight : 0, _style.NotesFontSize, _autoPlaying, _autoSpeed,
        _slide, _count, _w, _h, !string.IsNullOrWhiteSpace(_doc.PlainText),
        _prompter != null, _style.PrompterFlipH, _style.PrompterFlipV, _style.PrompterSideMargin,
        _voiceOn, _voiceSpeaking, _voiceWps * 60, _voiceLevel, _wordMode, _voiceText, _followWord + 1, _wordY.Length);

    private void Render(View v, double scroll)
    {
        v.Surface ??= new OffscreenSurface(_w, _h);
        var bg = ParseBrush(v.IsPrompter ? _style.PrompterBackColor : _style.NotesBackColor, Brushes.Black);
        var dim = ParseBrush(v.IsPrompter ? _style.PrompterTextColor : _style.NotesTextColor, Brushes.White).Clone(); dim.Opacity = 0.55; dim.Freeze();
        double margin = SideMargin(v);
        bool flipH = v.IsPrompter && _style.PrompterFlipH, flipV = v.IsPrompter && _style.PrompterFlipV;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            bool flip = flipH || flipV;
            if (flip) dc.PushTransform(new MatrixTransform(flipH ? -1 : 1, 0, 0, flipV ? -1 : 1, flipH ? _w : 0, flipV ? _h : 0));
            if (_count == 0)
            {
                Placeholder.Draw(dc, _w, _h, v.IsPrompter ? "Teleprompter" : "Speaker Notes", "Waiting for PowerPoint",
                    v.IsPrompter ? _style.PrompterName : _style.NotesName);
                if (flip) dc.Pop();
                goto done;
            }
            dc.DrawRectangle(bg, null, new Rect(0, 0, _w, _h));
            if (HeaderHeight(v) > 0)
            {
                double hs = HeaderHeight(v) * 0.5;
                var left = OffscreenSurface.Text(_count > 0 ? $"Slide {_slide} / {_count}" : "No slide", hs, dim, _font, FontWeights.SemiBold);
                var right = OffscreenSurface.Text(_lastClock, hs, dim, _font, FontWeights.SemiBold);
                double hy = VMargin + (HeaderHeight(v) - left.Height) / 2;
                dc.DrawText(left, new Point(margin, hy));
                dc.DrawText(right, new Point(_w - margin - right.Width, hy));
                dc.DrawRectangle(dim, null, new Rect(margin, VMargin + HeaderHeight(v) - 2, _w - 2 * margin, 2));
            }
            double top = ViewTop(v), vh = ViewHeight(v);
            dc.PushClip(new RectangleGeometry(new Rect(0, top, _w, vh)));
            dc.PushTransform(new TranslateTransform(0, top - scroll));
            foreach (var item in v.Layout)
            {
                if (item.y + item.text.Height < scroll || item.y > scroll + vh) continue;
                if (item.bullet != null) dc.DrawText(item.bullet, new Point(item.bx, item.y));
                dc.DrawText(item.text, new Point(item.x, item.y));
            }
            dc.Pop(); dc.Pop();
            if (_wordMode && _voiceOn)
            {
                // reading-line marker: small arrow at the left edge where the current word sits
                double ry = top + vh * ReadLine + _style.NotesFontSize * 0.55, s = _style.NotesFontSize * 0.28;
                double ax = Math.Max(4, margin * 0.35);
                var arrow = new StreamGeometry();
                using (var g = arrow.Open()) { g.BeginFigure(new Point(ax, ry - s), true, true); g.LineTo(new Point(ax + s * 1.3, ry), true, false); g.LineTo(new Point(ax, ry + s), true, false); }
                arrow.Freeze();
                var accent = new SolidColorBrush(Color.FromRgb(0xFF, 0xD6, 0x0A)); accent.Freeze();
                dc.DrawGeometry(accent, null, arrow);
            }
            double max = MaxScrollOf(v);
            if (!v.IsPrompter && _style.NotesScrollbar && max > 0)
            {
                double trackX = _w - margin * 0.5 - 6;
                double thumbH = Math.Max(40, vh * vh / v.ContentHeight);
                double thumbY = top + (vh - thumbH) * (scroll / max);
                var track = dim.Clone(); track.Opacity = 0.15; track.Freeze();
                dc.DrawRoundedRectangle(track, null, new Rect(trackX, top, 8, vh), 4, 4);
                dc.DrawRoundedRectangle(dim, null, new Rect(trackX, thumbY, 8, thumbH), 4, 4);
            }
            if (flip) dc.Pop();
        done:;
        }
        v.Surface.Render(dv, v.Pump);
    }

    public void Dispose()
    {
        _rt.Dispatcher.Invoke(() => _timer.Stop());
        _notes?.Pump.Dispose();
        _prompter?.Pump.Dispose();
    }
}
