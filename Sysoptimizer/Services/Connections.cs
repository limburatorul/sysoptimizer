using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace Sysoptimizer.Services;

/// <summary>Every TCP and UDP endpoint and the process that owns it, from the tables netstat -ano reads.</summary>
public static class Connections
{
    /// <param name="State">Listening, Established, Time wait… for TCP; empty for UDP, which has no connection.</param>
    public sealed record Connection(string Process, int Pid, string Protocol, bool V6, string LocalAddress, int LocalPort, string RemoteAddress, int RemotePort, string State)
    {
        public string RemotePortText => RemotePort > 0 ? RemotePort.ToString() : "";
    }

    /// <summary>
    /// Cuts an IPv4 TCP connection, as TCPView does: both ends see it reset. Windows offers
    /// this for IPv4 only. Returns why not, or null.
    /// </summary>
    public static string? Close(Connection c)
    {
        if (c.Protocol != "TCP" || c.State is "Listening" or "") return "only a TCP connection can be closed; end the process to stop it listening";
        if (c.V6) return "Windows can't close an IPv6 connection from outside; end the process instead";
        static uint Port(int port) => (uint)(((port & 0xFF) << 8) | ((port >> 8) & 0xFF));
        var row = new TcpRow
        {
            State = 12, // MIB_TCP_STATE_DELETE_TCB
            LocalAddr = BitConverter.ToUInt32(IPAddress.Parse(c.LocalAddress).GetAddressBytes()), LocalPort = Port(c.LocalPort),
            RemoteAddr = BitConverter.ToUInt32(IPAddress.Parse(c.RemoteAddress).GetAddressBytes()), RemotePort = Port(c.RemotePort),
        };
        int error = SetTcpEntry(ref row);
        return error == 0 ? null : error == 5 ? "access denied (it needs administrator rights)" : $"Windows refused (error {error})";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TcpRow { public uint State, LocalAddr, LocalPort, RemoteAddr, RemotePort; }

    [DllImport("iphlpapi.dll")] private static extern int SetTcpEntry(ref TcpRow row);

    public static List<Connection> Read()
    {
        var names = new Dictionary<int, string>();
        foreach (var p in Process.GetProcesses()) using (p) names[p.Id] = p.Id == 0 ? "System Idle Process" : p.ProcessName;
        string NameOf(int pid) => names.GetValueOrDefault(pid, pid == 0 ? "No owning process" : $"PID {pid}");

        var list = new List<Connection>();
        Table(true, AF_INET, (row, n) =>
        {
            for (int i = 0; i < n; i++, row += 24)
            {
                int pid = Marshal.ReadInt32(row, 20);
                bool listening = Marshal.ReadInt32(row) == 2;
                list.Add(new Connection(NameOf(pid), pid, "TCP", false, V4(row + 4), Port(row + 8),
                    listening ? "" : V4(row + 12), listening ? 0 : Port(row + 16), TcpState(Marshal.ReadInt32(row))));
            }
        });
        Table(true, AF_INET6, (row, n) =>
        {
            for (int i = 0; i < n; i++, row += 56)
            {
                int state = Marshal.ReadInt32(row, 48), pid = Marshal.ReadInt32(row, 52);
                list.Add(new Connection(NameOf(pid), pid, "TCP", true, V6(row, Marshal.ReadInt32(row, 16)), Port(row + 20),
                    state == 2 ? "" : V6(row + 24, Marshal.ReadInt32(row, 40)), state == 2 ? 0 : Port(row + 44), TcpState(state)));
            }
        });
        Table(false, AF_INET, (row, n) =>
        {
            for (int i = 0; i < n; i++, row += 12)
            {
                int pid = Marshal.ReadInt32(row, 8);
                list.Add(new Connection(NameOf(pid), pid, "UDP", false, V4(row), Port(row + 4), "", 0, ""));
            }
        });
        Table(false, AF_INET6, (row, n) =>
        {
            for (int i = 0; i < n; i++, row += 28)
            {
                int pid = Marshal.ReadInt32(row, 24);
                list.Add(new Connection(NameOf(pid), pid, "UDP", true, V6(row, Marshal.ReadInt32(row, 16)), Port(row + 20), "", 0, ""));
            }
        });
        return list;
    }

    private static string V4(IntPtr p) => new IPAddress((uint)Marshal.ReadInt32(p)).ToString();

    private static string V6(IntPtr p, int scope)
    {
        var bytes = new byte[16];
        Marshal.Copy(p, bytes, 0, 16);
        return new IPAddress(bytes, (uint)scope).ToString();
    }

    /// <summary>Ports are stored in network byte order in the low 16 bits.</summary>
    private static int Port(IntPtr p)
    {
        int raw = Marshal.ReadInt32(p);
        return ((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF);
    }

    private static string TcpState(int state) => state switch
    {
        1 => "Closed", 2 => "Listening", 3 => "Syn sent", 4 => "Syn received", 5 => "Established", 6 => "Fin wait 1", 7 => "Fin wait 2",
        8 => "Close wait", 9 => "Closing", 10 => "Last ack", 11 => "Time wait", 12 => "Delete TCB", _ => "",
    };

    /// <summary>Fetches one table (sized by a first call, retried if it grew in between) and hands its rows and count to <paramref name="read"/>.</summary>
    private static void Table(bool tcp, int family, Action<IntPtr, int> read)
    {
        int size = 0;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            IntPtr buffer = size > 0 ? Marshal.AllocHGlobal(size) : IntPtr.Zero;
            try
            {
                uint result = tcp
                    ? GetExtendedTcpTable(buffer, ref size, false, family, TCP_TABLE_OWNER_PID_ALL, 0)
                    : GetExtendedUdpTable(buffer, ref size, false, family, UDP_TABLE_OWNER_PID, 0);
                if (result == ERROR_INSUFFICIENT_BUFFER) continue;
                if (result != 0) return; // that family isn't there (no IPv6): nothing to list
                read(buffer + 4, Marshal.ReadInt32(buffer));
                return;
            }
            finally { if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer); }
        }
    }

    private const int AF_INET = 2, AF_INET6 = 23, TCP_TABLE_OWNER_PID_ALL = 5, UDP_TABLE_OWNER_PID = 1;
    private const uint ERROR_INSUFFICIENT_BUFFER = 122;

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int tableClass, uint reserved);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedUdpTable(IntPtr table, ref int size, bool order, int family, int tableClass, uint reserved);
}
