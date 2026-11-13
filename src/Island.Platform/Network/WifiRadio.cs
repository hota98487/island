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

    public static WifiStatus Status()
    {
        var status = new WifiStatus(false, false, null, 0);
        WithClient((handle, guid) =>
        {
            var on = false;
            if (WlanQueryInterface(handle, ref guid, OpcodeRadioState, IntPtr.Zero, out _, out var radio, IntPtr.Zero) == 0 && radio != IntPtr.Zero)
            {
                // WLAN_RADIO_STATE: число PHY, затем тройки (индекс, программное, аппаратное). 1 — включено.
                on = Marshal.ReadInt32(radio, 8) == 1 && Marshal.ReadInt32(radio, 12) == 1;
                WlanFreeMemory(radio);
            }

            string? network = null;
            var signal = 0;
            if (on && WlanQueryInterface(handle, ref guid, OpcodeCurrentConnection, IntPtr.Zero, out var size, out var connection, IntPtr.Zero) == 0 && connection != IntPtr.Zero)
            {
                try
                {
                    // WLAN_CONNECTION_ATTRIBUTES: состояние (4), режим (4), имя профиля WCHAR[256], далее атрибуты связи.
                    if (Marshal.ReadInt32(connection) == 1 && size >= 580)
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

            status = new WifiStatus(true, on, network, signal);
            return true;
        });
        return status;
    }

    public static bool Set(bool on)
    {
        return WithClient((handle, guid) =>
        {
            var state = new RadioState { PhyIndex = 0, Software = on ? 1 : 2, Hardware = 1 };
            return WlanSetInterface(handle, ref guid, OpcodeRadioState, Marshal.SizeOf<RadioState>(), ref state, IntPtr.Zero) == 0;
        });
    }

    private static bool WithClient(Func<IntPtr, Guid, bool> action)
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
                if (Marshal.ReadInt32(list) < 1)
                    return false;
                var guid = Marshal.PtrToStructure<Guid>(list + 8);
                return action(handle, guid);
            }
            finally
            {
                if (list != IntPtr.Zero)
                    WlanFreeMemory(list);
                WlanCloseHandle(handle, IntPtr.Zero);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or AccessViolationException)
        {
            // На машине без службы беспроводных сетей библиотеки может не быть.
            System.Diagnostics.Debug.WriteLine(ex);
            return false;
        }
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
