using System.IO;
using System.IO.Pipes;
using System.Diagnostics;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace LanCast;

/// <summary>Default playback endpoint loopback, normalized to 48 kHz stereo PCM.</summary>
public sealed class SystemAudioCapture : IDisposable
{
    private readonly WasapiLoopbackCapture _capture;
    private readonly BufferedWaveProvider _buffer;
    private readonly IWaveProvider _pcm;
    private readonly NamedPipeServerStream _pipe;
    private Exception? _failure;
    private bool _stopping;

    public string PipePath { get; }

    public SystemAudioCapture()
    {
        var name = $"LanCast-audio-{Guid.NewGuid():N}";
        PipePath = @"\\.\pipe\" + name;
        _pipe = new NamedPipeServerStream(name, PipeDirection.Out, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 8192, 8192);
        try
        {
            _capture = new WasapiLoopbackCapture();
            _buffer = new BufferedWaveProvider(_capture.WaveFormat)
            {
                BufferDuration = TimeSpan.FromMilliseconds(200),
                DiscardOnBufferOverflow = true,
                ReadFully = true
            };
            ISampleProvider samples = _buffer.ToSampleProvider();
            if (samples.WaveFormat.Channels == 1) samples = new MonoToStereoSampleProvider(samples);
            else if (samples.WaveFormat.Channels != 2)
            {
                var stereo = new MultiplexingSampleProvider(new[] { samples }, 2);
                stereo.ConnectInputToOutput(0, 0);
                stereo.ConnectInputToOutput(1, 1);
                samples = stereo;
            }
            _pcm = new SampleToWaveProvider16(new WdlResamplingSampleProvider(samples, 48000));
            _capture.DataAvailable += (_, e) => _buffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
            _capture.RecordingStopped += (_, e) =>
            {
                if (!_stopping) Volatile.Write(ref _failure, e.Exception ?? new IOException("系统音频设备已停止，请重新开始投送。"));
            };
        }
        catch
        {
            _capture?.Dispose();
            _pipe.Dispose();
            throw;
        }
    }

    public async Task SendAsync(CancellationToken cancellationToken)
    {
        await _pipe.WaitForConnectionAsync(cancellationToken);
        _capture.StartRecording();
        // Follow the monotonic clock rather than counting timer callbacks: Windows
        // can coalesce ticks, which must not slow down the audio sample clock.
        var bytes = new byte[480 * 2 * 2];
        var clock = Stopwatch.StartNew();
        long sentFrames = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            if (Volatile.Read(ref _failure) is { } failure)
                throw new IOException("系统音频采集失败，请检查默认播放设备后重新投送。", failure);
            var targetFrames = (long)(clock.Elapsed.TotalSeconds * 48000);
            while (targetFrames - sentFrames >= 480)
            {
                var read = _pcm.Read(bytes, 0, bytes.Length);
                await _pipe.WriteAsync(bytes.AsMemory(0, read), cancellationToken);
                sentFrames += read / 4;
            }
        }
    }

    public void Dispose()
    {
        _stopping = true;
        _capture.StopRecording();
        _capture.Dispose();
        _pipe.Dispose();
    }
}
