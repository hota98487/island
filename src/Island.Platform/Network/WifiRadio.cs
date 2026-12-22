using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Island.Platform.Network;

/// <summary>Состояние Wi-Fi: есть ли адаптер, включён ли он, к какой сети подключён и с каким сигналом.</summary>
public sealed record WifiStatus(bool HasAdapter, bool IsOn, string? Network, int Signal);

/// <summary>Адаптер Wi-Fi через Native Wifi API: включение, выключение и текущее подключение.</summary>
public static class WifiRadio
{
    private const int OpcodeRadioState = 4;
    private const int OpcodeCurrentConnection = 7;
    private const int MaxPhys = 64;

    public static WifiStatus Status()
    {
        var best = new WifiStatus(false, false, null, 0);
        WithInterfaces((handle, guids) =>
        {
            foreach (var itemGuid in guids)
            {
                var guid = itemGuid;
                var on = IsRadioOn(handle, ref guid, out _);
                string? network = null;
                var signal = 0;

                if (on && WlanQueryInterface(handle, ref guid, OpcodeCurrentConnection, IntPtr.Zero, out var size, out var connection, IntPtr.Zero) == 0 && connection != IntPtr.Zero)
                {
                    try
                    {
                        // WLAN_CONNECTION_ATTRIBUTES: состояние (4), режим (4), имя профиля WCHAR[256], далее атрибуты связи.
                        if (size >= 580 && Marshal.ReadInt32(connection) == 1)
                        {
                            var ssidLength = Math.Clamp(Marshal.ReadInt32(connection, 520), 0, 32);
                            var ssid = new byte[ssidLength];
                            Marshal.Copy(connection + 524, ssid, 0, ssidLength);
                            network = Encoding.UTF8.GetString(ssid);
                            if (network.Length == 0)
                                network = Marshal.PtrToStringUni(connection + 8, 256)?.TrimEnd('\0');
                            signal = Math.Clamp(Marshal.ReadInt32(connection, 576), 0, 100);
                        }
                    }
                    finally
                    {
                        WlanFreeMemory(connection);
                    }
                }

                var candidate = new WifiStatus(true, on, network, signal);
                if (!best.HasAdapter
                    || (candidate.Network is not null && best.Network is null)
                    || (candidate.IsOn && !best.IsOn && best.Network is null))
                {
                    best = candidate;
                }
            }

            return best.HasAdapter;
        });

        return best;
    }

    public static bool Set(bool on)
    {
        return WithInterfaces((handle, guids) =>
        {
            var anySuccess = false;
            var stateSize = Marshal.SizeOf<RadioState>();
            foreach (var itemGuid in guids)
            {
                var guid = itemGuid;
                _ = IsRadioOn(handle, ref guid, out var phyIndices);
                if (phyIndices.Count == 0)
                    phyIndices = [0];

                foreach (var phyIndex in phyIndices)
                {
                    var state = new RadioState { PhyIndex = phyIndex, Software = on ? 1 : 2, Hardware = 1 };
                    if (WlanSetInterface(handle, ref guid, OpcodeRadioState, stateSize, ref state, IntPtr.Zero) == 0)
                        anySuccess = true;
                }
            }

            return anySuccess;
        });
    }

    private static bool IsRadioOn(IntPtr handle, ref Guid guid, out List<int> phyIndices)
    {
        phyIndices = [];
        if (WlanQueryInterface(handle, ref guid, OpcodeRadioState, IntPtr.Zero, out var dataSize, out var radio, IntPtr.Zero) != 0 || radio == IntPtr.Zero)
            return false;

        try
        {
            // WLAN_RADIO_STATE: dwNumberOfPhys (4 байта), затем массив троек WLAN_PHY_RADIO_STATE (по 12 байт).
            if (dataSize < 16)
                return false;

            var reported = Marshal.ReadInt32(radio, 0);
            if (reported < 1)
                return false;

            var maxBySize = (dataSize - 4) / 12;
            var count = Math.Min(Math.Min(reported, maxBySize), MaxPhys);
            var anyOn = false;
            for (var i = 0; i < count; i++)
            {
                var offset = 4 + i * 12;
                var phyIndex = Marshal.ReadInt32(radio, offset);
                var software = Marshal.ReadInt32(radio, offset + 4);
                var hardware = Marshal.ReadInt32(radio, offset + 8);
                phyIndices.Add(phyIndex);
                if (software == 1 && hardware == 1)
                    anyOn = true;
            }

            return anyOn;
        }
        finally
        {
            WlanFreeMemory(radio);
        }
    }

    private static bool WithInterfaces(Func<IntPtr, IReadOnlyList<Guid>, bool> action)
    {
        try
        {
            if (WlanOpenHandle(2, IntPtr.Zero, out _, out var handle) != 0)
                return false;

            var list = IntPtr.Zero;
            try
            {
                if (WlanEnumInterfaces(handle, IntPtr.Zero, out list) != 0 || list == IntPtr.Zero)
                    return false;

                var count = Marshal.ReadInt32(list, 0);
                if (count < 1)
                    return false;

                var stride = Marshal.SizeOf<WlanInterfaceInfo>();
                var guids = new List<Guid>(count);
                for (var i = 0; i < count; i++)
                {
                    var info = Marshal.PtrToStructure<WlanInterfaceInfo>(list + 8 + i * stride);
                    guids.Add(info.InterfaceGuid);
                }

                return action(handle, guids);
            }
            finally
            {
                if (list != IntPtr.Zero)
                    WlanFreeMemory(list);
                WlanCloseHandle(handle, IntPtr.Zero);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // На машине без службы беспроводных сетей библиотеки может не быть.
            Debug.WriteLine(ex);
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanInterfaceInfo
    {
        public Guid InterfaceGuid;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string Description;

        public int State;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RadioState
    {
        public int PhyIndex;
        public int Software;
        public int Hardware;
    }

    [DllImport("wlanapi.dll")]
    private static extern int WlanOpenHandle(uint version, IntPtr reserved, out uint negotiated, out IntPtr handle);

    [DllImport("wlanapi.dll")]
    private static extern int WlanCloseHandle(IntPtr handle, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    private static extern int WlanEnumInterfaces(IntPtr handle, IntPtr reserved, out IntPtr list);

    [DllImport("wlanapi.dll")]
    private static extern int WlanQueryInterface(IntPtr handle, ref Guid guid, int opcode, IntPtr reserved, out int dataSize, out IntPtr data, IntPtr opcodeType);

    [DllImport("wlanapi.dll")]
    private static extern int WlanSetInterface(IntPtr handle, ref Guid guid, int opcode, int dataSize, ref RadioState data, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    private static extern void WlanFreeMemory(IntPtr memory);
}
