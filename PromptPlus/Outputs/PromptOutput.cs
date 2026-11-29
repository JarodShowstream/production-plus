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
    bool WordMode = false, string VoiceText = "", int FollowWord = 0, int FollowTotal = 0,
    double Elapsed = 0, double Remaining = -1, string Section = "", int Paragraph = 0, int CountdownLeft = 0,
    int Words = 0);

/// <summary>
/// Renders the script to two NDI feeds:
///  • Prompter – text column inside side margins (for the hood), optional H/V mirror
///  • DSM      – its own full-width layout at its own text size, with an info bar; prompter margins don't affect it
/// The DSM follows the prompter word for word: the word on the prompter's reading line is on the DSM's too.
/// Positions are in prompter pixels: _pos = script y that sits on the reading line.
/// </summary>
public sealed unsafe class PromptOutput : IDisposable
{
    private sealed class Feed
    {
        public required NdiVideoPump Pump;
        public required bool IsDsm;
        public OffscreenSurface? Surface;
        // fast path: script pre-rendered into horizontal strips, composed by row copies each frame
        public readonly Dictionary<int, byte[]> Tiles = new();
        public readonly LinkedList<int> Lru = new();
        public int Prefetch = int.MinValue;
        public readonly List<Sprite> Markers = new();
        public byte[]? Bar; public string BarKey = "";
    }

    private sealed record Sprite(byte[] Px, int X, int Y, int W, int H);
    private const int TileH = 256;

    private sealed class Item
    {
        public required FormattedText Text;
        public FormattedText? Bullet;
        public double X, BX, Y;
        public int Para;
        public bool Heading;
        public required NotesParagraph P;
        public required Typeface Tf;
        public double Pfs;
    }

    private readonly RenderThread _rt;
    private readonly Feed? _prompter, _dsm;
    private readonly int _w, _h;
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastTick, _lastThumb, _lastPreview, _lastStatus;
    private readonly double _frameSec;
    private long _lastSent = -1;
    private double _lastDraw;

    private Settings _style;
    private NotesDoc _doc = NotesDoc.Empty;
    private readonly List<Item> _items = new();
    // DSM: separate layout + word-for-word position mapping
    private readonly List<Item> _dItems = new();
    private double _dContentH, _dWidth, _dFs;
    private double[] _dWordY = Array.Empty<double>();
    private double[] _mapP = Array.Empty<double>(), _mapD = Array.Empty<double>();
    private readonly List<(int para, double y, string title)> _sections = new();
    private double _contentH, _layoutW;
    private string _font = "Segoe UI";

    private double _pos, _target;
    private double _curSpeed, _vel;          // eased auto-scroll speed, spring velocity
    private bool _moving;
    private bool _autoPlaying;
    private double _autoSpeed;
    private double _countdownUntil;
    private double _elapsed;
    private bool _dirty = true, _layoutDirty = true;
    private string _lastClock = "";

    // voice follow
    private bool _voiceOn, _voiceSpeaking, _wordMode;
    private double _voiceScale = 1, _voiceWps, _voiceLevel = -90, _voiceSpeed, _glideUntil, _lastHeard;
    private string _voiceText = "";
    private double[] _wordY = Array.Empty<double>();
    private int _followWord = -1;
    private List<Capture.ScriptToken> _tokens = new();
    // voice follow: glide past stage directions / cues / section titles once the line before them is finished
    private int _skipTo = -1;
    private double _skipAt;

    public event Action<int>? UserMoved;
    public event Action<NotesStatus>? StatusChanged;
    public event Action<byte[]>? ThumbnailReady;
    /// <summary>Downscaled frozen copies of (prompter, dsm) for the desktop UI.</summary>
    public event Action<BitmapSource?, BitmapSource?>? PreviewReady;
    public Func<int>? ThumbDemand;
    /// <summary>Preview size/rate for the desktop UI (prompt mode asks for bigger, smoother pictures of one feed).</summary>
    public volatile float PreviewScale = 0.25f;
    public volatile float PreviewInterval = 0.066f;
    public volatile int PreviewOnly;   // 0 = both, 1 = prompter only, 2 = DSM only
    public NotesStatus Status { get; private set; }
    public Settings CurrentStyle { get; private set; }
    public int PrompterConnections => _prompter?.Pump.Sender.Connections ?? 0;
    public int DsmConnections => _dsm?.Pump.Sender.Connections ?? 0;
    public bool HasPrompter => _prompter != null;
    public bool HasDsm => _dsm != null;

    public PromptOutput(Settings s, RenderThread rt)
    {
        _rt = rt; _w = s.OutputWidth; _h = s.OutputHeight;
        _style = s.Clone(); CurrentStyle = _style.Clone();
        _autoSpeed = s.Speed;
        var (n, d) = Settings.ParseFps(s.Fps);
        try
        {
            if (s.PrompterEnabled) _prompter = new Feed { Pump = new NdiVideoPump(s.PrompterName, n, d, _w, _h), IsDsm = false };
            if (s.DsmEnabled) _dsm = new Feed { Pump = new NdiVideoPump(s.DsmName, n, d, _w, _h), IsDsm = true };
        }
        catch { _prompter?.Pump.Dispose(); throw; }
        Status = MakeStatus();
        TimerPrecision.Enable();
        _frameSec = (double)d / n;
        _timer = _rt.Dispatcher.Invoke(() =>
        {
            // draw once per output frame so every NDI frame carries a new position (no judder)
            // poll often; a new picture is drawn right after NDI sends each frame (see Tick)
            var t = new DispatcherTimer(DispatcherPriority.Render, _rt.Dispatcher) { Interval = TimeSpan.FromMilliseconds(3) };
            t.Tick += (_, _) => { try { Tick(); } catch (Exception ex) { Log.Write("PromptTick", ex); } };
            t.Start();
            return t;
        });
    }

    private void Post(Action a) => _rt.Dispatcher.InvokeAsync(a);

    // =================================================================== public API (thread-safe)

    /// <summary>New script text. keepPlace = keep the same paragraph on the reading line (live edits).</summary>
    public void SetScript(NotesDoc doc, bool keepPlace) => Post(() =>
    {
        (int para, double frac) anchor = keepPlace ? AnchorAt(_pos) : (0, 0);
        _doc = doc;
        LayoutAll();
        if (keepPlace) { _pos = _target = Clamp(FromAnchor(anchor)); }
        else { _pos = _target = 0; _elapsed = 0; _autoPlaying = false; _followWord = -1; }
        _dirty = true;
    });

    public void ApplyStyle(Settings s)
    {
        var c = s.Clone();
        Post(() =>
        {
            var anchor = AnchorAt(_pos);
            _style = c; LayoutAll();
            _pos = _target = Clamp(FromAnchor(anchor));
            _dirty = true; PublishStyle();
        });
    }

    public void ScrollBy(double dy, bool immediate) => Post(() =>
    {
        _target = Clamp(_target + dy / DsmTextScale);   // remote works in DSM-preview pixels
        if (immediate) _pos = _target;
        _dirty = true; Moved();
    });
    public void Nudge(double dy) => Post(() => { _target = Clamp(_target + dy); _dirty = true; Moved(); });
    /// <summary>Operator dragging the picture: dy in output pixels of the prompter (dsm=false) or DSM view.</summary>
    public void DragBy(double dy, bool dsm) => Post(() =>
    {
        _target = Clamp(_target + (dsm ? dy / DsmTextScale : dy));
        _pos = _target; _vel = 0; _dirty = true; Moved();
    });
    public void ScrollFraction(double f) => Post(() => { _target = Clamp(f * MaxScroll); _pos = _target; _dirty = true; Moved(); });
    public void Page(int dir) => Post(() => { _target = Clamp(_target + dir * _h * 0.6); _dirty = true; Moved(); });
    public void Line(int dir) => Post(() => { _target = Clamp(_target + dir * _style.FontSize * _style.LineSpacing); _dirty = true; Moved(); });
    public void Top() => Post(() => { _target = 0; _elapsed = 0; _autoPlaying = false; _countdownUntil = 0; _dirty = true; Moved(); });
    public void Bottom() => Post(() => { _target = MaxScroll; _dirty = true; Moved(); });
    public void ResetTimer() => Post(() => { _elapsed = 0; _dirty = true; });

    public void Section(int dir) => Post(() =>
    {
        if (_sections.Count == 0) { Page(dir); return; }
        double cur = _target;
        double? to = dir > 0
            ? _sections.Select(s => s.y).Where(y => y > cur + 2).Cast<double?>().FirstOrDefault()
            : _sections.Select(s => s.y).Where(y => y < cur - 2).Cast<double?>().LastOrDefault();
        if (to == null) to = dir > 0 ? MaxScroll : 0;
        _target = Clamp(to.Value); _glideUntil = _clock.Elapsed.TotalSeconds + 2.0; _dirty = true; Moved();
    });

    public void JumpToParagraph(int para) => Post(() =>
    {
        var it = _items.LastOrDefault(i => i.Para <= para) ?? _items.FirstOrDefault();
        _target = Clamp(it?.Y ?? 0); _dirty = true; Moved();
    });

    public void SetFontSize(double px) => Post(() => SetFontSizeCore(px));
    public void FontStep(int dir) => Post(() => SetFontSizeCore(Math.Round(_style.FontSize * (dir > 0 ? 1.1 : 1 / 1.1))));

    public void SetAuto(bool? playing, double? speed) => Post(() =>
    {
        if (speed.HasValue) { _autoSpeed = Math.Clamp(speed.Value, -1000, 1000); _style.Speed = _autoSpeed; PublishStyle(); }
        if (playing.HasValue) _autoPlaying = playing.Value;   // no count-in: scrolling starts straight away
        _dirty = true;
    });

    public void TogglePlay() => Post(() => SetAuto(!_autoPlaying, null));

    public void SetPrompter(bool? flipH, bool? flipV, double? margin) => Post(() =>
    {
        if ((flipH.HasValue && flipH.Value != _style.PrompterFlipH) || (flipV.HasValue && flipV.Value != _style.PrompterFlipV)) ClearCaches();
        if (flipH.HasValue) _style.PrompterFlipH = flipH.Value;
        if (flipV.HasValue) _style.PrompterFlipV = flipV.Value;
        if (margin.HasValue)
        {
            var a = AnchorAt(_pos);
            _style.PrompterSideMargin = Math.Clamp(margin.Value, 0, _w * 0.4);
            LayoutAll();
            _pos = _target = Clamp(FromAnchor(a));
        }
        _dirty = true; PublishStyle();
    });

    // ---- voice follow (same contract as PPT+)
    public void SetVoice(bool on, double scale) => Post(() =>
    {
        if (on && !_voiceOn) _autoPlaying = false;
        _voiceOn = on; _voiceScale = Math.Clamp(scale, 0.2, 4); _dirty = true;
    });
    public void VoiceInput(bool speaking, double wps, double levelDb) => Post(() =>
    {
        if (speaking != _voiceSpeaking) _dirty = true;
        _voiceSpeaking = speaking; _voiceWps = wps; _voiceLevel = levelDb;
    });
    public void SetWordMode(bool on) => Post(() => { if (on && !_wordMode) _autoPlaying = false; _wordMode = on; _dirty = true; });
    public void FollowWord(int index) => Post(() =>
    {
        if (!_wordMode || index < 0 || index >= _wordY.Length) return;
        _followWord = index;
        _target = Clamp(_wordY[index]);
        double nowS = _clock.Elapsed.TotalSeconds;
        // last spoken word before a block that isn't read out (direction, cue line, section title)?
        // then carry on to the next spoken line shortly after, so the presenter isn't left staring at the direction
        int next = index + 1;
        double normalStep = LineH + Fs * 0.35;   // gap to the next paragraph when nothing sits between
        _skipTo = next < _wordY.Length && _wordY[next] - _wordY[index] > normalStep + LineH * 0.5 ? next : -1;
        _skipAt = nowS + 0.5;
        _glideUntil = _clock.Elapsed.TotalSeconds + 2.0;
        _lastHeard = _clock.Elapsed.TotalSeconds;
        _dirty = true;
    });
    public void SetVoiceText(string text) => Post(() => _voiceText = text);

    // =================================================================== layout

    private double Fs => _style.FontSize;
    private double LineH => Fs * _style.LineSpacing;
    private double MaxScroll => _contentH;
    private double Clamp(double y) => Math.Clamp(y, 0, Math.Max(0, MaxScroll));
    private double PrompterMargin => Math.Clamp(_style.PrompterSideMargin, 0, _w * 0.4);
    private double DsmMargin => Math.Clamp(_style.DsmMargin, 0, _w * 0.3);
    private double DsmTextScale => Math.Clamp(_style.DsmTextScale, 0.4, 4);
    private double InfoBarH => _style.DsmInfoBar ? Math.Round(_h * 0.07) : 0;

    private void PublishStyle() => CurrentStyle = _style.Clone();

    private void SetFontSizeCore(double px)
    {
        var a = AnchorAt(_pos);
        _style.FontSize = Math.Clamp(px, 16, 400);
        LayoutAll();
        _pos = _target = Clamp(FromAnchor(a));
        _dirty = true; PublishStyle();
    }

    private (int para, double frac) AnchorAt(double y)
    {
        if (_items.Count == 0) return (0, 0);
        var it = _items.LastOrDefault(i => i.Y <= y + 0.5) ?? _items[0];
        double h = Math.Max(1, it.Text.Height);
        return (it.Para, Math.Clamp((y - it.Y) / h, 0, 1.5));
    }

    private double FromAnchor((int para, double frac) a)
    {
        if (_items.Count == 0) return 0;
        var it = _items.LastOrDefault(i => i.Para <= a.para) ?? _items[0];
        return it.Y + a.frac * Math.Max(1, it.Text.Height);
    }

    private static Brush ParseBrush(string? s, Brush fallback)
    {
        if (string.IsNullOrEmpty(s)) return fallback;
        try { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(s)); b.Freeze(); return b; }
        catch { return fallback; }
    }

    public static bool HasLetters(Typeface tf)
    {
        try
        {
            if (!tf.TryGetGlyphTypeface(out var g) || g.Symbol) return false;
            return "AaZz09".All(c => g.CharacterToGlyphMap.ContainsKey(c));
        }
        catch { return false; }
    }

    private void LayoutAll()
    {
        _layoutDirty = false;
        _font = _style.Font;
        var tf = new Typeface(new FontFamily(_font), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        if (!HasLetters(tf)) { _font = "Segoe UI"; tf = new Typeface(new FontFamily(_font), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal); }

        _layoutW = Math.Max(200, _w - 2 * PrompterMargin);
        _sections.Clear();
        _contentH = BuildItems(_items, tf, Fs, _layoutW, _sections);
        _dFs = Fs * DsmTextScale;
        _dWidth = Math.Max(200, _w - 2 * DsmMargin);
        _dContentH = BuildItems(_dItems, tf, _dFs, _dWidth, null);
        ClearCaches();
        ComputeWordY();
        if (_followWord >= 0 && _followWord < _wordY.Length) _target = _wordY[_followWord];
        _target = Clamp(_target); _pos = Clamp(_pos);
    }

    /// <summary>Lays the script out at one font size and column width. Returns the content height.</summary>
    private double BuildItems(List<Item> items, Typeface tf, double fs, double width, List<(int para, double y, string title)>? sections)
    {
        items.Clear();
        var fg = ParseBrush(_style.TextColor, Brushes.White);
        var head = ParseBrush(_style.HeadingColor, Brushes.Gold);
        var dir = ParseBrush(_style.DirectionColor, Brushes.LightBlue);
        double lineH = fs * _style.LineSpacing, y = 0;
        for (int pi = 0; pi < _doc.Paragraphs.Count; pi++)
        {
            var p = _doc.Paragraphs[pi];
            string text = NotesDoc.TextOf(p);
            if (text.Trim().Length == 0) { y += lineH * 0.6; continue; }
            double pfs = p.Direction ? fs * 0.8 : fs;
            var brush = p.Heading ? head : p.Direction ? dir : fg;
            if (p.Heading && items.Count > 0) y += fs * 0.5;

            double indent = Math.Max(0, p.IndentLevel - 1) * fs * 1.2;
            FormattedText? bullet = null; double bulletW = 0;
            if (p.Bullet != null)
            {
                bullet = new FormattedText(p.Bullet, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, tf, pfs, brush, 1.0);
                bulletW = Math.Max(pfs * 1.1, bullet.Width + pfs * 0.4);
            }
            var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, tf, pfs, brush, 1.0)
            {
                MaxTextWidth = Math.Max(50, width - indent - bulletW),
                LineHeight = pfs * _style.LineSpacing,
                TextAlignment = TextAlignment.Left,
            };
            if (p.Heading) ft.SetFontWeight(FontWeights.Bold);
            if (p.Direction) ft.SetFontStyle(FontStyles.Italic);
            int pos = 0;
            foreach (var r in p.Runs)
            {
                if (r.Text.Length == 0) continue;
                if (r.Bold) ft.SetFontWeight(FontWeights.Bold, pos, r.Text.Length);
                if (r.Italic) ft.SetFontStyle(FontStyles.Italic, pos, r.Text.Length);
                if (r.Underline) ft.SetTextDecorations(TextDecorations.Underline, pos, r.Text.Length);
                if (r.Color != null && !p.Heading && !p.Direction && !r.Cue) ft.SetForegroundBrush(ParseBrush(r.Color, brush), pos, r.Text.Length);
                if (r.Cue && !p.Heading) { ft.SetForegroundBrush(dir, pos, r.Text.Length); ft.SetFontStyle(FontStyles.Italic, pos, r.Text.Length); }
                pos += r.Text.Length;
            }
            items.Add(new Item { Text = ft, Bullet = bullet, X = indent + bulletW, BX = indent, Y = y, Para = pi, Heading = p.Heading, P = p, Tf = tf, Pfs = pfs });
            if (p.Heading) sections?.Add((pi, y, text.Trim()));
            y += ft.Height + fs * 0.35;
        }
        return y;
    }

    private void ComputeWordY()
    {
        var tokens = Capture.ScriptTokens.Tokenize(_doc);
        _tokens = tokens;
        _wordY = WordYs(_items, tokens);
        _dWordY = WordYs(_dItems, tokens);
        BuildMap();
    }

    private static double[] WordYs(List<Item> items, List<Capture.ScriptToken> tokens)
    {
        var ys = new double[tokens.Count];
        for (int i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            var item = items.FirstOrDefault(it => it.Para == t.Para);
            if (item == null) { ys[i] = i > 0 ? ys[i - 1] : 0; continue; }
            try
            {
                var g = item.Text.BuildHighlightGeometry(new Point(0, 0), t.Char, t.Len);
                ys[i] = item.Y + (g?.Bounds.Top ?? 0);
            }
            catch { ys[i] = item.Y; }
        }
        return ys;
    }

    /// <summary>
    /// Piecewise-linear prompter-y -> DSM-y map. Knots are the start of every prompter line (its first word)
    /// and every paragraph, so the word on the prompter's reading line sits on the DSM's reading line.
    /// </summary>
    private void BuildMap()
    {
        var p = new List<double> { 0 }; var d = new List<double> { 0 };
        void Add(double py, double dy)
        {
            if (py <= p[^1] + 0.01 || dy < d[^1]) return;   // keep it strictly increasing
            p.Add(py); d.Add(dy);
        }
        int ti = 0;
        for (int i = 0; i < _items.Count && i < _dItems.Count; i++)
        {
            Add(_items[i].Y, _dItems[i].Y);
            for (; ti < _tokens.Count && _tokens[ti].Para <= _items[i].Para; ti++)
                if (_tokens[ti].Para == _items[i].Para) Add(_wordY[ti], _dWordY[ti]);
        }
        Add(Math.Max(_contentH, p[^1] + 1), Math.Max(_dContentH, d[^1]));
        _mapP = p.ToArray(); _mapD = d.ToArray();
    }

    private double ToDsm(double py)
    {
        var p = _mapP; var d = _mapD;
        if (p.Length < 2) return py * DsmTextScale;
        if (py <= p[0]) return d[0] + (py - p[0]) * DsmTextScale;
        if (py >= p[^1]) return d[^1] + (py - p[^1]) * DsmTextScale;
        int i = Array.BinarySearch(p, py); if (i < 0) i = ~i - 1;
        double f = (py - p[i]) / (p[i + 1] - p[i]);
        return d[i] + f * (d[i + 1] - d[i]);
    }

    private void Moved()
    {
        if (!_wordMode || _wordY.Length == 0) return;
        int idx = Array.FindIndex(_wordY, y => y >= _target - Fs * 0.5);
        UserMoved?.Invoke(idx < 0 ? _wordY.Length : idx);
    }

    // =================================================================== tick / render

    private void Tick()
    {
        double now = _clock.Elapsed.TotalSeconds;
        double dt = Math.Min(0.1, now - _lastTick);
        _lastTick = now;
        if (_layoutDirty) LayoutAll();

        const bool counting = false;

        bool moving = false;
        // auto-scroll speed eases in/out (play, pause and speed changes never jump)
        double wantSpeed = _autoPlaying && !counting ? _autoSpeed : 0;
        _curSpeed += (wantSpeed - _curSpeed) * Math.Min(1, dt * 5);
        if (wantSpeed == 0 && Math.Abs(_curSpeed) < 0.5) _curSpeed = 0;
        if (_curSpeed != 0)
        {
            double before = _target;
            _target = Clamp(_target + _curSpeed * dt);
            _pos = _target; _vel = 0; _dirty = true; moving = true;
            if (_target == before && wantSpeed != 0 && (_target <= 0 || _target >= MaxScroll)) _curSpeed = 0;   // hit an end
        }
        if (_voiceOn && !_wordMode)
        {
            int words = Math.Max(1, _wordY.Length);
            double pxPerWord = _contentH / words;
            double want = _voiceSpeaking ? _voiceWps * pxPerWord * _voiceScale : 0;
            _voiceSpeed += (want - _voiceSpeed) * Math.Min(1, dt * (want > _voiceSpeed ? 2.5 : 4));
            if (_voiceSpeed > 0.3) { _target = Clamp(_target + _voiceSpeed * dt); _pos = _target; _dirty = true; moving = true; }
        }
        else _voiceSpeed = 0;
        if (_voiceOn && _wordMode && now - _lastHeard < 3) moving = true;
        if (moving) _elapsed += dt;

        if (now < _glideUntil)
        {
            // critically damped spring: voice-follow and section moves start and stop gently
            const double w = 5.0;
            double a = w * w * (_target - _pos) - 2 * w * _vel;
            _vel += a * dt; _pos += _vel * dt;
            if (Math.Abs(_target - _pos) < 0.3 && Math.Abs(_vel) < 3) { _pos = _target; _vel = 0; }
            _dirty = true;
        }
        else if (Math.Abs(_target - _pos) > 0.3) { _pos += (_target - _pos) * Math.Min(1, dt * 14); _vel = 0; _dirty = true; }
        else if (_pos != _target) { _pos = _target; _vel = 0; _dirty = true; }
        if (_skipTo >= 0 && now >= _skipAt)
        {
            if (_wordMode && _voiceOn && _skipTo < _wordY.Length)
            {
                _target = Clamp(_wordY[_skipTo]);
                _glideUntil = now + 2.0; _dirty = true;
            }
            _skipTo = -1;
        }
        _moving = moving || _curSpeed != 0 || Math.Abs(_target - _pos) > 0.3 || Math.Abs(_vel) > 0.5;
        if (!_moving && _pos != Math.Round(_pos)) { _pos = _target = Math.Round(_pos); _dirty = true; }   // settle on a whole pixel: crisp text

        if (_style.DsmInfoBar && _dsm != null)
        {
            var c = DateTime.Now.ToString("h:mm:ss tt");
            if (c != _lastClock) { _lastClock = c; _dirty = true; }
        }
        if (now - _lastStatus > 0.1) { _lastStatus = now; Status = MakeStatus(); StatusChanged?.Invoke(Status); }

        if (!_dirty) return;
        // lock to the NDI clock: only draw once the previous picture has gone out
        var clockPump = (_prompter ?? _dsm)?.Pump;
        long sent = clockPump != null ? Interlocked.Read(ref clockPump.Sent) : 0;
        if (sent == _lastSent && now - _lastDraw < _frameSec * 1.5) return;
        _lastSent = sent; _lastDraw = now;
        _dirty = false;
        try
        {
            if (_prompter != null) Render(_prompter, now);
            if (_dsm != null) Render(_dsm, now);
        }
        catch (Exception ex) { Log.Write("PromptRender", ex); }

        // pre-draw the next strip in the direction of travel (one per frame) so new text never stalls a frame
        foreach (var f in new[] { _prompter, _dsm })
            if (f != null && f.Prefetch != int.MinValue && !f.Tiles.ContainsKey(f.Prefetch)) { try { Tile(f, f.Prefetch); } catch { } break; }

        if (PreviewReady != null && now - _lastPreview > PreviewInterval)
        {
            _lastPreview = now;
            int only = PreviewOnly; double sc = PreviewScale;
            PreviewReady(only == 2 ? null : Snapshot(_prompter, sc, _style.PrompterFlipH, _style.PrompterFlipV), only == 1 ? null : Snapshot(_dsm, sc));
        }
        var thumbFeed = _dsm ?? _prompter;
        if (ThumbnailReady != null && (ThumbDemand?.Invoke() ?? 1) > 0 && now - _lastThumb > 0.05 && thumbFeed?.Surface != null)
        {
            _lastThumb = now;
            BitmapSource src = FrameSource(thumbFeed);
            double sc = Math.Min(1, 1280.0 / _w);
            if (sc < 1) src = new TransformedBitmap(src, new ScaleTransform(sc, sc));
            var enc = new JpegBitmapEncoder { QualityLevel = 85 };
            enc.Frames.Add(BitmapFrame.Create(src));
            using var ms = new MemoryStream();
            enc.Save(ms);
            ThumbnailReady?.Invoke(ms.ToArray());
        }
    }

    private static BitmapSource FrameSource(Feed f) =>
        BitmapSource.Create(f.Surface!.Width, f.Surface.Height, 96, 96, PixelFormats.Pbgra32, null, f.Surface.Buffer, f.Surface.Width * 4);

    /// <summary>Small preview by point-sampling the composed frame (cheap enough to do while scrolling).</summary>
    private static BitmapSource? Snapshot(Feed? f, double scale, bool unflipH = false, bool unflipV = false)
    {
        if (f?.Surface == null) return null;
        int sw = f.Surface.Width, sh = f.Surface.Height, step = Math.Max(1, (int)Math.Round(1 / scale));
        int w = sw / step, h = sh / step;
        var px = new int[w * h];
        int n = step * step;
        fixed (byte* s0 = f.Surface.Buffer)
        {
            // box-filter downscale: averaging keeps small text legible (point sampling made it jagged)
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int b = 0, g = 0, r = 0;
                    for (int yy = 0; yy < step; yy++)
                    {
                        byte* p = s0 + ((long)(y * step + yy) * sw + x * step) * 4;
                        for (int xx = 0; xx < step; xx++, p += 4) { b += p[0]; g += p[1]; r += p[2]; }
                    }
                    int ox = unflipH ? w - 1 - x : x, oy = unflipV ? h - 1 - y : y;   // operator sees the prompter unmirrored
                    px[oy * w + ox] = (b / n) | ((g / n) << 8) | ((r / n) << 16);
                }
        }
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, px, w * 4);
        bmp.Freeze();
        return bmp;
    }

    private (string title, int index) CurrentSection()
    {
        int idx = -1;
        for (int i = 0; i < _sections.Count; i++) if (_sections[i].y <= _pos + Fs) idx = i;
        return idx < 0 ? ("", 0) : (_sections[idx].title, idx + 1);
    }

    private double RemainingSeconds()
    {
        if (_wordY.Length == 0) return -1;
        int left = _wordY.Count(y => y > _pos);
        double wps;
        if (_voiceOn && !_wordMode && _voiceWps > 0.2) wps = _voiceWps;
        else if (_autoPlaying && _autoSpeed > 0 && _contentH > 0) wps = _autoSpeed / (_contentH / _wordY.Length);
        else wps = 2.5;   // 150 wpm
        return left / Math.Max(0.1, wps);
    }

    private static string Mmss(double s) { if (s < 0) return "--:--"; var t = TimeSpan.FromSeconds(Math.Round(s)); return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss"); }

    private NotesStatus MakeStatus()
    {
        var (title, si) = CurrentSection();
        int cd = _countdownUntil > 0 ? (int)Math.Ceiling(_countdownUntil - _clock.Elapsed.TotalSeconds) : 0;
        var it = _items.LastOrDefault(i => i.Y <= _pos + 0.5);
        return new(_pos, MaxScroll, _h * 0.6, _contentH, Fs, _autoPlaying, _autoSpeed, si, _sections.Count, _w, _h,
            _doc.Paragraphs.Count > 0, _prompter != null, _style.PrompterFlipH, _style.PrompterFlipV, _style.PrompterSideMargin,
            _voiceOn, _voiceSpeaking, _voiceWps * 60, _voiceLevel, _wordMode, _voiceText, _followWord + 1, _wordY.Length,
            _elapsed, RemainingSeconds(), title, it?.Para ?? 0, Math.Max(0, cd), _wordY.Length);
    }

    private void Render(Feed f, double now)
    {
        f.Surface ??= new OffscreenSurface(_w, _h);
        if (_doc.Paragraphs.Count > 0)
        {
            if (f.IsDsm) ComposeDsm(f); else ComposePrompter(f);
            fixed (byte* pb = f.Surface.Buffer) f.Pump.Publish((IntPtr)pb, _w, _h, _w * 4);
            return;
        }
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            if (_doc.Paragraphs.Count == 0)
            {
                Placeholder.Draw(dc, _w, _h, f.IsDsm ? "DSM" : "Prompter", "Waiting for a script", f.IsDsm ? _style.DsmName : _style.PrompterName);
            }
        }
        f.Surface.Render(dv, f.Pump);
    }

    private void DrawText(DrawingContext dc, bool dsm, double vis0, double vis1)
    {
        // caller has set up a transform so that layout coordinates can be used directly
        var items = dsm ? _dItems : _items;
        double fs = dsm ? _dFs : Fs, width = dsm ? _dWidth : _layoutW, contentH = dsm ? _dContentH : _contentH;
        var line = ParseBrush(_style.HeadingColor, Brushes.Gold).Clone(); line.Opacity = 0.5; line.Freeze();
        foreach (var it in items)
        {
            if (it.Y + it.Text.Height < vis0 || it.Y > vis1) continue;
            if (it.Heading) dc.DrawRectangle(line, null, new Rect(0, it.Y - fs * 0.28, width, Math.Max(2, fs * 0.05)));
            if (it.Bullet != null) dc.DrawText(it.Bullet, new Point(it.BX, it.Y));
            dc.DrawText(it.Text, new Point(it.X, it.Y));
        }
        if (contentH < vis1)
        {
            var dim = ParseBrush(_style.TextColor, Brushes.White).Clone(); dim.Opacity = 0.35; dim.Freeze();
            var end = OffscreenSurface.Text("■  END  ■", fs * 0.7, dim, _font, FontWeights.SemiBold);
            dc.DrawText(end, new Point((width - end.Width) / 2, contentH + fs * 0.6));
        }
    }

    private void DrawMarker(DrawingContext dc, double x, double y, double s, bool pointRight)
    {
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            if (pointRight) { c.BeginFigure(new Point(x, y - s), true, true); c.LineTo(new Point(x + s * 1.3, y), true, false); c.LineTo(new Point(x, y + s), true, false); }
            else { c.BeginFigure(new Point(x + s * 1.3, y - s), true, true); c.LineTo(new Point(x, y), true, false); c.LineTo(new Point(x + s * 1.3, y + s), true, false); }
        }
        g.Freeze();
        dc.DrawGeometry(ParseBrush(_style.MarkerColor, Brushes.Gold), null, g);
    }

    private void DrawInfoBar(DrawingContext dc, double bar, bool progress = true)
    {
        var panel = new SolidColorBrush(Color.FromRgb(0x12, 0x16, 0x18)); panel.Freeze();
        dc.DrawRectangle(panel, null, new Rect(0, 0, _w, bar));
        var dim = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)); dim.Freeze();
        var accent = ParseBrush(_style.MarkerColor, Brushes.Gold);
        double fs = bar * 0.42, m = Math.Max(DsmMargin, bar * 0.4), cy = bar / 2;

        var (title, si) = CurrentSection();
        string left = _sections.Count > 0 ? (si > 0 ? $"{si}/{_sections.Count}  {title}" : "Intro") : "";
        string state = _countdownUntil > 0 ? "● STARTING" : _autoPlaying ? "▶ " : _voiceOn ? "🎙 " : "❚❚ ";
        var mid = OffscreenSurface.Text(state + Mmss(_elapsed), fs, _autoPlaying || _voiceOn ? accent : dim, "Cascadia Mono, Consolas", FontWeights.SemiBold);
        var rem = RemainingSeconds();
        var right = OffscreenSurface.Text((rem >= 0 ? $"≈{Mmss(rem)} left   " : "") + _lastClock, fs, dim, "Cascadia Mono, Consolas", FontWeights.SemiBold);
        var l = OffscreenSurface.Text(left, fs, dim, _font, FontWeights.SemiBold);
        l.MaxTextWidth = Math.Max(10, _w / 2 - mid.Width / 2 - m * 2); l.MaxLineCount = 1; l.Trimming = TextTrimming.CharacterEllipsis;
        dc.DrawText(l, new Point(m, cy - l.Height / 2));
        dc.DrawText(mid, new Point((_w - mid.Width) / 2, cy - mid.Height / 2));
        dc.DrawText(right, new Point(_w - m - right.Width, cy - right.Height / 2));

        if (!progress) return;
        // progress line
        double frac = MaxScroll > 0 ? _pos / MaxScroll : 0;
        var track = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)); track.Freeze();
        dc.DrawRectangle(track, null, new Rect(0, bar - 3, _w, 3));
        dc.DrawRectangle(accent, null, new Rect(0, bar - 3, _w * frac, 3));
    }



    // =================================================================== fast path (strip cache)

    private RenderTargetBitmap? _tileRtb;

    private void ClearCaches()
    {
        foreach (var f in new[] { _prompter, _dsm })
        {
            if (f == null) continue;
            f.Tiles.Clear(); f.Lru.Clear(); f.Markers.Clear(); f.Bar = null; f.BarKey = "";
        }
    }

    private int MaxTiles => Math.Max(8, (int)(96L * 1024 * 1024 / ((long)_w * TileH * 4)));

    private byte[] Tile(Feed f, int k)
    {
        if (f.Tiles.TryGetValue(k, out var t)) { f.Lru.Remove(k); f.Lru.AddFirst(k); return t; }
        t = RenderTile(f.IsDsm, k);
        f.Tiles[k] = t; f.Lru.AddFirst(k);
        while (f.Lru.Count > MaxTiles) { f.Tiles.Remove(f.Lru.Last!.Value); f.Lru.RemoveLast(); }
        return t;
    }

    /// <summary>One full-width strip of the feed: rows [k*TileH, (k+1)*TileH) of the scrolling text, in output pixels.</summary>
    private byte[] RenderTile(bool dsm, int k)
    {
        _tileRtb ??= new RenderTargetBitmap(_w, TileH, 96, 96, PixelFormats.Pbgra32);
        double m = dsm ? DsmMargin : PrompterMargin, fs = dsm ? _dFs : Fs;
        double top = (double)k * TileH;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(ParseBrush(_style.BackColor, Brushes.Black), null, new Rect(0, 0, _w, TileH));
            bool fh = !dsm && _style.PrompterFlipH;
            if (fh) dc.PushTransform(new MatrixTransform(-1, 0, 0, 1, _w, 0));
            dc.PushTransform(new TranslateTransform(m, -top));
            DrawText(dc, dsm, top - fs * 1.5, top + TileH + fs * 1.5);
            dc.Pop();
            if (fh) dc.Pop();
        }
        _tileRtb.Clear();
        _tileRtb.Render(dv);
        var buf = new byte[_w * TileH * 4];
        _tileRtb.CopyPixels(buf, _w * 4, 0);
        return buf;
    }

    private static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);

    /// <summary>
    /// Copy output rows [r0, r1) from strips, where output row r shows strip row (r + shift). A fractional
    /// shift blends neighbouring rows (sub-pixel motion); rows are split across cores.
    /// </summary>
    private void CopyRows(Feed f, byte[] dst, int r0, int r1, double shift, bool flipV)
    {
        int bs = (int)Math.Floor(shift);
        int q = (int)Math.Round((shift - bs) * 4);          // quarter-pixel steps: smooth, and cheap with SIMD averages
        if (q == 4) { bs++; q = 0; }
        int k0 = FloorDiv(r0 + bs, TileH), k1 = FloorDiv(r1 + bs, TileH);   // +1 row for blending
        var tiles = new byte[k1 - k0 + 1][];
        for (int k = k0; k <= k1; k++) tiles[k - k0] = Tile(f, k);   // strips are drawn on this (render) thread
        int dir = _curSpeed < 0 || _vel < -1 ? -1 : 1;
        f.Prefetch = dir > 0 ? k1 + 1 : k0 - 1;
        int row = _w * 4, h = _h, w = _w;
        System.Threading.Tasks.Parallel.For(0, 8, part =>
        {
            int a0 = r0 + (r1 - r0) * part / 8, a1 = r0 + (r1 - r0) * (part + 1) / 8;
            fixed (byte* d0 = dst)
            {
                for (int r = a0; r < a1; r++)
                {
                    int src = r + bs;
                    int ka = FloorDiv(src, TileH), ta = src - ka * TileH;
                    int outRow = flipV ? h - 1 - r : r;
                    uint* d = (uint*)(d0 + (long)outRow * row);
                    fixed (byte* sa0 = tiles[ka - k0])
                    {
                        uint* sa = (uint*)(sa0 + (long)ta * row);
                        if (q == 0) { Buffer.MemoryCopy(sa, d, row, row); continue; }
                        int srcB = src + 1, kb = FloorDiv(srcB, TileH), tb = srcB - kb * TileH;
                        fixed (byte* sb0 = tiles[kb - k0])
                        {
                            byte* pa = (byte*)sa, pb = sb0 + (long)tb * row, pd = (byte*)d;
                            BlendRow(pa, pb, pd, row, q);
                        }
                    }
                }
            }
        });
    }

    /// <summary>dst = a + (b-a)*q/4 using byte averages (AVX2 where available).</summary>
    private static void BlendRow(byte* a, byte* b, byte* d, int n, int q)
    {
        int i = 0;
        if (System.Runtime.Intrinsics.X86.Avx2.IsSupported)
        {
            for (; i + 32 <= n; i += 32)
            {
                var va = System.Runtime.Intrinsics.X86.Avx.LoadVector256(a + i);
                var vb = System.Runtime.Intrinsics.X86.Avx.LoadVector256(b + i);
                var m = System.Runtime.Intrinsics.X86.Avx2.Average(va, vb);
                var r = q == 2 ? m : q == 1 ? System.Runtime.Intrinsics.X86.Avx2.Average(va, m) : System.Runtime.Intrinsics.X86.Avx2.Average(vb, m);
                System.Runtime.Intrinsics.X86.Avx.Store(d + i, r);
            }
        }
        for (; i < n; i++)
        {
            int m = (a[i] + b[i] + 1) >> 1;
            d[i] = (byte)(q == 2 ? m : q == 1 ? (a[i] + m + 1) >> 1 : (b[i] + m + 1) >> 1);
        }
    }

    private void ComposePrompter(Feed f)
    {
        var buf = f.Surface!.Buffer;
        int readY = (int)Math.Round(_h * _style.ReadingLine);
        double shift = (_moving ? _pos : Math.Round(_pos)) - readY;
        CopyRows(f, buf, 0, _h, shift, _style.PrompterFlipV);
        if (_style.ReadingMarker)
        {
            if (f.Markers.Count == 0) BuildPrompterMarkers(f);
            foreach (var sp in f.Markers) Blend(buf, sp);
        }
    }

    private void ComposeDsm(Feed f)
    {
        var buf = f.Surface!.Buffer;
        int bar = (int)InfoBarH;
        int readY = bar + (int)Math.Round((_h - bar) * _style.ReadingLine);
        double dpos = ToDsm(_pos);
        double shift = (_moving ? dpos : Math.Round(dpos)) - readY;
        CopyRows(f, buf, bar, _h, shift, false);
        if (bar > 0) DrawBarFast(f, buf, bar);
        if (_style.ReadingMarker)
        {
            if (f.Markers.Count == 0) BuildDsmMarker(f, readY);
            foreach (var sp in f.Markers) Blend(buf, sp);
        }
    }

    private Sprite RenderSprite(Rect bounds, Action<DrawingContext> draw, System.Windows.Media.Effects.Effect? fx = null)
    {
        int x = (int)Math.Floor(bounds.Left), y = (int)Math.Floor(bounds.Top);
        int w = Math.Max(1, (int)Math.Ceiling(bounds.Right) - x), h = Math.Max(1, (int)Math.Ceiling(bounds.Bottom) - y);
        var dv = new DrawingVisual { Effect = fx };
        using (var dc = dv.RenderOpen()) { dc.PushTransform(new TranslateTransform(-x, -y)); draw(dc); dc.Pop(); }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var px = new byte[w * h * 4];
        rtb.CopyPixels(px, w * 4, 0);
        return new Sprite(px, x, y, w, h);
    }

    private void BuildPrompterMarkers(Feed f)
    {
        double readY = _h * _style.ReadingLine, m = PrompterMargin;
        double s = Fs * 0.3, my = readY + Fs * 0.6;
        double lx = m > s * 3 ? m - s * 2.6 : 6, rx = m > s * 3 ? _w - m + s * 1.3 : _w - s * 1.3 - 6;
        bool fh = _style.PrompterFlipH, fv = _style.PrompterFlipV;
        var mt = new Matrix(fh ? -1 : 1, 0, 0, fv ? -1 : 1, fh ? _w : 0, fv ? _h : 0);
        foreach (var (x, right) in new[] { (lx, true), (rx, false) })
        {
            var r = new Rect(x - 2, my - s - 2, s * 1.3 + 4, s * 2 + 4);
            r.Transform(mt);
            double xx = x; bool rr = right;
            f.Markers.Add(RenderSprite(r, dc => { dc.PushTransform(new MatrixTransform(mt)); DrawMarker(dc, xx, my, s, rr); dc.Pop(); }));
        }
    }

    private void BuildDsmMarker(Feed f, double readY)
    {
        double m = DsmMargin;
        double s = _dFs * 0.3, my = readY + _dFs * 0.6, x = Math.Max(4, m * 0.5 - s * 0.65);
        f.Markers.Add(RenderSprite(new Rect(x - 2, my - s - 2, s * 1.3 + 4, s * 2 + 4), dc => DrawMarker(dc, x, my, s, true)));
    }

    /// <summary>Premultiplied alpha blend of a sprite onto the frame.</summary>
    private void Blend(byte[] dst, Sprite sp) => Blend(dst, sp, 0, 1);

    private void Blend(byte[] dst, Sprite sp, int dy, double alpha)
    {
        int al = (int)Math.Round(Math.Clamp(alpha, 0, 1) * 256);
        if (al <= 0) return;
        fixed (byte* d0 = dst) fixed (byte* s0 = sp.Px)
        {
            for (int y = 0; y < sp.H; y++)
            {
                int oy = sp.Y + y + dy; if (oy < 0 || oy >= _h) continue;
                for (int x = 0; x < sp.W; x++)
                {
                    int ox = sp.X + x; if (ox < 0 || ox >= _w) continue;
                    byte* s = s0 + (y * sp.W + x) * 4;
                    int a = s[3] * al >> 8; if (a == 0) continue;
                    byte* d = d0 + ((long)oy * _w + ox) * 4;
                    int ia = 255 - a;
                    d[0] = (byte)Math.Min(255, (s[0] * al >> 8) + d[0] * ia / 255); d[1] = (byte)Math.Min(255, (s[1] * al >> 8) + d[1] * ia / 255);
                    d[2] = (byte)Math.Min(255, (s[2] * al >> 8) + d[2] * ia / 255); d[3] = 255;
                }
            }
        }
    }

    /// <summary>Info bar: text re-rendered only when it changes (about once a second), progress line drawn directly.</summary>
    private void DrawBarFast(Feed f, byte[] buf, int bar)
    {
        var (title, si) = CurrentSection();
        var rem = RemainingSeconds();
        string key = $"{si}|{title}|{_autoPlaying}|{_voiceOn}|{_countdownUntil > 0}|{Mmss(_elapsed)}|{(rem >= 0 ? Mmss(rem) : "")}|{_lastClock}|{bar}";
        if (f.Bar == null || key != f.BarKey)
        {
            var rtb = new RenderTargetBitmap(_w, bar, 96, 96, PixelFormats.Pbgra32);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen()) DrawInfoBar(dc, bar, progress: false);
            rtb.Render(dv);
            f.Bar = new byte[_w * bar * 4];
            rtb.CopyPixels(f.Bar, _w * 4, 0);
            f.BarKey = key;
        }
        Buffer.BlockCopy(f.Bar, 0, buf, 0, f.Bar.Length);
        // progress line (bottom 3 rows of the bar)
        var acc = ParseBrush(_style.MarkerColor, Brushes.Gold) is SolidColorBrush sb ? sb.Color : Colors.Gold;
        double frac = MaxScroll > 0 ? Math.Clamp(_pos / MaxScroll, 0, 1) : 0;
        int fill = (int)(_w * frac);
        fixed (byte* d0 = buf)
            for (int y = bar - 3; y < bar; y++)
            {
                byte* row = d0 + (long)y * _w * 4;
                for (int x = 0; x < _w; x++)
                {
                    byte* d = row + x * 4;
                    if (x < fill) { d[0] = acc.B; d[1] = acc.G; d[2] = acc.R; }
                    else { d[0] = 0x3A; d[1] = 0x3D; d[2] = 0x3E; }
                    d[3] = 255;
                }
            }
    }

    public void Dispose()
    {
        _rt.Dispatcher.Invoke(() => _timer.Stop());
        _prompter?.Pump.Dispose();
        _dsm?.Pump.Dispose();
    }
}

/// <summary>1 ms system timer resolution while Prompt+ runs, so frame timers fire on time.</summary>
internal static class TimerPrecision
{
    [System.Runtime.InteropServices.DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    private static bool _on;
    public static void Enable() { if (_on) return; _on = true; try { timeBeginPeriod(1); } catch { } }
}
