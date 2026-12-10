using System;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace Showstream.Ndi;

/// <summary>Late = gaps over 1.5 × the expected one. Still = the feed only sends when the picture changes, so a low rate is normal.</summary>
public sealed record FeedHealth(double Fps, double Expected, double JitterMs, int Late, int Width, int Height, bool Still);

/// <summary>Times the frames an NDI sender really sends, over the last 10 s. One per feed name; linked into the apps that report to Sentry+.</summary>
public sealed class FeedMeter
{
    static readonly ConcurrentDictionary<string, FeedMeter> All = new();
    /// <summary>Set by apps that send only on change (Timer+).</summary>
    public static bool StillApp;
    /// <summary>This one feed sends only when its picture changes (other feeds of the app may run at a steady rate).</summary>
    public bool Still;

    readonly long[] _t = new long[1300];       // 10 s at up to 120 fps
    int _n, _w, _h; double _expected;
    readonly object _gate = new();

    public static FeedMeter For(string name) => All[name] = new FeedMeter();

    public void Mark(int w, int h, int frN, int frD)
    {
        lock (_gate) { _t[_n++ % _t.Length] = Stopwatch.GetTimestamp(); _w = w; _h = h; _expected = frD > 0 ? (double)frN / frD : 0; }
    }

    public static FeedHealth? Read(string name) => All.TryGetValue(name, out var m) ? m.Read() : null;

    FeedHealth? Read()
    {
        lock (_gate)
        {
            if (_n == 0) return null;
            long now = Stopwatch.GetTimestamp(), from = now - 10 * Stopwatch.Frequency;
            double sum = 0, sq = 0; int gaps = 0, late = 0; long next = 0, first = 0, last = _t[(_n - 1) % _t.Length];
            for (int i = _n - 1; i >= 0 && i > _n - _t.Length && _t[i % _t.Length] >= from; i--)
            {
                long at = _t[i % _t.Length];
                if (next != 0)
                {
                    double ms = (next - at) * 1000.0 / Stopwatch.Frequency;
                    sum += ms; sq += ms * ms; gaps++;
                    if (_expected > 0 && ms > 1500 / _expected) late++;
                }
                next = first = at;
            }
            // count the time since the last frame too, so a feed that has stopped drops towards 0
            double span = gaps > 0 ? Math.Max((last - first) / (double)Stopwatch.Frequency, (now - first) / (double)Stopwatch.Frequency - 1) : 0;
            double mean = gaps > 0 ? sum / gaps : 0, jitter = gaps > 1 ? Math.Sqrt(Math.Max(0, sq / gaps - mean * mean)) : 0;
            return new(Math.Round(span > 0 ? gaps / span : 0, 2), Math.Round(_expected, 2), Math.Round(jitter, 1), late, _w, _h, StillApp || Still);
        }
    }
}
