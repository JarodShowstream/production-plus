using System;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;

namespace Showstream.Ndi;

/// <summary>NDI's connection count is per connection (a vMix input opens 2 or 3), so receivers are counted as the distinct PCs
/// connected to a feed's TCP port instead. Receivers on this PC count as one.</summary>
public static class NdiReceivers
{
    static long _at = -10_000; // so the first call reads the table (long.MinValue would overflow the age check)
    static TcpConnectionInformation[] _snap = Array.Empty<TcpConnectionInformation>();
    static IPAddress[]? _own;
    static readonly object Gate = new();

    /// <summary>The port in an NDI source URL such as "10.0.0.103:5962" (first address if several), or 0.</summary>
    public static int PortOf(string? url)
    {
        var first = (url ?? "").Split(',')[0].Trim();
        int i = first.LastIndexOf(':');
        return i > 0 && int.TryParse(first[(i + 1)..], out int p) ? p : 0;
    }

    public static int Pcs(int port)
    {
        if (port <= 0) return 0;
        TcpConnectionInformation[] snap;
        lock (Gate)
        {
            long now = Environment.TickCount64;
            if (now - _at > 1000)
            {
                try { _snap = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections(); } catch { _snap = Array.Empty<TcpConnectionInformation>(); }
                _at = now;
            }
            snap = _snap;
            if (_own == null) try { _own = Dns.GetHostAddresses(Dns.GetHostName()); } catch { _own = Array.Empty<IPAddress>(); }
        }
        return snap.Where(c => c.State == TcpState.Established && c.LocalEndPoint.Port == port)
            .Select(c => { var a = c.RemoteEndPoint.Address; if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4(); return IPAddress.IsLoopback(a) || _own!.Contains(a) ? "this PC" : a.ToString(); })
            .Distinct().Count();
    }
}
