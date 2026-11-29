using System.Text.Json;

namespace PptNdi.Remote;

/// <summary>Lets the web controller mirror and drive the desktop app (implemented by MainWindow).</summary>
public interface IAppHost
{
    /// <summary>Bumps whenever settings or option lists change.</summary>
    long AppVersion { get; }
    /// <summary>{"t":"app", settings, fonts, devices, fps, resolutions}</summary>
    string AppJson { get; }
    /// <summary>{"t":"appStatus", ppt, outputs[], audioPeak, errors[]}</summary>
    string StatusJson { get; }
    /// <summary>Apply Settings property values by name. restart = restart NDI outputs afterwards.</summary>
    void SetValues(JsonElement values, bool restart);
}
