using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Island.Core.Activities;

namespace Island.Platform.Network;

public sealed class VpnWatch : IActivitySource, IDisposable
{
    private const int ErrorBufferTooSmall = 603;
    private const int MaxRasBufferBytes = 2 * 1024 * 1024;

    private static readonly string[] TunnelTokens =
    [
        "VPN", "WireGuard", "Wintun", "OpenVPN",
        "TAP-Windows", "TAP-NordVPN", "TAP-Proton", "TAP-Adapter", "TAPv9",
        "Tailscale", "ZeroTier", "CloudflareWARP"
    ];

    private static long _manualTrigger;

    private readonly object _gate = new();
    private int _dirty = 1;
    private long _seenTrigger;
    private bool _disposed;

    public VpnWatch()
    {
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
    }

    public string Id => "vpn";

    public ActivityModel? Current { get; private set; }

    public bool IsConnected { get; private set; }

    public string? ConnectionName { get; private set; }

    public event EventHandler? Changed;

    public void Poll() => Poll(force: false);

    public void Poll(bool force)
    {
        if (_disposed)
            return;

        var trigger = Volatile.Read(ref _manualTrigger);
        var dirty = Interlocked.Exchange(ref _dirty, 0) != 0 || trigger != _seenTrigger;
        if (!force && !dirty)
            return;

        _seenTrigger = trigger;

        var name = FindRas() ?? FindTunnel();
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

        bool changed;
        lock (_gate)
        {
            IsConnected = name is not null;
            ConnectionName = name;
            changed = Current?.Subtitle != model?.Subtitle;
            if (changed)
                Current = model;
        }

        if (changed)
            Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
    }

    public static IReadOnlyList<string> Profiles()
    {
        var list = new List<string>();
        var stride = Marshal.SizeOf<Native.RasEntryName>();
        var size = 0;
        var count = 0;
        var probe = Native.RasEnumEntries(null, null, IntPtr.Zero, ref size, ref count);
        if ((probe != 0 && probe != ErrorBufferTooSmall) || size <= 0 || size > MaxRasBufferBytes)
            return list;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.WriteInt32(buffer, stride);
                var code = Native.RasEnumEntries(null, null, buffer, ref size, ref count);
                if (code == ErrorBufferTooSmall && size > 0 && size <= MaxRasBufferBytes)
                    continue;
                if (code != 0)
                    return list;

                var maxCount = size / stride;
                var total = Math.Min(count, maxCount);
                for (var i = 0; i < total; i++)
                {
                    var entry = Marshal.PtrToStructure<Native.RasEntryName>(buffer + i * stride);
                    if (!string.IsNullOrWhiteSpace(entry.EntryName))
                        list.Add(entry.EntryName);
                }

                return list;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        return list;
    }

    public static void Connect(string name)
    {
        if (!IsSafeProfileName(name))
            return;

        Interlocked.Increment(ref _manualTrigger);
        RunRasDial(name.Trim());
    }

    public static void Disconnect(string name)
    {
        if (!IsSafeProfileName(name))
            return;

        Interlocked.Increment(ref _manualTrigger);
        RunRasDial(name.Trim(), "/disconnect");
    }

    private void OnNetworkChanged(object? sender, EventArgs e) => Interlocked.Exchange(ref _dirty, 1);

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) => Interlocked.Exchange(ref _dirty, 1);

    private static string? FindRas()
    {
        var bytes = Marshal.SizeOf<Native.RasConnection>();
        var count = 1;
        var size = bytes;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (size < bytes || size > MaxRasBufferBytes)
                return null;

            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.WriteInt32(buffer, bytes);
                var code = Native.RasEnumConnections(buffer, ref size, ref count);
                if (code == ErrorBufferTooSmall)
                    continue;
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

        return null;
    }

    private static string? FindTunnel()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;

                if (nic.NetworkInterfaceType == NetworkInterfaceType.Ppp)
                    return nic.Name;

                var text = nic.Name + " " + nic.Description;
                foreach (var token in TunnelTokens)
                {
                    if (text.Contains(token, StringComparison.OrdinalIgnoreCase))
                        return nic.Name;
                }
            }
        }
        catch (NetworkInformationException ex)
        {
            Debug.WriteLine(ex);
        }

        return null;
    }

    private static bool IsSafeProfileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        var trimmed = name.Trim();
        if (trimmed[0] is '/' or '-')
            return false;

        foreach (var ch in trimmed)
        {
            if (ch < 32)
                return false;
        }

        return true;
    }

    private static void RunRasDial(params string[] arguments)
    {
        try
        {
            var rasdial = Path.Combine(Environment.SystemDirectory, "rasdial.exe");
            var start = new ProcessStartInfo(rasdial)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);

            using var process = Process.Start(start);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Debug.WriteLine(ex);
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
