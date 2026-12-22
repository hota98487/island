using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Island.Core.Activities;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;
using Windows.Storage.Streams;
using ActivityKind = Island.Core.Activities.ActivityKind;

namespace Island.Platform.Capture;

public sealed record RecordOptions(int Left, int Top, int Width, int Height, int Fps, bool SystemAudio, bool Microphone, string OutputPath);

/// <summary>
/// Запись экрана в MP4 (H.264 + AAC) средствами Windows, без внешних программ.
/// Кадры снимает GDI, звук системы и микрофона — WASAPI; всё это как «живой» источник
/// отдаётся системному транскодеру, который кодирует прямо во время записи.
/// </summary>
public sealed class ScreenRecorder : IActivitySource, IDisposable
{
    private const int AudioRate = 48000;
    private const int AudioChunk = 960; // 20 мс
    private const int AudioChunkBytes = AudioChunk * 4; // 16-bit stereo PCM

    private readonly object _gate = new();
    private readonly object _cleanupGate = new();
    private readonly Queue<Frame> _frames = new();
    private readonly Queue<TaskCompletionSource<Frame?>> _videoWaiters = new();
    private readonly Stack<byte[]> _pool = new();
    private readonly Stack<byte[]> _audioPool = new();
    private readonly Stopwatch _clock = new();

    private RecordOptions? _options;
    private Thread? _captureThread;
    private AudioMixer? _audio;
    private IRandomAccessStream? _output;
    private Task? _transcode;
    private CancellationTokenSource? _stopCts;
    private volatile bool _stopping;
    private volatile bool _disposed;
    private bool _timerPeriodSet;
    private long _audioFrames;
    private TimeSpan _lastVideoTime = TimeSpan.FromTicks(-1);
    private int _width;
    private int _height;
    private int _fps = 30;

    public bool IsRecording { get; private set; }

    public TimeSpan Elapsed => _clock.Elapsed;

    public string? OutputPath { get; private set; }

    public string? LastError { get; private set; }

    public event Action? StateChanged;

    // IActivitySource: красная точка и время в пилюле.
    public string Id => "recording";

    public ActivityModel? Current { get; private set; }

    public event EventHandler? Changed;

    public async Task<bool> StartAsync(RecordOptions options)
    {
        if (_disposed)
            return false;
        if (IsRecording)
            return true;

        LastError = null;
        _options = options;
        // H.264 требует чётных ненулевых размеров.
        _width = Math.Max(2, options.Width & ~1);
        _height = Math.Max(2, options.Height & ~1);
        _fps = Math.Clamp(options.Fps, 1, 120);
        _stopping = false;
        _audioFrames = 0;
        _lastVideoTime = TimeSpan.FromTicks(-1);
        _stopCts?.Dispose();
        _stopCts = new CancellationTokenSource();

        lock (_gate)
        {
            _frames.Clear();
            _videoWaiters.Clear();
            _pool.Clear();
            _audioPool.Clear();
        }

        try
        {
            var directory = Path.GetDirectoryName(options.OutputPath)!;
            Directory.CreateDirectory(directory);
            var wantAudio = options.SystemAudio || options.Microphone;
            if (wantAudio)
            {
                _audio = new AudioMixer();
                _audio.Start(options.SystemAudio, options.Microphone);
                if (!_audio.HasInput)
                {
                    _audio.Dispose();
                    _audio = null;
                }
            }

            var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p);
            profile.Video.Width = (uint)_width;
            profile.Video.Height = (uint)_height;
            profile.Video.FrameRate.Numerator = (uint)_fps;
            profile.Video.FrameRate.Denominator = 1;
            profile.Video.PixelAspectRatio.Numerator = 1;
            profile.Video.PixelAspectRatio.Denominator = 1;
            profile.Video.Bitrate = (uint)Math.Clamp((long)_width * _height * _fps * 13 / 100, 2_000_000, 24_000_000);
            if (_audio is null)
                profile.Audio = null;
            else
                profile.Audio = AudioEncodingProperties.CreateAac(AudioRate, 2, 192_000);

            var folder = await StorageFolder.GetFolderFromPathAsync(directory);
            var file = await folder.CreateFileAsync(Path.GetFileName(options.OutputPath), CreationCollisionOption.ReplaceExisting);
            _output = await file.OpenAsync(FileAccessMode.ReadWrite);

            // Сначала пробуем аппаратный кодировщик; при сбое или отказе MFT — переключаемся на программный.
            PrepareTranscodeResult? prepared = null;
            try
            {
                var hwTranscoder = new MediaTranscoder { HardwareAccelerationEnabled = true };
                prepared = await hwTranscoder.PrepareMediaStreamSourceTranscodeAsync(CreateSource(), _output, profile);
            }
            catch (COMException ex)
            {
                Debug.WriteLine(ex);
            }

            if (prepared is null || !prepared.CanTranscode)
            {
                _output.Seek(0);
                _output.Size = 0;
                var swTranscoder = new MediaTranscoder { HardwareAccelerationEnabled = false };
                prepared = await swTranscoder.PrepareMediaStreamSourceTranscodeAsync(CreateSource(), _output, profile);
            }

            if (!prepared.CanTranscode)
                throw new InvalidOperationException($"Кодировщик видео недоступен ({prepared.FailureReason}).");

            OutputPath = options.OutputPath;
            if (!_timerPeriodSet && timeBeginPeriod(1) == 0)
                _timerPeriodSet = true;

            // Пока готовился кодировщик, в буферах уже накопился звук. Без сброса он лёг бы
            // в начало файла, и вся дорожка отставала бы от картинки.
            _audio?.Flush();
            _clock.Restart();
            _captureThread = new Thread(CaptureLoop) { IsBackground = true, Name = "Island screen capture", Priority = ThreadPriority.AboveNormal };
            _captureThread.Start();

            IsRecording = true;
            _transcode = RunTranscodeAsync(prepared);
            Poll();
            StateChanged?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Cleanup();
            StateChanged?.Invoke();
            return false;
        }
    }

    /// <summary>Останавливает запись и дожидается, пока файл будет дописан. Возвращает путь к нему.</summary>
    public async Task<string?> StopAsync()
    {
        if (!IsRecording && _transcode is null)
            return null;

        IsRecording = false;
        SignalStop();

        var transcode = _transcode;
        if (transcode is not null)
        {
            try
            {
                var completed = await Task.WhenAny(transcode, Task.Delay(TimeSpan.FromSeconds(10)));
                if (completed != transcode)
                    LastError ??= "Кодировщик не успел завершить запись файла.";
                else
                    await transcode;
            }
            catch (Exception ex)
            {
                LastError ??= ex.Message;
            }
        }

        Cleanup();
        Current = null;
        Changed?.Invoke(this, EventArgs.Empty);
        StateChanged?.Invoke();
        return LastError is null && OutputPath is not null && File.Exists(OutputPath) ? OutputPath : null;
    }

    /// <summary>Раз в секунду обновляет время записи в пилюле.</summary>
    public void Poll()
    {
        if (!IsRecording)
            return;

        var elapsed = _clock.Elapsed;
        Current = new ActivityModel
        {
            Id = Id,
            Kind = ActivityKind.Recording,
            Title = "Запись экрана",
            Subtitle = $"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}",
            Priority = 95,
            IsActive = true
        };
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (IsRecording || _transcode is not null)
        {
            IsRecording = false;
            SignalStop();
            try
            {
                _transcode?.Wait(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex) when (ex is AggregateException or OperationCanceledException)
            {
                Debug.WriteLine(ex);
            }
        }

        Cleanup();
        Current = null;
    }

    private MediaStreamSource CreateSource()
    {
        var videoProperties = VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Bgra8, (uint)_width, (uint)_height);
        videoProperties.FrameRate.Numerator = (uint)_fps;
        videoProperties.FrameRate.Denominator = 1;
        videoProperties.PixelAspectRatio.Numerator = 1;
        videoProperties.PixelAspectRatio.Denominator = 1;
        var video = new VideoStreamDescriptor(videoProperties);

        var source = _audio is not null
            ? new MediaStreamSource(video, new AudioStreamDescriptor(AudioEncodingProperties.CreatePcm(AudioRate, 2, 16)))
            : new MediaStreamSource(video);

        source.BufferTime = TimeSpan.Zero;
        source.CanSeek = false;
        source.Starting += (_, args) => args.Request.SetActualStartPosition(TimeSpan.Zero);
        source.SampleRequested += OnSampleRequested;
        return source;
    }

    private async Task RunTranscodeAsync(PrepareTranscodeResult prepared)
    {
        try
        {
            await prepared.TranscodeAsync().AsTask();
        }
        catch (Exception ex)
        {
            LastError ??= ex.Message;
            SignalStop();
            var wasRecording = IsRecording;
            IsRecording = false;
            Cleanup();
            if (wasRecording)
            {
                Current = null;
                Changed?.Invoke(this, EventArgs.Empty);
                StateChanged?.Invoke();
            }
        }
    }

    private void SignalStop()
    {
        _stopping = true;
        List<TaskCompletionSource<Frame?>>? pending = null;
        lock (_gate)
        {
            if (_videoWaiters.Count > 0)
            {
                pending = [.. _videoWaiters];
                _videoWaiters.Clear();
            }
        }

        if (pending is not null)
        {
            foreach (var waiter in pending)
                waiter.TrySetResult(null);
        }

        try
        {
            _stopCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void Cleanup()
    {
        SignalStop();
        lock (_cleanupGate)
        {
            _clock.Stop();
            var thread = _captureThread;
            _captureThread = null;
            if (thread is not null && thread != Thread.CurrentThread)
            {
                try
                {
                    thread.Join(1500);
                }
                catch (ThreadStateException)
                {
                }
            }

            _audio?.Dispose();
            _audio = null;
            _output?.Dispose();
            _output = null;
            _transcode = null;
            _stopCts?.Dispose();
            _stopCts = null;

            if (_timerPeriodSet)
            {
                _timerPeriodSet = false;
                timeEndPeriod(1);
            }

            lock (_gate)
            {
                _frames.Clear();
                _videoWaiters.Clear();
                _pool.Clear();
                _audioPool.Clear();
            }
        }
    }

    private void CaptureLoop()
    {
        var options = _options!;
        try
        {
            using var grabber = new ScreenGrabber(options.Left, options.Top, _width, _height, bottomUp: true);
            var interval = TimeSpan.FromSeconds(1.0 / _fps);
            var next = _clock.Elapsed;
            while (!_stopping)
            {
                var now = _clock.Elapsed;
                if (now < next)
                {
                    Thread.Sleep(Math.Max(1, (int)(next - now).TotalMilliseconds));
                    continue;
                }

                next += interval;
                if (now - next > interval * 3)
                    next = now;

                grabber.Grab(drawCursor: true);
                var buffer = Rent(grabber.ByteCount);
                grabber.CopyTo(buffer);
                // Ставим метку времени сразу после захвата, чтобы длительность кадра отражала реальный момент.
                var capturedAt = _clock.Elapsed;
                var frame = new Frame(buffer, capturedAt);

                TaskCompletionSource<Frame?>? waiter = null;
                lock (_gate)
                {
                    if (_stopping)
                    {
                        if (_pool.Count < 6)
                            _pool.Push(buffer);
                        break;
                    }

                    if (_videoWaiters.Count > 0)
                    {
                        waiter = _videoWaiters.Dequeue();
                    }
                    else
                    {
                        // Кодировщик не успевает — выбрасываем самый старый кадр, а не копим задержку.
                        if (_frames.Count >= 3)
                            _pool.Push(_frames.Dequeue().Pixels);
                        _frames.Enqueue(frame);
                    }
                }

                waiter?.TrySetResult(frame);
            }
        }
        catch (Exception ex)
        {
            LastError ??= ex.Message;
            SignalStop();
        }
        finally
        {
            SignalStop();
        }
    }

    private void OnSampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
    {
        var request = args.Request;
        var deferral = request.GetDeferral();
        _ = HandleSampleRequestAsync(request, deferral);
    }

    private async Task HandleSampleRequestAsync(MediaStreamSourceSampleRequest request, MediaStreamSourceSampleRequestDeferral deferral)
    {
        try
        {
            request.Sample = request.StreamDescriptor is VideoStreamDescriptor
                ? await NextVideoSampleAsync()
                : await NextAudioSampleAsync();
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            request.Sample = null;
        }
        finally
        {
            deferral.Complete();
        }
    }

    private ValueTask<Frame?> DequeueVideoFrameAsync()
    {
        lock (_gate)
        {
            if (_frames.Count > 0)
                return new ValueTask<Frame?>(_frames.Dequeue());
            if (_stopping)
                return new ValueTask<Frame?>((Frame?)null);

            var waiter = new TaskCompletionSource<Frame?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _videoWaiters.Enqueue(waiter);
            return new ValueTask<Frame?>(waiter.Task);
        }
    }

    private async Task<MediaStreamSample?> NextVideoSampleAsync()
    {
        var item = await DequeueVideoFrameAsync();
        if (item is null)
            return null;

        var frame = item.Value;
        // Метки времени обязаны расти строго; длительность считаем по реальной дельте между кадрами.
        var nominal = TimeSpan.FromSeconds(1.0 / _fps);
        var time = frame.Time <= _lastVideoTime ? _lastVideoTime + TimeSpan.FromTicks(1) : frame.Time;
        var duration = _lastVideoTime >= TimeSpan.Zero ? time - _lastVideoTime : nominal;
        if (duration <= TimeSpan.Zero)
            duration = nominal;
        else if (duration > nominal * 4)
            duration = nominal * 4;
        _lastVideoTime = time;

        var sample = MediaStreamSample.CreateFromBuffer(frame.Pixels.AsBuffer(), time);
        sample.Duration = duration;
        sample.KeyFrame = true;
        var pixels = frame.Pixels;
        sample.Processed += (_, _) =>
        {
            lock (_gate)
            {
                if (_pool.Count < 6)
                    _pool.Push(pixels);
            }
        };
        return sample;
    }

    private async Task<MediaStreamSample?> NextAudioSampleAsync()
    {
        var audio = _audio;
        if (audio is null)
            return null;

        var token = _stopCts?.Token ?? CancellationToken.None;
        // Звук выдаётся строго по часам записи с небольшим запасом: так он не убегает от видео.
        var due = TimeSpan.FromSeconds((_audioFrames + AudioChunk) / (double)AudioRate) + TimeSpan.FromMilliseconds(90);
        try
        {
            while (!_stopping && _clock.Elapsed < due)
                await Task.Delay(Math.Clamp((int)(due - _clock.Elapsed).TotalMilliseconds, 1, 40), token);
        }
        catch (OperationCanceledException)
        {
            return null;
        }

        if (_stopping)
            return null;

        var bytes = RentAudio(AudioChunkBytes);
        audio.Read(AudioChunk, bytes);
        var sample = MediaStreamSample.CreateFromBuffer(bytes.AsBuffer(0, AudioChunkBytes), TimeSpan.FromSeconds(_audioFrames / (double)AudioRate));
        sample.Duration = TimeSpan.FromSeconds(AudioChunk / (double)AudioRate);
        sample.KeyFrame = true;
        sample.Processed += (_, _) =>
        {
            lock (_gate)
            {
                if (_audioPool.Count < 8)
                    _audioPool.Push(bytes);
            }
        };
        _audioFrames += AudioChunk;
        return sample;
    }

    private byte[] Rent(int size)
    {
        lock (_gate)
        {
            while (_pool.Count > 0)
            {
                var buffer = _pool.Pop();
                if (buffer.Length == size)
                    return buffer;
            }
        }

        return new byte[size];
    }

    private byte[] RentAudio(int size)
    {
        lock (_gate)
        {
            while (_audioPool.Count > 0)
            {
                var buffer = _audioPool.Pop();
                if (buffer.Length == size)
                    return buffer;
            }
        }

        return new byte[size];
    }

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint period);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint period);

    private readonly record struct Frame(byte[] Pixels, TimeSpan Time);

    /// <summary>
    /// Сводит звук системы (петля WASAPI) и микрофон в один поток 48 кГц, стерео, 16 бит.
    /// Пока идёт запись, в устройство вывода играется тишина: без неё петля молчит,
    /// когда ничего не звучит, и звук в файле «съезжает».
    /// </summary>
    private sealed class AudioMixer : IDisposable
    {
        private readonly List<IDisposable> _resources = [];
        private readonly List<ISampleProvider> _inputs = [];
        private readonly List<BufferedWaveProvider> _buffers = [];
        private readonly List<(WasapiCapture Capture, EventHandler<WaveInEventArgs> Handler)> _handlers = [];
        private float[] _mix = [];
        private float[] _scratch = [];

        public bool HasInput => _inputs.Count > 0;

        /// <summary>Выбрасывает всё, что успело накопиться до начала записи.</summary>
        public void Flush()
        {
            foreach (var buffer in _buffers)
                buffer.ClearBuffer();
        }

        public void Start(bool system, bool microphone)
        {
            using var enumerator = new MMDeviceEnumerator();
            if (system)
            {
                MMDevice? device = null;
                WasapiOut? silence = null;
                WasapiLoopbackCapture? loopback = null;
                try
                {
                    device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                    silence = new WasapiOut(device, AudioClientShareMode.Shared, false, 200);
                    silence.Init(new SilenceProvider(device.AudioClient.MixFormat));
                    silence.Play();

                    loopback = new WasapiLoopbackCapture(device);
                    var provider = Attach(loopback);
                    loopback.StartRecording();
                    _inputs.Add(provider);

                    // Сначала останавливаются и освобождаются потоки, затем сам MMDevice.
                    _resources.Add(silence);
                    _resources.Add(loopback);
                    _resources.Add(device);
                    silence = null;
                    loopback = null;
                    device = null;
                }
                catch (Exception ex)
                {
                    if (loopback is not null)
                        Detach(loopback);
                    try { loopback?.StopRecording(); } catch { }
                    try { silence?.Stop(); } catch { }
                    loopback?.Dispose();
                    silence?.Dispose();
                    device?.Dispose();
                    Debug.WriteLine(ex);
                }
            }

            if (microphone)
            {
                MMDevice? device = null;
                WasapiCapture? capture = null;
                try
                {
                    device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
                    capture = new WasapiCapture(device);
                    var provider = Attach(capture);
                    capture.StartRecording();
                    _inputs.Add(provider);
                    _resources.Add(capture);
                    _resources.Add(device);
                    capture = null;
                    device = null;
                }
                catch (Exception ex)
                {
                    if (capture is not null)
                        Detach(capture);
                    try { capture?.StopRecording(); } catch { }
                    capture?.Dispose();
                    device?.Dispose();
                    // Микрофона нет или доступ запрещён — пишем без него.
                    Debug.WriteLine(ex);
                }
            }
        }

        /// <summary>Заполняет буфер <paramref name="frames"/> кадрами PCM16. Недостающее заполняется тишиной.</summary>
        public void Read(int frames, byte[] destination)
        {
            var samples = frames * 2;
            if (_mix.Length < samples)
            {
                _mix = new float[samples];
                _scratch = new float[samples];
            }

            Array.Clear(_mix, 0, samples);
            foreach (var input in _inputs)
            {
                var read = input.Read(_scratch, 0, samples);
                for (var i = 0; i < read; i++)
                    _mix[i] += _scratch[i];
            }

            for (var i = 0; i < samples; i++)
            {
                var value = (short)(Math.Clamp(_mix[i], -1f, 1f) * short.MaxValue);
                destination[i * 2] = (byte)(value & 0xFF);
                destination[i * 2 + 1] = (byte)((value >> 8) & 0xFF);
            }
        }

        public void Dispose()
        {
            foreach (var (capture, handler) in _handlers)
                capture.DataAvailable -= handler;
            _handlers.Clear();

            foreach (var resource in _resources)
            {
                try
                {
                    if (resource is IWaveIn capture)
                        capture.StopRecording();
                    if (resource is IWavePlayer player)
                        player.Stop();
                    resource.Dispose();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine(ex);
                }
            }

            _resources.Clear();
            _inputs.Clear();
            _buffers.Clear();
        }

        private ISampleProvider Attach(WasapiCapture capture)
        {
            var buffer = new BufferedWaveProvider(capture.WaveFormat)
            {
                BufferDuration = TimeSpan.FromSeconds(4),
                DiscardOnBufferOverflow = true,
                ReadFully = true
            };
            _buffers.Add(buffer);
            EventHandler<WaveInEventArgs> handler = (_, args) => buffer.AddSamples(args.Buffer, 0, args.BytesRecorded);
            capture.DataAvailable += handler;
            _handlers.Add((capture, handler));

            ISampleProvider samples = buffer.ToSampleProvider();
            if (samples.WaveFormat.Channels == 1)
                samples = new MonoToStereoSampleProvider(samples);
            else if (samples.WaveFormat.Channels > 2)
                samples = new MultiplexingSampleProvider([samples], 2);
            if (samples.WaveFormat.SampleRate != AudioRate)
                samples = new WdlResamplingSampleProvider(samples, AudioRate);
            return samples;
        }

        private void Detach(WasapiCapture capture)
        {
            for (var i = _handlers.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(_handlers[i].Capture, capture))
                {
                    capture.DataAvailable -= _handlers[i].Handler;
                    _handlers.RemoveAt(i);
                }
            }
        }
    }
}
