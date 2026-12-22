using System.Diagnostics;
using System.Text;

namespace Island.Platform.Phone;

public sealed record PhoneDevice(string Id, string Name);

/// <summary>
/// Мост к телефону через KDE Connect. Остров сам с телефоном не разговаривает: он вызывает
/// утилиту kdeconnect-cli из установленного на компьютере KDE Connect. Уведомления с телефона
/// KDE Connect показывает как обычные уведомления Windows — их остров подхватывает сам.
/// </summary>
public static class KdeConnect
{
    private static readonly object CacheLock = new();
    private static string? _cli;
    private static bool _searched;

    /// <summary>Путь к kdeconnect-cli либо null, если KDE Connect не установлен.</summary>
    public static string? Cli
    {
        get
        {
            lock (CacheLock)
            {
                if (_searched)
                    return _cli;

                _searched = true;
                var candidates = new List<string>
                {
                    // Предпочитаем защищённые системные каталоги установки вместо перезаписываемого PATH.
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "KDE Connect", "bin", "kdeconnect-cli.exe"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "KDE Connect", "bin", "kdeconnect-cli.exe"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "kdeconnect-cli.exe"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KDE Connect", "bin", "kdeconnect-cli.exe")
                };

                foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    var trimmed = folder.Trim().Trim('"');
                    if (Path.IsPathRooted(trimmed))
                        candidates.Add(Path.Combine(trimmed, "kdeconnect-cli.exe"));
                }

                _cli = candidates.FirstOrDefault(File.Exists);
                return _cli;
            }
        }
    }

    public static bool IsInstalled => Cli is not null;

    /// <summary>Забывает найденный путь: пользователь мог только что установить KDE Connect.</summary>
    public static void Rescan()
    {
        lock (CacheLock)
            _searched = false;
    }

    /// <summary>Сопряжённые телефоны, которые сейчас в сети.</summary>
    public static async Task<IReadOnlyList<PhoneDevice>> DevicesAsync()
    {
        var (ok, output) = await RunAsync("--list-available", "--id-name-only", "--").ConfigureAwait(false);
        var list = new List<PhoneDevice>();
        if (!ok)
            return list;

        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var space = line.IndexOf(' ');
            if (space > 0)
                list.Add(new PhoneDevice(line[..space], line[(space + 1)..].Trim()));
        }

        return list;
    }

    public static async Task<bool> RingAsync(string device) =>
        IsSafeDeviceId(device) && (await RunAsync($"--device={device}", "--ring", "--").ConfigureAwait(false)).Ok;

    public static async Task<bool> SendFileAsync(string device, string path) =>
        IsSafeDeviceId(device) && !string.IsNullOrWhiteSpace(path)
        && (await RunAsync($"--device={device}", $"--share={path}", "--").ConfigureAwait(false)).Ok;

    public static async Task<bool> SendTextAsync(string device, string text) =>
        IsSafeDeviceId(device)
        && (await RunAsync($"--device={device}", $"--share-text={text ?? ""}", "--").ConfigureAwait(false)).Ok;

    public static async Task<bool> SendClipboardAsync(string device) =>
        IsSafeDeviceId(device) && (await RunAsync($"--device={device}", "--send-clipboard", "--").ConfigureAwait(false)).Ok;

    public static async Task<bool> PingAsync(string device, string message) =>
        IsSafeDeviceId(device)
        && (await RunAsync($"--device={device}", $"--ping-msg={message ?? ""}", "--").ConfigureAwait(false)).Ok;

    private static bool IsSafeDeviceId(string? device)
    {
        if (string.IsNullOrWhiteSpace(device))
            return false;
        foreach (var ch in device)
        {
            if (ch < 32)
                return false;
        }

        return true;
    }

    private static async Task<(bool Ok, string Output)> RunAsync(params string[] arguments)
    {
        if (Cli is not { } cli)
            return (false, "");

        Process? process = null;
        try
        {
            var info = new ProcessStartInfo(cli)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var argument in arguments)
                info.ArgumentList.Add(argument);

            process = Process.Start(info);
            if (process is null)
                return (false, "");

            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            // Читаем stdout и stderr одновременно, чтобы избежать взаимоблокировки при заполнении буфера stderr.
            var outputTask = process.StandardOutput.ReadToEndAsync(cancel.Token);
            var errorTask = process.StandardError.ReadToEndAsync(cancel.Token);
            await Task.WhenAll(outputTask, errorTask).ConfigureAwait(false);
            await process.WaitForExitAsync(cancel.Token).ConfigureAwait(false);
            return (process.ExitCode == 0, outputTask.Result);
        }
        catch (OperationCanceledException ex)
        {
            KillQuiet(process);
            Debug.WriteLine(ex);
            return (false, "");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            KillQuiet(process);
            Debug.WriteLine(ex);
            return (false, "");
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static void KillQuiet(Process? process)
    {
        if (process is null)
            return;

        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
        }
    }
}
