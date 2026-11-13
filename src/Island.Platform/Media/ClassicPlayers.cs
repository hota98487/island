using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using Island.Core.Media;

namespace Island.Platform.Media;

/// <summary>
/// AIMP через его Remote API: окно класса AIMP2_RemoteInfo принимает команды сообщениями,
/// а сведения о треке лежат в одноимённом отображённом файле.
/// </summary>
public sealed class AimpSource : IMediaSource
{
    private const string RemoteClass = "AIMP2_RemoteInfo";
    private const int MapSize = 2048;
    private const int WmUser = 0x0400;
    private const int WmAimpCommand = WmUser + 0x75;
    private const int WmAimpProperty = WmUser + 0x77;
    private const int CommandPlayPause = 14;
    private const int CommandNext = 17;
    private const int CommandPrevious = 18;
    private const int CommandGetAlbumArt = 29;
    private const int PropertyPosition = 0x20;
    private const int PropertyDuration = 0x30;
    private const int PropertyState = 0x40;
    private const int PropertySet = 1;
    private const int CopyDataAlbumArt = 0x41495043;

    private IntPtr _window;
    private string _artKey = "";
    private byte[]? _art;

    public MediaSnapshot? Current { get; private set; }

    public event Action? Changed;

    /// <summary>Окно острова: на него AIMP присылает обложку сообщением WM_COPYDATA.</summary>
    public IntPtr Receiver { get; set; }

    public void Poll()
    {
        _window = Win.FindWindow(RemoteClass, null);
        if (_window == IntPtr.Zero)
        {
            Set(null);
            return;
        }

        try
        {
            var info = ReadTrack();
            if (info is null || info.Value.Title.Length + info.Value.FileName.Length == 0)
            {
                Set(null);
                return;
            }

            var track = info.Value;
            var state = Win.Send(_window, WmAimpProperty, PropertyState, 0);
            var position = Win.Send(_window, WmAimpProperty, PropertyPosition, 0);
            var duration = Win.Send(_window, WmAimpProperty, PropertyDuration, 0);
            if (duration <= 0)
                duration = track.Duration;

            var title = track.Title.Length > 0 ? track.Title : Path.GetFileNameWithoutExtension(track.FileName);
            var key = track.Artist + "|" + title + "|" + track.FileName;
            if (key != _artKey)
            {
                _artKey = key;
                _art = null;
                if (Receiver != IntPtr.Zero)
                    Win.Send(_window, WmAimpCommand, CommandGetAlbumArt, Receiver.ToInt64());
            }

            Set(new MediaSnapshot
            {
                SourceId = "aimp",
                SourceName = "AIMP",
                Title = title,
                Artist = track.Artist,
                Album = track.Album,
                Duration = TimeSpan.FromMilliseconds(Math.Max(0, duration)),
                Position = TimeSpan.FromMilliseconds(Math.Max(0, position)),
                PositionStamp = DateTime.UtcNow,
                IsPlaying = state == 2,
                CanSeek = duration > 0,
                Cover = _art,
                FilePath = track.FileName
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Set(null);
        }
    }

    /// <summary>Разбирает WM_COPYDATA. Возвращает истину, если это была обложка от AIMP.</summary>
    public bool HandleCopyData(IntPtr lParam)
    {
        var data = Marshal.PtrToStructure<Win.CopyData>(lParam);
        if (data.Tag.ToInt64() != CopyDataAlbumArt)
            return false;

        if (data.Size > 0 && data.Size < 16 * 1024 * 1024 && data.Pointer != IntPtr.Zero)
        {
            var bytes = new byte[data.Size];
            Marshal.Copy(data.Pointer, bytes, 0, data.Size);
            _art = bytes;
            if (Current is not null)
                Set(Current with { Cover = bytes });
        }

        return true;
    }

    public Task PlayPauseAsync() => Command(CommandPlayPause);

    public Task NextAsync() => Command(CommandNext);

    public Task PreviousAsync() => Command(CommandPrevious);

    public Task SeekAsync(TimeSpan position)
    {
        if (_window != IntPtr.Zero)
            Win.Send(_window, WmAimpProperty, PropertyPosition | PropertySet, (long)position.TotalMilliseconds);
        Poll();
        return Task.CompletedTask;
    }

    private Task Command(int id)
    {
        if (_window != IntPtr.Zero)
            Win.Send(_window, WmAimpCommand, id, 0);
        Poll();
        return Task.CompletedTask;
    }

    private void Set(MediaSnapshot? snapshot)
    {
        if (Current is null && snapshot is null)
            return;

        // Позиция сама по себе не повод перерисовывать: её досчитывают часы.
        var same = Current is not null && snapshot is not null
                   && Current.TrackKey == snapshot.TrackKey
                   && Current.IsPlaying == snapshot.IsPlaying
                   && ReferenceEquals(Current.Cover, snapshot.Cover)
                   && Math.Abs((Current.PositionNow() - snapshot.Position).TotalSeconds) < 1.5;
        Current = snapshot;
        if (!same)
            Changed?.Invoke();
    }

    private static TrackInfo? ReadTrack()
    {
        using var map = MemoryMappedFile.OpenExisting(RemoteClass, MemoryMappedFileRights.Read);
        using var view = map.CreateViewAccessor(0, MapSize, MemoryMappedFileAccess.Read);
        var bytes = new byte[MapSize];
        view.ReadArray(0, bytes, 0, MapSize);

        // Заголовок: длины шести строк идут подряд, но в старых сборках SDK их смещение другое.
        // Берём тот вариант, в котором имя файла действительно похоже на путь.
        return Parse(bytes, lengthsAt: 40, textAt: 88) ?? Parse(bytes, lengthsAt: 60, textAt: 88) ?? Parse(bytes, lengthsAt: 60, textAt: 84);
    }

    private static TrackInfo? Parse(byte[] bytes, int lengthsAt, int textAt)
    {
        var lengths = new int[6];
        var total = 0;
        for (var i = 0; i < 6; i++)
        {
            lengths[i] = BitConverter.ToInt32(bytes, lengthsAt + i * 4);
            if (lengths[i] < 0 || lengths[i] > 900)
                return null;
            total += lengths[i];
        }

        if (total == 0 || textAt + total * 2 > bytes.Length)
            return null;

        var offset = textAt;
        var parts = new string[6];
        for (var i = 0; i < 6; i++)
        {
            parts[i] = Encoding.Unicode.GetString(bytes, offset, lengths[i] * 2).Trim('\0');
            offset += lengths[i] * 2;
        }

        // Порядок строк: альбом, исполнитель, дата, файл, жанр, название.
        var file = parts[3];
        var looksLikePath = file.Length == 0 || file.Contains(":\\") || file.Contains("://") || file.StartsWith(@"\\", StringComparison.Ordinal);
        if (!looksLikePath || parts.Any(part => part.Any(c => char.IsControl(c))))
            return null;

        return new TrackInfo(parts[5], parts[1], parts[0], file, BitConverter.ToInt32(bytes, 16));
    }

    private readonly record struct TrackInfo(string Title, string Artist, string Album, string FileName, int Duration);
}

/// <summary>Winamp и совместимые (WACUP): классический обмен сообщениями с окном «Winamp v1.x».</summary>
public sealed class WinampSource : IMediaSource
{
    private const int WmUser = 0x0400;
    private const int WmCommand = 0x0111;
    private const int IpcIsPlaying = 104;
    private const int IpcGetOutputTime = 105;
    private const int IpcJumpToTime = 106;
    private const int IpcGetListPos = 125;
    private const int IpcGetPlaylistFileW = 214;
    private const int ButtonPrevious = 40044;
    private const int ButtonPause = 40046;
    private const int ButtonPlay = 40045;
    private const int ButtonNext = 40048;

    private IntPtr _window;
    private string _pathKey = "";
    private string? _path;

    public MediaSnapshot? Current { get; private set; }

    public event Action? Changed;

    public void Poll()
    {
        _window = Win.FindWindow("Winamp v1.x", null);
        if (_window == IntPtr.Zero)
        {
            Set(null);
            return;
        }

        var state = Win.Send(_window, WmUser, 0, IpcIsPlaying);
        var caption = Win.Title(_window);
        var (artist, title) = SplitCaption(caption);
        if (state == 0 || title.Length == 0)
        {
            Set(null);
            return;
        }

        var position = Win.Send(_window, WmUser, 0, IpcGetOutputTime);
        var seconds = Win.Send(_window, WmUser, 1, IpcGetOutputTime);
        if (caption != _pathKey)
        {
            _pathKey = caption;
            _path = ReadCurrentFile();
        }

        Set(new MediaSnapshot
        {
            SourceId = "winamp",
            SourceName = "Winamp",
            Title = title,
            Artist = artist,
            Duration = seconds > 0 ? TimeSpan.FromSeconds(seconds) : TimeSpan.Zero,
            Position = TimeSpan.FromMilliseconds(Math.Max(0, position)),
            PositionStamp = DateTime.UtcNow,
            IsPlaying = state == 1,
            CanSeek = seconds > 0,
            FilePath = _path
        });
    }

    public Task PlayPauseAsync()
    {
        var state = _window == IntPtr.Zero ? 0 : Win.Send(_window, WmUser, 0, IpcIsPlaying);
        return Command(state == 0 ? ButtonPlay : ButtonPause);
    }

    public Task NextAsync() => Command(ButtonNext);

    public Task PreviousAsync() => Command(ButtonPrevious);

    public Task SeekAsync(TimeSpan position)
    {
        if (_window != IntPtr.Zero)
            Win.Send(_window, WmUser, (long)position.TotalMilliseconds, IpcJumpToTime);
        Poll();
        return Task.CompletedTask;
    }

    private Task Command(int id)
    {
        if (_window != IntPtr.Zero)
            Win.Send(_window, WmCommand, id, 0);
        Poll();
        return Task.CompletedTask;
    }

    private void Set(MediaSnapshot? snapshot)
    {
        if (Current is null && snapshot is null)
            return;

        var same = Current is not null && snapshot is not null
                   && Current.TrackKey == snapshot.TrackKey
                   && Current.IsPlaying == snapshot.IsPlaying
                   && Math.Abs((Current.PositionNow() - snapshot.Position).TotalSeconds) < 1.5;
        Current = snapshot;
        if (!same)
            Changed?.Invoke();
    }

    /// <summary>Заголовок окна: «12. Исполнитель - Название - Winamp [Paused]».</summary>
    private static (string Artist, string Title) SplitCaption(string caption)
    {
        var text = caption;
        foreach (var suffix in new[] { " [Paused]", " [Stopped]", " [Пауза]", " [Остановлено]" })
        {
            if (text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                text = text[..^suffix.Length];
        }

        var tail = text.LastIndexOf(" - Winamp", StringComparison.OrdinalIgnoreCase);
        if (tail < 0)
            tail = text.LastIndexOf(" - WACUP", StringComparison.OrdinalIgnoreCase);
        if (tail > 0)
            text = text[..tail];
        else if (text.Equals("Winamp", StringComparison.OrdinalIgnoreCase) || text.StartsWith("Winamp ", StringComparison.OrdinalIgnoreCase))
            return ("", "");

        var dot = text.IndexOf(". ", StringComparison.Ordinal);
        if (dot > 0 && dot < 6 && text[..dot].All(char.IsDigit))
            text = text[(dot + 2)..];

        var dash = text.IndexOf(" - ", StringComparison.Ordinal);
        return dash > 0 ? (text[..dash].Trim(), text[(dash + 3)..].Trim()) : ("", text.Trim());
    }

    /// <summary>Путь к файлу Winamp отдаёт указателем в своей памяти — читаем её напрямую.</summary>
    private string? ReadCurrentFile()
    {
        try
        {
            var index = Win.Send(_window, WmUser, 0, IpcGetListPos);
            var pointer = Win.Send(_window, WmUser, index, IpcGetPlaylistFileW);
            if (pointer == 0)
                return null;

            Win.GetWindowThreadProcessId(_window, out var processId);
            var process = Win.OpenProcess(0x0010, false, processId);
            if (process == IntPtr.Zero)
                return null;

            try
            {
                var buffer = new byte[1040];
                if (!Win.ReadProcessMemory(process, new IntPtr(pointer), buffer, buffer.Length, out var read) || read.ToInt64() < 4)
                    return null;

                var text = Encoding.Unicode.GetString(buffer, 0, (int)read.ToInt64());
                var end = text.IndexOf('\0');
                var path = end >= 0 ? text[..end] : text;
                return File.Exists(path) ? path : null;
            }
            finally
            {
                Win.CloseHandle(process);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            return null;
        }
    }
}

/// <summary>Общие вызовы Win32 для классических плееров.</summary>
internal static class Win
{
    [StructLayout(LayoutKind.Sequential)]
    public struct CopyData
    {
        public IntPtr Tag;
        public int Size;
        public IntPtr Pointer;
    }

    /// <summary>Сообщение с таймаутом: зависший плеер не должен подвесить остров.</summary>
    public static long Send(IntPtr window, int message, long wParam, long lParam)
    {
        return SendMessageTimeout(window, message, new IntPtr(wParam), new IntPtr(lParam), 0x0002, 200, out var result) == IntPtr.Zero
            ? 0
            : result.ToInt64();
    }

    public static string Title(IntPtr window)
    {
        var builder = new StringBuilder(512);
        GetWindowText(window, builder, builder.Capacity);
        return builder.ToString();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindow(string? className, string? title);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, StringBuilder text, int capacity);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageTimeout(IntPtr window, int message, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("kernel32.dll")]
    public static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("kernel32.dll")]
    public static extern bool ReadProcessMemory(IntPtr process, IntPtr address, byte[] buffer, int size, out IntPtr read);

    [DllImport("kernel32.dll")]
    public static extern bool CloseHandle(IntPtr handle);
}
