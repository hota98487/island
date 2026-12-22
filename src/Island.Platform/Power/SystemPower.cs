using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Island.Platform.Power;

/// <summary>Системные действия командной строки: сон, выключение и перезагрузка с отсрочкой, корзина.</summary>
public static class SystemPower
{
    /// <summary>Сколько секунд Windows ждёт перед выключением — за это время его можно отменить.</summary>
    public const int ShutdownDelay = 30;

    /// <summary>Усыпляет компьютер. Вызывать не с потока интерфейса: возвращается только после пробуждения.</summary>
    public static bool Sleep() => SetSuspendState(false, false, false);

    /// <summary>Назначает выключение или перезагрузку через <see cref="ShutdownDelay"/> секунд.</summary>
    public static bool Shutdown(bool restart)
    {
        return Run(restart ? "/r" : "/s", "/t", ShutdownDelay.ToString());
    }

    /// <summary>Отменяет назначенное выключение.</summary>
    public static bool CancelShutdown() => Run("/a");

    /// <summary>Сколько в корзине объектов и байт. null — узнать не удалось.</summary>
    public static (long Items, long Bytes)? RecycleBin()
    {
        var info = new RecycleInfo { Size = Marshal.SizeOf<RecycleInfo>() };
        return SHQueryRecycleBin(null, ref info) == 0 ? (info.Items, info.Bytes) : null;
    }

    /// <summary>Очищает корзину. Подтверждение спрашивает сама Windows.</summary>
    public static bool EmptyRecycleBin(IntPtr owner) => SHEmptyRecycleBin(owner, null, 0) == 0;

    private static bool Run(params string[] arguments)
    {
        try
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);

            using var process = Process.Start(start);
            return process is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    // Остров собирается только под x64: там у структуры обычное выравнивание по восемь байт.
    [StructLayout(LayoutKind.Sequential)]
    private struct RecycleInfo
    {
        public int Size;
        public long Bytes;
        public long Items;
    }

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SetSuspendState([MarshalAs(UnmanagedType.U1)] bool hibernate, [MarshalAs(UnmanagedType.U1)] bool force, [MarshalAs(UnmanagedType.U1)] bool disableWakeEvents);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? root, ref RecycleInfo info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr owner, string? root, uint flags);
}
