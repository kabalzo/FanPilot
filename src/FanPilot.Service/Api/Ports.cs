using System.Net;
using System.Net.Sockets;

namespace FanPilot.Service.Api;

/// <summary>Whether FanPilot can listen on a port. Without its port the web server would end the whole service, and with it fan control.</summary>
internal static class Ports
{
    /// <summary>Browsers never open these ("unsafe port", the list of the Fetch standard), so the dashboard could not be reached.</summary>
    public static bool IsBlocked(int port) => port is 1719 or 1720 or 1723 or 2049 or 3659 or 4045 or 4190 or 5060 or 5061 or 6000 or 6566 or (>= 6665 and <= 6669) or 6679 or 6697 or 10080;

    public static bool IsFree(int port, bool lan)
    {
        IPAddress[] addresses = lan ? [IPAddress.IPv6Any, IPAddress.Loopback, IPAddress.IPv6Loopback] : [IPAddress.Loopback, IPAddress.IPv6Loopback]; // Windows allows "any" beside a program that has only localhost
        foreach (var address in addresses)
        {
            if (address.AddressFamily == AddressFamily.InterNetworkV6 && !Socket.OSSupportsIPv6)
            {
                if (!lan || address.Equals(IPAddress.IPv6Loopback)) continue;
                if (!CanListen(IPAddress.Any, port)) return false;
                continue;
            }
            if (!CanListen(address, port)) return false;
        }
        return true;
    }

    private static bool CanListen(IPAddress address, int port)
    {
        try
        {
            using var s = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            if (address.Equals(IPAddress.IPv6Any)) s.DualMode = true;
            s.Bind(new IPEndPoint(address, port));
            s.Listen(1);
            return true;
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressNotAvailable or SocketError.AddressFamilyNotSupported) { return true; } // no such address here
        catch (SocketException) { return false; }
    }

    /// <summary>The wanted port, or the next free one when another program keeps it for longer than a restart takes.</summary>
    public static int Choose(int wanted, bool lan)
    {
        for (int i = 0; i < 10; i++)
        {
            if (IsFree(wanted, lan)) return wanted;
            Thread.Sleep(500);
        }
        for (int p = wanted + 1; p <= 65535 && p <= wanted + 50; p++) if (!IsBlocked(p) && IsFree(p, lan)) return p;
        for (int p = 47816; p < 48816; p++) if (IsFree(p, lan)) return p;
        return wanted;
    }
}
