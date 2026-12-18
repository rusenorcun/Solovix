using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace Solovix.Core.Engines;

public sealed record PortOwner(int Port, int ProcessId, string ProcessName, string? CommandHint);

/// <summary>
/// Finds which process is listening on a TCP port, so a "port already in use" error can say who holds it.
/// </summary>
public static class PortOwnerLookup
{
    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidListener = 3;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable, ref int pdwSize, bool bOrder, int ulAf, int tableClass, uint reserved);

    public static PortOwner? FindListener(int port)
    {
        var pid = FindPid(port, AfInet) ?? FindPid(port, AfInet6);
        if (pid is null) return null;

        string name = "?";
        string? hint = null;
        try
        {
            using var p = Process.GetProcessById(pid.Value);
            name = p.ProcessName;
            try { hint = p.MainModule?.FileName; } catch { /* access denied for other users' processes */ }
        }
        catch
        {
            // Process exited in between.
        }
        return new PortOwner(port, pid.Value, name, hint);
    }

    /// <summary>One line for the user: what holds the port, and what to do about the legacy VRAM proxy.</summary>
    public static string Describe(int port)
    {
        var owner = FindListener(port);
        if (owner is null) return $"Port {port}: no listener found.";
        var text = $"Port {port} is used by {owner.ProcessName}.exe (PID {owner.ProcessId})";
        if (owner.CommandHint is not null) text += $" — {owner.CommandHint}";
        if (owner.ProcessName.StartsWith("python", StringComparison.OrdinalIgnoreCase))
        {
            text += ". This is probably the old 'VRAM Proxy' (vram-proxy.py) task; Solovix replaces it — stop that task or change Solovix's port in Settings.";
        }
        return text;
    }

    private static int? FindPid(int port, int family)
    {
        var size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, TcpTableOwnerPidListener, 0);
        if (size <= 0) return null;

        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buffer, ref size, false, family, TcpTableOwnerPidListener, 0) != 0) return null;

            var count = Marshal.ReadInt32(buffer);
            // MIB_TCPROW_OWNER_PID: state, localAddr, localPort, remoteAddr, remotePort, pid (6 x 4 bytes).
            // MIB_TCP6ROW_OWNER_PID: localAddr[16], scope, localPort, remoteAddr[16], scope, remotePort, state, pid.
            var rowSize = family == AfInet ? 24 : 56;
            var portOffset = family == AfInet ? 8 : 20;
            var pidOffset = family == AfInet ? 20 : 52;

            for (var i = 0; i < count; i++)
            {
                var row = buffer + 4 + i * rowSize;
                var rawPort = Marshal.ReadInt32(row + portOffset);
                var localPort = (ushort)IPAddress.NetworkToHostOrder((short)(rawPort & 0xFFFF));
                if (localPort == port)
                {
                    return Marshal.ReadInt32(row + pidOffset);
                }
            }
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
