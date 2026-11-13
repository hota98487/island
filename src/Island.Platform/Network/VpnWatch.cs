using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Island.Core.Activities;

namespace Island.Platform.Network;

public sealed class VpnWatch : IActivitySource
{
    public string Id => "vpn";

    public ActivityModel? Current { get; private set; }

    public bool IsConnected { get; private set; }

    public string? ConnectionName { get; private set; }

    public event EventHandler? Changed;

    public void Poll()
    {
        var name = FindRas() ?? FindTunnel();
        IsConnected = name is not null;
        ConnectionName = name;
        var model = name is null
            ? null
            : new ActivityModel
            {
                Id = Id,
                Kind = Island.Core.Activities.ActivityKind.Vpn,
                Title = "VPN",
                Subtitle = name,
                Priority = 40,
                IsActive = true
            };

        if (Current?.Subtitle == model?.Subtitle)
            return;

        Current = model;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public static IReadOnlyList<string> Profiles()
    {
        var list = new List<string>();
        var size = 0;
        var count = 0;
        Native.RasEnumEntries(null, null, IntPtr.Zero, ref size, ref count);
        if (size <= 0)
            return list;

        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.WriteInt32(buffer, Marshal.SizeOf<Native.RasEntryName>());
            if (Native.RasEnumEntries(null, null, buffer, ref size, ref count) != 0)
                return list;

            var stride = Marshal.SizeOf<Native.RasEntryName>();
            for (var i = 0; i < count; i++)
            {
                var entry = Marshal.PtrToStructure<Native.RasEntryName>(buffer + i * stride);
                if (!string.IsNullOrWhiteSpace(entry.EntryName))
                    list.Add(entry.EntryName);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return list;
    }

    public static void Connect(string name)
    {
        ProcessQuiet("rasdial", $"\"{name}\"");
    }

    public static void Disconnect(string name)
    {
        ProcessQuiet("rasdial", $"\"{name}\" /disconnect");
    }

    private static string? FindRas()
    {
        var bytes = Marshal.SizeOf<Native.RasConnection>();
        var count = 1;
        var size = bytes;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.WriteInt32(buffer, bytes);
            var code = Native.RasEnumConnections(buffer, ref size, ref count);
            if (code == 603)
                return null;
            if (code != 0 || count < 1)
                return null;
            var connection = Marshal.PtrToStructure<Native.RasConnection>(buffer);
            return string.IsNullOrWhiteSpace(connection.EntryName) ? "RAS" : connection.EntryName;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string? FindTunnel()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
                continue;
            var text = nic.Name + " " + nic.Description;
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Ppp
                || text.Contains("VPN", StringComparison.OrdinalIgnoreCase)
                || text.Contains("WireGuard", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Wintun", StringComparison.OrdinalIgnoreCase)
                || text.Contains("TAP", StringComparison.OrdinalIgnoreCase)
                || text.Contains("OpenVPN", StringComparison.OrdinalIgnoreCase))
                return nic.Name;
        }

        return null;
    }

    private static void ProcessQuiet(string file, string arguments)
    {
        try
        {
            Process.Start(new ProcessStartInfo(file, arguments)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
        public struct RasConnection
        {
            public int Size;
            public IntPtr Handle;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)]
            public string EntryName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 17)]
            public string DeviceType;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 129)]
            public string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string PhoneBook;
            public int SubEntry;
            public Guid Guid;
            public int Flags;
            public int Luid1;
            public int Luid2;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
        public struct RasEntryName
        {
            public int Size;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)]
            public string EntryName;
            public int Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 261)]
            public string PhoneBook;
        }

        [DllImport("rasapi32.dll", CharSet = CharSet.Unicode)]
        public static extern int RasEnumConnections(IntPtr connections, ref int size, ref int count);

        [DllImport("rasapi32.dll", CharSet = CharSet.Unicode)]
        public static extern int RasEnumEntries(string? reserved, string? phoneBook, IntPtr entries, ref int size, ref int count);
    }
}
