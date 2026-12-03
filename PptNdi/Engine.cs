using PptNdi.Outputs;
using PptNdi.Ppt;
using PptNdi.Remote;

namespace PptNdi;

/// <summary>Wires PowerPoint monitor -> 4 NDI outputs + notes remote.</summary>
public sealed class Engine : IAsyncDisposable
{
    public Settings Settings { get; }
    public PptMonitor Monitor { get; }
    public SlideOutput? Slide { get; }
    public NextOutput? Next { get; }
    public NotesOutput? Notes { get; }   // drives both the Notes and the Teleprompter feeds
    public RemoteServer? Remote { get; private set; }
    public PptNdi.Capture.VoiceFollow? Voice { get; private set; }
    public List<string> Errors { get; } = new();
    private readonly RenderThread _rt;

    private readonly IAppHost? _host;

    public Engine(Settings s, IAppHost? host = null)
    {
        Settings = s.Clone();
        _host = host;
        _rt = new RenderThread("Render");
        try
        {
            if (s.SlideEnabled)
            {
                Slide = new SlideOutput(Settings);
                int w = Settings.OutputWidth, h = Settings.OutputHeight;
                var still = _rt.Dispatcher.Invoke(() => Placeholder.RenderFrame(w, h, "Current Slide", "Waiting for slide show", Settings.SlideName));
                Slide.SetPlaceholder(still, w, h);
            }
        }
        catch (Exception ex) { Errors.Add("Slide: " + ex.Message); }
        try { if (s.NextEnabled) Next = new NextOutput(Settings, _rt); } catch (Exception ex) { Errors.Add("Next: " + ex.Message); }
        try { if (s.NotesEnabled || s.PrompterEnabled) Notes = new NotesOutput(Settings, _rt); } catch (Exception ex) { Errors.Add("Notes/Teleprompter: " + ex.Message); }

        if (Notes != null)
        {
            try { Voice = new PptNdi.Capture.VoiceFollow(Notes); Voice.Configure(Settings); }
            catch (Exception ex) { Errors.Add("Voice follow: " + ex.Message); }
        }

        Monitor = new PptMonitor(() => (Settings.OutputWidth, Settings.OutputHeight));
        Monitor.SnapshotChanged += snap => Slide?.OnSnapshot(snap);
        Monitor.NextChanged += n => Next?.Update(n);
        Monitor.NotesChanged += (doc, idx, count, changed) => { Notes?.SetNotes(doc, idx, count, changed); Voice?.SetScript(doc, changed); };
    }

    /// <summary>The NDI feeds that are on, with how many receivers each has.</summary>
    private List<FeedInfo> Feeds()
    {
        var l = new List<FeedInfo>();
        if (Slide != null) l.Add(new(Settings.SlideName, Slide.Connections));
        if (Next != null) l.Add(new(Settings.NextName, Next.Connections));
        if (Notes?.HasNotesFeed == true) l.Add(new(Settings.NotesName, Notes.NotesConnections));
        if (Notes?.HasPrompterFeed == true) l.Add(new(Settings.PrompterName, Notes.PrompterConnections));
        return l;
    }

    public async Task StartRemoteAsync()
    {
        try { Remote = new RemoteServer(Notes, Monitor, Settings.RemotePort, _host) { Feeds = Feeds }; await Remote.StartAsync(); }
        catch (Exception ex) { Errors.Add($"Remote (port {Settings.RemotePort}): {ex.Message}"); Remote = null; }
    }

    public async ValueTask DisposeAsync()
    {
        Monitor.Dispose();
        if (Remote != null) await Remote.DisposeAsync();
        Voice?.Dispose();
        Slide?.Dispose();
        Next?.Dispose();
        Notes?.Dispose();
        _rt.Dispose();
    }
}
