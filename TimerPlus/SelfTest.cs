using System.Text.Json;

namespace TimerPlus;

/// <summary>TimerPlus.exe --test out.txt</summary>
public static class SelfTest
{
    public static string Run()
    {
        var sb = new System.Text.StringBuilder();
        int bad = 0;
        void Is(string what, object? got, object? want) { bool ok = Equals(got, want); if (!ok) bad++; sb.AppendLine($"{(ok ? "ok  " : "FAIL")} {what}: {got}{(ok ? "" : $" (wanted {want})")}"); }

        // settings from 1.0.18: the old clocks become added timers with the same ids, NDI names, labels and colours
        var old = JsonSerializer.Deserialize<Settings>("""
            {"Clocks":[{"Kind":"timer","Enabled":true,"NdiName":"Timer+ Timer"},{"Kind":"totime","Enabled":true,"NdiName":"Doors","Title":"DOORS IN"},
            {"Kind":"tod","NdiName":"Timer+ Time of day"},{"Kind":"countup","NdiName":"Timer+ Count up"},{"Kind":"production","NdiName":"Timer+ Production clock"}],
            "TargetTime":"20:15:00","ToTimeColorChange":false,"ToTimeColor":"#FF8A1F","WarnAtMin":8}
            """)!;
        old.Tidy();
        var tt = old.Find("totime")!;
        Is("converted ids", string.Join(",", old.Clocks.Select(c => c.Kind)), "timer,production,tod,totime,countup");
        Is("converted timer", $"{tt.Mode}|{tt.NdiName}|{tt.Title}|{tt.Target}|{tt.ColorChange}|{tt.Color}|{tt.WarnAtMin}|{tt.Enabled}", "totime|Doors|DOORS IN|20:15:00|False|#FF8A1F|8|True");
        Is("speaker NDI name kept", old.Find("timer")!.NdiName, "Timer+ Timer");
        old.Remove("countup"); old.Remove("timer");
        var again = old.Clone(); again.Tidy();
        Is("removed stays removed, fixed stays", string.Join(",", again.Clocks.Select(c => c.Kind)), "timer,production,tod,totime");

        var s = new Settings(); s.Tidy();
        var down = s.AddTimer(TimerMode.Down, "Break"); var up = s.AddTimer(TimerMode.Up, "Break"); var to = s.AddTimer(TimerMode.ToTime, "Doors");
        Is("names are unique", up.NdiName, "Timer+ Break 2");
        (down.WarnAtMin, down.DangerAtMin, up.WarnAtMin, up.DangerAtMin) = (10, 5, 10, 5);
        var e = new ClockEngine(s);
        string Text(string id, double t) => e.Face(id, t).Lines[0].Value;
        string Col(string id, double t) => ClockEngine.Hex(e.Face(id, t).Lines[0].Color);
        e.Set(down.Kind, 660); e.Set(up.Kind, 660);
        double t0 = ClockEngine.Now; e.Start(down.Kind); e.Start(up.Kind);
        Is("down after 61 s", Text(down.Kind, t0 + 61.5), "09:59");
        Is("down colours", Col(down.Kind, t0 + 1) + Col(down.Kind, t0 + 61.5) + Col(down.Kind, t0 + 400), s.ColorGreen + s.ColorYellow + s.ColorRed);
        Is("down over time", Text(down.Kind, t0 + 665.5), "+00:05");
        Is("up after 61 s", Text(up.Kind, t0 + 61.5), "01:01");
        Is("up colours work to the goal", Col(up.Kind, t0 + 1) + Col(up.Kind, t0 + 61.5) + Col(up.Kind, t0 + 400), s.ColorGreen + s.ColorYellow + s.ColorRed);
        down.ColorChange = up.ColorChange = false; down.Color = "#123456";
        Is("solid colour", Col(down.Kind, t0 + 400), "#123456");
        Is("speaker not affected", e.Running(ClockKind.Timer) + Text(ClockKind.Timer, t0 + 60), "False05:00");
        double b = e.NextBoundary(t0 + 10);
        Is("next picture within half a second", b > t0 + 10 && b <= t0 + 10.501, true);
        e.Pause(down.Kind); Is("paused", Text(down.Kind, t0 + 300), "11:00");
        e.Adjust(down.Kind, -60); Is("adjust", Text(down.Kind, 0), "10:00");
        e.Stop(down.Kind); Is("stop goes back", Text(down.Kind, 0), "11:00");
        e.SetRemaining(ClockKind.Timer, 42); Is("marker", Text(ClockKind.Timer, 0) + "/" + e.Timer(0).Duration, "00:42/300");
        e.SetTarget(to.Kind, DateTime.Now.AddSeconds(-30).ToString("HH:mm:ss")); Is("to time holds at 0", Text(to.Kind, ClockEngine.Now), "00:00");
        e.SetTarget(to.Kind, DateTime.Now.AddMinutes(20).ToString("HH:mm:ss")); Is("to time counts", Text(to.Kind, ClockEngine.Now)[..2] is "19" or "20", true);
        Is("to time has no start", e.Start(to.Kind), false);

        // what Companion's module reads and sends must not change
        Is("countup means the original", e.IdOf("countup", ""), "countup"); Is("custom by name", e.IdOf("custom", "break"), down.Kind);
        using var j = JsonDocument.Parse(e.StateJson(ClockEngine.Now, s.Clocks.ToDictionary(c => c.Kind, c => c.Enabled)));
        var r = j.RootElement;
        Is("state", r.GetProperty("countup").GetProperty("text").GetString() + r.GetProperty("totime").GetProperty("target").GetString() + r.GetProperty("timers").GetArrayLength(), "00:0019:305");
        s.Remove("countup"); s.Remove(up.Kind); e.ApplySettings(s);
        Is("no count up", e.IdOf("countup", "") ?? "none", "none"); Is("board without elapsed", e.Face(ClockKind.Production, 0).Lines.Count, 2);
        e.StateJson(0, new Dictionary<string, bool>());
        sb.AppendLine(bad == 0 ? "ALL OK" : $"{bad} FAILED");
        return sb.ToString();
    }
}
