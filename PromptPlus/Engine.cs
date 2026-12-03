using PptNdi.Capture;
using PptNdi.Ndi;
using PptNdi.Outputs;
using PptNdi.Ppt;
using PptNdi.Remote;

namespace PptNdi;

/// <summary>Owns the NDI feeds, voice follow and the web remote.</summary>
public sealed class Engine : IAsyncDisposable
{
    public RenderThread Render { get; } = new("Prompt+ render");
    public PromptOutput? Output { get; private set; }
    public VoiceFollow? Voice { get; private set; }
    public RemoteServer? Remote { get; private set; }
    public string Error { get; private set; } = "";
    private NotesDoc _doc = NotesDoc.Empty;

    public void Start(Settings s, NotesDoc doc)
    {
        _doc = doc;
        if (!NdiLib.Initialize(out var err)) { Error = err; return; }
        try
        {
            Output = new PromptOutput(s, Render);
            Output.SetScript(doc, false);
            Voice = new VoiceFollow(Output);
            Voice.SetScript(doc, true);
            Voice.Configure(s);
            Error = "";
        }
        catch (Exception ex) { Error = ex.Message; Log.Write("Engine", ex); }
    }

    public async Task StartRemoteAsync(int port, IAppHost host)
    {
        if (Output == null) return;
        try
        {
            Remote = new RemoteServer(Output, d => Output.Section(d), port, host) { Feeds = () =>
            {
                var l = new List<FeedInfo>();
                if (Output.HasPrompter) l.Add(new("Prompter", Output.PrompterConnections));
                if (Output.HasDsm) l.Add(new("DSM", Output.DsmConnections));
                return l;
            } };
            await Remote.StartAsync();
        }
        catch (Exception ex) { Error = $"Web remote: port {port} unavailable ({ex.Message})"; Remote = null; }
    }

    public void SetScript(NotesDoc doc, bool keepPlace)
    {
        _doc = doc;
        Output?.SetScript(doc, keepPlace);
        Voice?.SetScript(doc, !keepPlace);
    }

    public async ValueTask DisposeAsync()
    {
        if (Remote != null) await Remote.DisposeAsync();
        Voice?.Dispose();
        Output?.Dispose();
        Render.Dispose();
    }
}
