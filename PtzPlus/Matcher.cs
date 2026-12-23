namespace PtzPlus;

/// <summary>What a picture looks like, in numbers the matcher can compare between cameras.</summary>
public sealed record Look(double Exposure, double Contrast, double Red, double Blue, double Saturation)
{
    public double Of(string affects) => affects switch
    {
        "exposure" => Exposure, "contrast" => Contrast, "red" => Red, "blue" => Blue, _ => Saturation,
    };

    /// <summary>How close is close enough, per measure.</summary>
    public static double Tolerance(string affects) => affects switch
    {
        "exposure" => 2.0,       // median brightness, 0-255
        "contrast" => 3.0,       // spread between the darkest and brightest 5%, 0-255
        "red" or "blue" => 0.015, // about 1.5% more or less of that colour
        _ => 0.012,              // saturation, 0-1
    };

    public static Look Average(IReadOnlyList<Look> l) => new(l.Average(x => x.Exposure), l.Average(x => x.Contrast), l.Average(x => x.Red), l.Average(x => x.Blue), l.Average(x => x.Saturation));

    /// <summary>
    /// Measures a small BGR picture inside a box (fractions of the frame). Clipped and near-black pixels are left out:
    /// they don't change when a setting moves, so they'd only drag the numbers.
    /// </summary>
    public static Look Measure(byte[] bgr, int w, int h, double x0 = 0.2, double y0 = 0.2, double x1 = 0.8, double y1 = 0.8)
    {
        int ax = (int)(w * x0), bx = Math.Max(ax + 1, (int)(w * x1)), ay = (int)(h * y0), by = Math.Max(ay + 1, (int)(h * y1));
        var hist = new int[256];
        double sr = 0, sg = 0, sb = 0, sat = 0; int n = 0, mid = 0;
        for (int y = ay; y < by; y++)
        for (int x = ax; x < bx; x++)
        {
            int i = (y * w + x) * 3;
            int b = bgr[i], g = bgr[i + 1], r = bgr[i + 2];
            int luma = (int)(0.2126 * r + 0.7152 * g + 0.0722 * b);
            hist[luma]++; n++;
            if (luma < 16 || r > 250 || g > 250 || b > 250) continue;
            int mx = Math.Max(r, Math.Max(g, b)), mn = Math.Min(r, Math.Min(g, b));
            sr += r; sg += g; sb += b; sat += (mx - mn) / (double)mx; mid++;
        }
        double Pct(double p) { int target = (int)(n * p), acc = 0; for (int v = 0; v < 256; v++) { acc += hist[v]; if (acc > target) return v; } return 255; }
        if (mid == 0) return new Look(Pct(0.5), Pct(0.95) - Pct(0.05), 0, 0, 0);
        return new Look(Pct(0.5), Pct(0.95) - Pct(0.05), Math.Log(sr / sg), Math.Log(sb / sg), sat / mid);
    }
}

/// <summary>One control's outcome, for the page.</summary>
public sealed record KnobResult(string Label, string Affects, int From, int To, double ErrorBefore, double ErrorAfter, string Note);

/// <summary>
/// Matches one camera to the reference by trial: move a control, look at the picture, move again. The brands' controls
/// don't line up number for number, so each control's effect is measured (a probe step, then secant steps) instead of calculated.
/// </summary>
public sealed class Matcher
{
    // exposure first (everything else depends on it), white balance before saturation; a second short pass tidies up what moved together
    public static readonly string[] Order = { "exposure", "contrast", "red", "blue", "saturation" };

    readonly ICamera _cam;
    readonly Func<CancellationToken, Task<Look>> _measure;
    readonly Action<string> _progress;
    public Matcher(ICamera cam, Func<CancellationToken, Task<Look>> measure, Action<string> progress) { _cam = cam; _measure = measure; _progress = progress; }

    public async Task<List<KnobResult>> Run(Look target, CancellationToken ct, int passes = 2, int maxSteps = 6)
    {
        await _cam.Prepare();
        var values = await _cam.Read();
        var results = new Dictionary<string, KnobResult>();
        for (int pass = 0; pass < passes; pass++)
        foreach (var affects in Order)
        foreach (var k in _cam.Knobs.Where(k => k.Affects == affects))
        {
            ct.ThrowIfCancellationRequested();
            if (!values.TryGetValue(k.Id, out int start)) { results[k.Id] = new(k.Label, affects, 0, 0, 0, 0, "the camera didn't report this setting"); continue; }
            _progress($"{k.Label}{(pass > 0 ? " (fine tune)" : "")}");
            var r = await One(k, start, target.Of(affects), ct, pass == 0 ? maxSteps : 3);
            values[k.Id] = r.To;
            results[k.Id] = results.TryGetValue(k.Id, out var first) ? r with { From = first.From, ErrorBefore = first.ErrorBefore } : r;
        }
        return results.Values.ToList();
    }

    async Task<KnobResult> One(Knob k, int v, double target, CancellationToken ct, int maxSteps)
    {
        double tol = Look.Tolerance(k.Affects);
        int start = v;
        double m = (await _measure(ct)).Of(k.Affects), e0 = target - m;
        int best = v; double bestErr = Math.Abs(e0);
        if (bestErr <= tol) return new(k.Label, k.Affects, v, v, e0, e0, "");

        // probe: a tenth of the range towards the target (we don't know yet which way is "up" for this brand, so try up first)
        int probe = Math.Max(k.Step, Snap(k, (k.Max - k.Min) / 10));
        double slope = 0;
        foreach (int dir in new[] { 1, -1 })
        {
            int pv = Clamp(k, v + dir * probe);
            if (pv == v) continue;
            await _cam.Set(k, pv);
            double pm = (await _measure(ct)).Of(k.Affects);
            double s = (pm - m) / (pv - v);
            if (Math.Abs(s * probe) > tol / 2) { slope = s; v = pv; m = pm; break; }
            await _cam.Set(k, v);   // no visible effect that way; put it back
        }
        if (slope == 0) { await _cam.Set(k, best); return new(k.Label, k.Affects, best, best, e0, e0, "no visible effect on this picture"); }
        if (Math.Abs(target - m) < bestErr) { best = v; bestErr = Math.Abs(target - m); }

        for (int i = 0; i < maxSteps && bestErr > tol; i++)
        {
            int nv = Clamp(k, Snap(k, (int)Math.Round(v + (target - m) / slope)));
            if (nv == v) break;   // at the end of the control's range, or the next step is smaller than one click
            await _cam.Set(k, nv);
            double nm = (await _measure(ct)).Of(k.Affects);
            double s = (nm - m) / (nv - v);
            if (Math.Sign(s) == Math.Sign(slope) && Math.Abs(s) > 1e-9) slope = s;   // keep the old slope if noise flipped it
            v = nv; m = nm;
            if (Math.Abs(target - m) < bestErr) { best = v; bestErr = Math.Abs(target - m); }
        }
        if (best != v) await _cam.Set(k, best);
        double after = Math.Sign(target - m) * bestErr;
        string note = bestErr <= tol ? "" : best == k.Min || best == k.Max ? "at the end of its range" : "as close as its steps allow";
        return new(k.Label, k.Affects, start, best, e0, after, note);
    }

    static int Clamp(Knob k, int v) => Math.Clamp(v, k.Min, k.Max);
    static int Snap(Knob k, int v) => k.Step <= 1 ? v : (int)Math.Round(v / (double)k.Step) * k.Step;
}
