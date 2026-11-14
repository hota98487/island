using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using Island.App.Host;
using Island.App.Overlay;
using Island.Core.Settings;

namespace Island.App;

/// <summary>
/// Запуск приложения. Остров работает в одном экземпляре; повторный запуск с параметром
/// «--cmd …» передаёт команду уже работающему и завершается.
/// Параметры: --cmd "команда; команда" · --demo · --offscreen.
/// </summary>
public partial class App : Application
{
    private static readonly object LogGate = new();

    /// <summary>
    /// Истина в проверочном режиме (--offscreen): все окна открываются за пределами экрана
    /// и не забирают фокус, а интерфейс снимается в файлы командой snap.
    /// </summary>
    public static bool Offscreen { get; private set; }

    private Mutex? _mutex;
    private bool _ownsMutex;
    private IslandServices? _services;
    private IslandWindow? _window;
    private CancellationTokenSource? _pipeCancel;

    /// <summary>Пишет ошибку в island.log рядом с данными. Оверлей не должен падать из-за сбоя одного кадра.</summary>
    public static void Log(Exception exception)
    {
        try
        {
            lock (LogGate)
            {
                var path = Path.Combine(AppPaths.Data, "island.log");
                if (File.Exists(path) && new FileInfo(path).Length > 512 * 1024)
                    File.Delete(path);
                File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {exception}{Environment.NewLine}{Environment.NewLine}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        System.Diagnostics.Debug.WriteLine(exception);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        var script = ReadOption(e.Args, "--cmd");
        var demo = e.Args.Contains("--demo");
        var offscreen = e.Args.Contains("--offscreen");
        Offscreen = offscreen;
        var instance = InstanceName();

        _mutex = new Mutex(false, $@"Local\Island.DynamicIsland.{instance}");
        try
        {
            _ownsMutex = _mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            _ownsMutex = true;
        }

        Log(new Exception($"Startup instance={instance}, ownsMutex={_ownsMutex}"));

        if (!_ownsMutex)
        {
            // Остров уже запущен: передаём ему команду (или просим раскрыться) и выходим.
            SendToRunning(instance, script ?? "open");
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            Log(args.Exception);
            args.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log(args.Exception);
            args.SetObserved();
        };

        var settings = new SettingsStore();
        settings.Load();

        // Палитра нужна раньше первого окна: общие кисти создаются на потоке интерфейса.
        Island.App.Controls.Ui.ApplyTheme(settings.Current.IsLight(Island.Platform.Personalization.ThemeSwitch.IsDark()));
        _services = new IslandServices(settings);
        _services.Start();

        _window = new IslandWindow(_services, offscreen);
        MainWindow = _window;
        _window.ExitRequested += (_, _) => Shutdown();
        _window.Show();

        _pipeCancel = new CancellationTokenSource();
        _ = ListenAsync(instance, _pipeCancel.Token);

        if (demo)
            _window.HandleCommand("demo");
        if (script is not null)
            _ = RunScriptAsync(script);

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Log(new Exception($"OnExit code={e.ApplicationExitCode}"));
        _pipeCancel?.Cancel();
        if (_ownsMutex)
        {
            try
            {
                _mutex?.ReleaseMutex();
            }
            catch (ApplicationException)
            {
            }
        }

        _services?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }

    /// <summary>Команды через «;» выполняются по очереди. «wait 500» — пауза в миллисекундах.</summary>
    private async Task RunScriptAsync(string script)
    {
        foreach (var command in script.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                if (command.StartsWith("wait ", StringComparison.OrdinalIgnoreCase) && int.TryParse(command[5..], out var milliseconds))
                    await Task.Delay(Math.Clamp(milliseconds, 0, 60_000));
                else
                    _window?.HandleCommand(command);
            }
            catch (Exception ex)
            {
                Log(ex);
            }
        }
    }

    private async Task ListenAsync(string instance, CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(PipeName(instance), PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(cancel);
                using var reader = new StreamReader(pipe, Encoding.UTF8);
                var script = await reader.ReadToEndAsync(cancel);
                if (!string.IsNullOrWhiteSpace(script))
                    _ = Dispatcher.InvokeAsync(() => RunScriptAsync(script));
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(500, CancellationToken.None);
            }
        }
    }

    private static void SendToRunning(string instance, string script)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName(instance), PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(2000);
            var bytes = Encoding.UTF8.GetBytes(script);
            pipe.Write(bytes, 0, bytes.Length);
            pipe.Flush();
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
        }
    }

    private static string? ReadOption(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? string.Join(' ', args[(index + 1)..]) : null;
    }

    private static string PipeName(string instance) => "Island.DynamicIsland." + instance;

    /// <summary>
    /// Имя экземпляра. У проверочного экземпляра с отдельной папкой данных оно своё,
    /// поэтому он не мешает основному и не делит с ним канал команд.
    /// </summary>
    private static string InstanceName()
    {
        var custom = Environment.GetEnvironmentVariable("ISLAND_DATA_DIR");
        return string.IsNullOrWhiteSpace(custom)
            ? "main"
            : Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(custom.Trim().ToLowerInvariant())))[..10];
    }
}
