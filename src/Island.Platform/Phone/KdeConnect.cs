using System.Diagnostics;

namespace Island.Platform.Phone;

public sealed record PhoneDevice(string Id, string Name);

/// <summary>
/// Мост к телефону через KDE Connect. Остров сам с телефоном не разговаривает: он вызывает
/// утилиту kdeconnect-cli из установленного на компьютере KDE Connect. Уведомления с телефона
/// KDE Connect показывает как обычные уведомления Windows — их остров подхватывает сам.
/// </summary>
public static class KdeConnect
{
    private static string? _cli;
    private static bool _searched;

    /// <summary>Путь к kdeconnect-cli либо null, если KDE Connect не установлен.</summary>
    public static string? Cli
    {
        get
        {
            if (_searched)
                return _cli;

            _searched = true;
            var candidates = new List<string>
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "KDE Connect", "bin", "kdeconnect-cli.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "kdeconnect-cli.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KDE Connect", "bin", "kdeconnect-cli.exe")
            };
            foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                candidates.Add(Path.Combine(folder.Trim(), "kdeconnect-cli.exe"));

            _cli = candidates.FirstOrDefault(File.Exists);
            return _cli;
        }
    }

    public static bool IsInstalled => Cli is not null;

    /// <summary>Забывает найденный путь: пользователь мог только что установить KDE Connect.</summary>
    public static void Rescan() => _searched = false;

    /// <summary>Сопряжённые телефоны, которые сейчас в сети.</summary>
    public static async Task<IReadOnlyList<PhoneDevice>> DevicesAsync()
    {
        var (ok, output) = await RunAsync("--list-available", "--id-name-only");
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

    public static async Task<bool> RingAsync(string device) => (await RunAsync("--device", device, "--ring")).Ok;

    public static async Task<bool> SendFileAsync(string device, string path) => (await RunAsync("--device", device, "--share", path)).Ok;

    public static async Task<bool> SendTextAsync(string device, string text) => (await RunAsync("--device", device, "--share-text", text)).Ok;

    public static async Task<bool> SendClipboardAsync(string device) => (await RunAsync("--device", device, "--send-clipboard")).Ok;

    public static async Task<bool> PingAsync(string device, string message) => (await RunAsync("--device", device, "--ping-msg", message)).Ok;

    private static async Task<(bool Ok, string Output)> RunAsync(params string[] arguments)
    {
        if (Cli is not { } cli)
            return (false, "");

        try
        {
            var info = new ProcessStartInfo(cli)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8
            };
            foreach (var argument in arguments)
                info.ArgumentList.Add(argument);

            using var process = Process.Start(info);
            if (process is null)
                return (false, "");

            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var output = await process.StandardOutput.ReadToEndAsync(cancel.Token);
            await process.WaitForExitAsync(cancel.Token);
            return (process.ExitCode == 0, output);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or OperationCanceledException or IOException)
        {
            Debug.WriteLine(ex);
            return (false, "");
        }
    }
}
