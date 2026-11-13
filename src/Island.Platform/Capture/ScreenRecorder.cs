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
public sealed class ScreenRecorder : IActivitySource
{
    private const int AudioRate = 48000;
    private const int AudioChunk = 960; // 20 мс

    private readonly object _gate = new();
    private readonly Queue<Frame> _frames = new();
    private readonly Stack<byte[]> _pool = new();
    private readonly Stopwatch _clock = new();

    private RecordOptions? _options;
    private Thread? _captureThread;
    private AudioMixer? _audio;
    private IRandomAccessStream? _output;
    private Task? _transcode;
    private volatile bool _stopping;
    private long _audioFrames;
    private TimeSpan _lastVideoTime = TimeSpan.FromTicks(-1);
    private int _width;
    private int _height;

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
        if (IsRecording)
            return true;

        LastError = null;
        _options = options;
        // H.264 требует чётных размеров.
        _width = options.Width & ~1;
        _height = options.Height & ~1;
        _stopping = false;
        _audioFrames = 0;
        _lastVideoTime = TimeSpan.FromTicks(-1);
        lock (_gate)
        {
            _frames.Clear();
            _pool.Clear();
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(options.OutputPath)!);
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

            var videoProperties = VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Bgra8, (uint)_width, (uint)_height);
            videoProperties.FrameRate.Numerator = (uint)options.Fps;
            videoProperties.FrameRate.Denominator = 1;
            videoProperties.PixelAspectRatio.Numerator = 1;
            videoProperties.PixelAspectRatio.Denominator = 1;
            var video = new VideoStreamDescriptor(videoProperties);

            MediaStreamSource source;
            if (_audio is not null)
            {
                var audio = new AudioStreamDescriptor(AudioEncodingProperties.CreatePcm(AudioRate, 2, 16));
                source = new MediaStreamSource(video, audio);
            }
            else
            {
                source = new MediaStreamSource(video);
            }

            source.BufferTime = TimeSpan.Zero;
            source.CanSeek = false;
            source.Starting += (_, args) => args.Request.SetActualStartPosition(TimeSpan.Zero);
            source.SampleRequested += OnSampleRequested;

            var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p);
            profile.Video.Width = (uint)_width;
            profile.Video.Height = (uint)_height;
            profile.Video.FrameRate.Numerator = (uint)options.Fps;
            profile.Video.FrameRate.Denominator = 1;
            profile.Video.PixelAspectRatio.Numerator = 1;
            profile.Video.PixelAspectRatio.Denominator = 1;
            profile.Video.Bitrate = (uint)Math.Clamp((long)_width * _height * options.Fps * 13 / 100, 2_000_000, 24_000_000);
            if (_audio is null)
                profile.Audio = null;
            else
                profile.Audio = AudioEncodingProperties.CreateAac(AudioRate, 2, 192_000);

            var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(options.OutputPath)!);
            var file = await folder.CreateFileAsync(Path.GetFileName(options.OutputPath), CreationCollisionOption.ReplaceExisting);
            _output = await file.OpenAsync(FileAccessMode.ReadWrite);

            var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = true };
            var prepared = await transcoder.PrepareMediaStreamSourceTranscodeAsync(source, _output, profile);
            if (!prepared.CanTranscode)
                throw new InvalidOperationException($"Кодировщик видео недоступен ({prepared.FailureReason}).");

            OutputPath = options.OutputPath;
            timeBeginPeriod(1);
            // Пока готовился кодировщик, в буферах уже накопился звук. Без сброса он лёг бы
            // в начало файла, и вся дорожка отставала бы от картинки.
            _audio?.Flush();
            _clock.Restart();
            _captureThread = new Thread(CaptureLoop) { IsBackground = true, Name = "Island screen capture", Priority = ThreadPriority.AboveNormal };
            _captureThread.Start();
            _transcode = prepared.TranscodeAsync().AsTask();

            IsRecording = true;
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
        if (!IsRecording)
            return null;

        IsRecording = false;
        _stopping = true;
        lock (_gate)
            Monitor.PulseAll(_gate);

        try
        {
            if (_transcode is not null)
                await _transcode.WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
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

    private void Cleanup()
    {
        _stopping = true;
        _clock.Stop();
        try
        {
            _captureThread?.Join(1500);
        }
        catch (ThreadStateException)
        {
        }

        _captureThread = null;
        _audio?.Dispose();
        _audio = null;
        _output?.Dispose();
        _output = null;
        _transcode = null;
        timeEndPeriod(1);
        lock (_gate)
        {
            _frames.Clear();
            _pool.Clear();
        }
    }

    private void CaptureLoop()
    {
        var options = _options!;
        try
        {
            using var grabber = new ScreenGrabber(options.Left, options.Top, _width, _height, bottomUp: true);
            var interval = TimeSpan.FromSeconds(1.0 / options.Fps);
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
                lock (_gate)
                {
                    // Кодировщик не успевает — выбрасываем самый старый кадр, а не копим задержку.
                    if (_frames.Count >= 3)
                        _pool.Push(_frames.Dequeue().Pixels);
                    _frames.Enqueue(new Frame(buffer, now));
                    Monitor.PulseAll(_gate);
                }
            }
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            _stopping = true;
        }

        lock (_gate)
            Monitor.PulseAll(_gate);
    }

    private void OnSampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
    {
        var request = args.Request;
        var deferral = request.GetDeferral();
        if (request.StreamDescriptor is VideoStreamDescriptor)
        {
            Task.Run(() =>
            {
                try
                {
                    request.Sample = NextVideoSample();
                }
                finally
                {
                    deferral.Complete();
                }
            });
        }
        else
        {
            Task.Run(async () =>
            {
                try
                {
                    request.Sample = await NextAudioSampleAsync();
                }
                finally
                {
                    deferral.Complete();
                }
            });
        }
    }

    private MediaStreamSample? NextVideoSample()
    {
        Frame frame;
        lock (_gate)
        {
            while (_frames.Count == 0)
            {
                if (_stopping)
                    return null;
                Monitor.Wait(_gate, 250);
            }

            frame = _frames.Dequeue();
        }

        // Метки времени обязаны расти строго.
        var time = frame.Time <= _lastVideoTime ? _lastVideoTime + TimeSpan.FromTicks(1) : frame.Time;
        _lastVideoTime = time;

        var sample = MediaStreamSample.CreateFromBuffer(frame.Pixels.AsBuffer(), time);
        sample.Duration = TimeSpan.FromSeconds(1.0 / _options!.Fps);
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

        // Звук выдаётся строго по часам записи с небольшим запасом: так он не убегает от видео.
        var due = TimeSpan.FromSeconds((_audioFrames + AudioChunk) / (double)AudioRate) + TimeSpan.FromMilliseconds(90);
        while (!_stopping && _clock.Elapsed < due)
            await Task.Delay(Math.Clamp((int)(due - _clock.Elapsed).TotalMilliseconds, 1, 40));

        if (_stopping)
            return null;

        var bytes = audio.Read(AudioChunk);
        var sample = MediaStreamSample.CreateFromBuffer(bytes.AsBuffer(), TimeSpan.FromSeconds(_audioFrames / (double)AudioRate));
        sample.Duration = TimeSpan.FromSeconds(AudioChunk / (double)AudioRate);
        sample.KeyFrame = true;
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
                try
                {
                    var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                    var silence = new WasapiOut(device, AudioClientShareMode.Shared, false, 200);
                    silence.Init(new SilenceProvider(device.AudioClient.MixFormat));
                    silence.Play();
                    _resources.Add(silence);

                    var loopback = new WasapiLoopbackCapture(device);
                    _inputs.Add(Attach(loopback));
                    loopback.StartRecording();
                    _resources.Add(loopback);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine(ex);
                }
            }

            if (microphone)
            {
                try
                {
                    var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
                    var capture = new WasapiCapture(device);
                    _inputs.Add(Attach(capture));
                    capture.StartRecording();
                    _resources.Add(capture);
                }
                catch (Exception ex)
                {
                    // Микрофона нет или доступ запрещён — пишем без него.
                    Debug.WriteLine(ex);
                }
            }
        }

        /// <summary>Возвращает <paramref name="frames"/> кадров PCM16. Недостающее заполняется тишиной.</summary>
        public byte[] Read(int frames)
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

            var bytes = new byte[samples * 2];
            for (var i = 0; i < samples; i++)
            {
                var value = (short)(Math.Clamp(_mix[i], -1f, 1f) * short.MaxValue);
                bytes[i * 2] = (byte)(value & 0xFF);
                bytes[i * 2 + 1] = (byte)((value >> 8) & 0xFF);
            }

            return bytes;
        }

        public void Dispose()
        {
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
            capture.DataAvailable += (_, args) => buffer.AddSamples(args.Buffer, 0, args.BytesRecorded);

            ISampleProvider samples = buffer.ToSampleProvider();
            if (samples.WaveFormat.Channels == 1)
                samples = new MonoToStereoSampleProvider(samples);
            else if (samples.WaveFormat.Channels > 2)
                samples = new MultiplexingSampleProvider([samples], 2);
            if (samples.WaveFormat.SampleRate != AudioRate)
                samples = new WdlResamplingSampleProvider(samples, AudioRate);
            return samples;
        }
    }
}
