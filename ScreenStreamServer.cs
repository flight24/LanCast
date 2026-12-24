using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using FormsScreen = System.Windows.Forms.Screen;

namespace LanCast;

/// <summary>Captures a display with WGC/OpenCV, encodes H.264 at the selected quality, and serves MPEG-TS.</summary>
public sealed class ScreenStreamServer : IAsyncDisposable
{
    private const string StreamProtocolInfo = "http-get:*:video/mpeg:DLNA.ORG_OP=00;DLNA.ORG_CI=1";
    private const int MaximumQueuedChunks = 2;
    private const string StreamPath = "/stream.ts";
    private const string StreamContentType = "video/mpeg";
    private readonly TcpListener _listener;
    private readonly Process _encoder;
    private readonly Task<string> _encoderErrorTask;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ConcurrentDictionary<Guid, ClientConnection> _clients = new();
    private readonly Task _acceptTask;
    private readonly Task _captureTask;
    private readonly Task _broadcastTask;
    private readonly WgcScreenCapture _capture;
    private readonly SystemAudioCapture _audio;
    private readonly Task _audioTask;
    private int _failureReported;
    private int _disposed;

    private ScreenStreamServer(TcpListener listener, Process encoder, Task<string> encoderErrorTask,
        string encoderName, WgcScreenCapture capture, Uri mediaUrl, string mediaProtocolInfo, StreamQuality quality, SystemAudioCapture audio)
    {
        _listener = listener;
        _encoder = encoder;
        _encoderErrorTask = encoderErrorTask;
        EncoderName = encoderName;
        _capture = capture;
        _audio = audio;
        MediaUrl = mediaUrl;
        MediaProtocolInfo = mediaProtocolInfo;
        Quality = quality;
        _acceptTask = AcceptClientsAsync(_shutdown.Token);
        _captureTask = Task.Run(() => CaptureAndEncodeAsync(_shutdown.Token));
        _broadcastTask = Task.Run(() => BroadcastEncodedVideoAsync(_shutdown.Token));
        _audioTask = Task.Run(() => SendAudioAsync(_shutdown.Token));
    }

    public Uri MediaUrl { get; }
    public StreamQuality Quality { get; }
    public string MediaProtocolInfo { get; }
    public string MediaMimeType
    {
        get
        {
            var fields = MediaProtocolInfo.Split(':', StringSplitOptions.None);
            return fields.Length >= 3 && fields[2] != "*" ? fields[2] : StreamContentType;
        }
    }
    public string EncoderName { get; }
    public event Action<byte[], int, int>? FrameCaptured;
    public event Action<Exception>? CaptureFailed;

    public static async Task<ScreenStreamServer> StartAsync(FormsScreen screen, CancellationToken cancellationToken = default,
        Uri? receiverUrl = null, string? mediaProtocolInfo = null, StreamQuality? quality = null)
    {
        ArgumentNullException.ThrowIfNull(screen);
        quality ??= StreamQuality.FullHd30;
        // Wait for a real WGC/OpenCV frame before opening the encoder and HTTP listener.
        var capture = await WgcScreenCapture.CreateAsync(screen, maximumWidth: quality.MaximumWidth,
            cancellationToken: cancellationToken, maximumHeight: quality.MaximumHeight);
        var dimensions = (capture.Width, capture.Height);

        var listener = new TcpListener(IPAddress.Any, 0);
        SystemAudioCapture? audio = null;
        try
        {
            var ffmpegPath = await FfmpegRuntime.EnsureAvailableAsync(cancellationToken);
            var localAddress = await SelectLocalAddressAsync(receiverUrl, cancellationToken);
            listener.Start(32);
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var mediaUrl = new Uri($"http://{localAddress}:{port}{StreamPath}");
            mediaProtocolInfo ??= "http-get:*:video/mpeg:DLNA.ORG_OP=00;DLNA.ORG_CI=1";
            audio = new SystemAudioCapture();
            var (encoder, errorTask, encoderName) = await StartEncoderAsync(ffmpegPath, dimensions.Width, dimensions.Height, quality, audio.PipePath, cancellationToken);

            return new ScreenStreamServer(listener, encoder, errorTask, encoderName, capture, mediaUrl, mediaProtocolInfo, quality, audio);
        }
        catch
        {
            listener.Stop();
            capture.Dispose();
            audio?.Dispose();
            throw;
        }
    }

    private static void AddArgument(ProcessStartInfo start, string argument) => start.ArgumentList.Add(argument);

    private static async Task<(Process Process, Task<string> ErrorTask, string EncoderName)> StartEncoderAsync(
        string ffmpegPath, int width, int height, StreamQuality quality, string audioPipePath, CancellationToken cancellationToken)
    {
        var failures = new List<string>();
        foreach (var encoderName in new[] { "h264_nvenc", "h264_qsv", "h264_amf", "h264_mf", "libopenh264" })
        {
            var start = new ProcessStartInfo(ffmpegPath)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            AddArgument(start, "-hide_banner");
            AddArgument(start, "-loglevel"); AddArgument(start, "error");
            AddArgument(start, "-f"); AddArgument(start, "rawvideo");
            AddArgument(start, "-pixel_format"); AddArgument(start, "bgr0");
            AddArgument(start, "-video_size"); AddArgument(start, $"{width}x{height}");
            AddArgument(start, "-framerate"); AddArgument(start, quality.FramesPerSecond.ToString(System.Globalization.CultureInfo.InvariantCulture));
            AddArgument(start, "-i"); AddArgument(start, "pipe:0");
            AddArgument(start, "-re");
            AddArgument(start, "-f"); AddArgument(start, "lavfi");
            AddArgument(start, "-i"); AddArgument(start, "anullsrc=channel_layout=stereo:sample_rate=48000");
            AddArgument(start, "-vf"); AddArgument(start, encoderName == "libopenh264" ? "format=yuv420p" : "format=nv12");
            AddArgument(start, "-map"); AddArgument(start, "0:v:0");
            AddArgument(start, "-map"); AddArgument(start, "1:a:0");
            AddEncoderOptions(start, encoderName);
            AddRateOptions(start, quality);
            AddArgument(start, "-g"); AddArgument(start, quality.KeyFrameInterval.ToString(System.Globalization.CultureInfo.InvariantCulture));
            AddArgument(start, "-bf"); AddArgument(start, "0");
            AddArgument(start, "-c:a"); AddArgument(start, "aac");
            AddArgument(start, "-b:a"); AddArgument(start, "64k");
            AddArgument(start, "-ar"); AddArgument(start, "48000");
            AddArgument(start, "-ac"); AddArgument(start, "2");
            AddArgument(start, "-shortest");
            AddArgument(start, "-f"); AddArgument(start, "mpegts");
            AddArgument(start, "-mpegts_flags"); AddArgument(start, "+resend_headers+initial_discontinuity");
            AddArgument(start, "-muxdelay"); AddArgument(start, "0");
            AddArgument(start, "-muxpreload"); AddArgument(start, "0");
            AddArgument(start, "-max_interleave_delta"); AddArgument(start, "100000");
            AddArgument(start, "-avioflags"); AddArgument(start, "direct");
            AddArgument(start, "-flush_packets"); AddArgument(start, "1");
            AddArgument(start, "pipe:1");

            Process? process = null;
            try
            {
                process = new Process { StartInfo = start };
                if (!process.Start()) throw new InvalidOperationException($"Unable to start FFmpeg encoder {encoderName}.");
                var errorTask = process.StandardError.ReadToEndAsync();
                await ProbeEncoderAsync(process, errorTask, width, height, encoderName, cancellationToken);
                process.Dispose();
                process = null;
                return StartLiveEncoder(ffmpegPath, width, height, encoderName, quality, audioPipePath);
            }
            catch (Exception exception) when (exception is Win32Exception or IOException or InvalidOperationException or TimeoutException)
            {
                var errorDetail = exception.Message;
                if (process is not null)
                {
                    try
                    {
                        if (!process.HasExited) process.Kill(true);
                        await process.WaitForExitAsync(CancellationToken.None);
                        var stderr = await process.StandardError.ReadToEndAsync();
                        if (!string.IsNullOrWhiteSpace(stderr)) errorDetail += " " + Tail(stderr);
                    }
                    catch (Exception cleanupError) when (cleanupError is IOException or InvalidOperationException) { }
                }
                failures.Add($"{encoderName}: {errorDetail}");

                process?.Dispose();
            }
            catch
            {
                if (process is not null)
                {
                    try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { }
                    process.Dispose();
                }
                throw;
            }
        }

        throw new InvalidOperationException(
            "内置 FFmpeg 的 H.264 编码器均未通过自检。请更新显卡驱动，并确认系统支持 Windows Media Foundation。\n" + string.Join("\n", failures));
    }

    private static async Task ProbeEncoderAsync(Process process, Task<string> stderrTask, int width, int height,
        string encoderName, CancellationToken cancellationToken)
    {
        using var probeOutput = new MemoryStream();
        var outputCopyTask = process.StandardOutput.BaseStream.CopyToAsync(probeOutput, cancellationToken);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            var frame = new byte[checked(width * height * 4)];
            var input = process.StandardInput.BaseStream;
            await input.WriteAsync(frame, linked.Token);
            await input.WriteAsync(frame, linked.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(linked.Token);
            await outputCopyTask.WaitAsync(linked.Token);
            var stderr = await stderrTask.WaitAsync(linked.Token);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Encoder exited with code {process.ExitCode}. {Tail(stderr)}");
            if (probeOutput.Length < 188 || probeOutput.GetBuffer()[0] != 0x47)
                throw new InvalidOperationException("Encoder probe did not produce valid MPEG-TS data.");
            if (!string.IsNullOrWhiteSpace(stderr))
                throw new InvalidOperationException(Tail(stderr));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Encoder capability probe timed out for {encoderName}.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (IOException exception)
        {
            throw new InvalidOperationException($"Could not send probe frames to encoder {encoderName}.", exception);
        }
    }

    private static (Process Process, Task<string> ErrorTask, string EncoderName) StartLiveEncoder(
        string ffmpegPath, int width, int height, string encoderName, StreamQuality quality, string audioPipePath)
    {
        var start = new ProcessStartInfo(ffmpegPath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        AddArgument(start, "-hide_banner");
        AddArgument(start, "-loglevel"); AddArgument(start, "error");
        AddArgument(start, "-f"); AddArgument(start, "rawvideo");
        AddArgument(start, "-pixel_format"); AddArgument(start, "bgr0");
        AddArgument(start, "-video_size"); AddArgument(start, $"{width}x{height}");
        AddArgument(start, "-framerate"); AddArgument(start, quality.FramesPerSecond.ToString(System.Globalization.CultureInfo.InvariantCulture));
        AddArgument(start, "-i"); AddArgument(start, "pipe:0");
        AddArgument(start, "-f"); AddArgument(start, "s16le");
        AddArgument(start, "-probesize"); AddArgument(start, "32");
        AddArgument(start, "-analyzeduration"); AddArgument(start, "0");
        AddArgument(start, "-ar"); AddArgument(start, "48000");
        AddArgument(start, "-ac"); AddArgument(start, "2");
        AddArgument(start, "-i"); AddArgument(start, audioPipePath);
        AddArgument(start, "-vf"); AddArgument(start, encoderName == "libopenh264" ? "format=yuv420p" : "format=nv12");
        AddArgument(start, "-map"); AddArgument(start, "0:v:0");
        AddArgument(start, "-map"); AddArgument(start, "1:a:0");
        AddEncoderOptions(start, encoderName);
        AddRateOptions(start, quality);
        AddArgument(start, "-g"); AddArgument(start, quality.KeyFrameInterval.ToString(System.Globalization.CultureInfo.InvariantCulture));
        AddArgument(start, "-bf"); AddArgument(start, "0");
        AddArgument(start, "-c:a"); AddArgument(start, "aac");
        AddArgument(start, "-b:a"); AddArgument(start, "192k");
        AddArgument(start, "-ar"); AddArgument(start, "48000");
        AddArgument(start, "-ac"); AddArgument(start, "2");
        AddArgument(start, "-f"); AddArgument(start, "mpegts");
        AddArgument(start, "-mpegts_flags"); AddArgument(start, "+resend_headers+initial_discontinuity");
        AddArgument(start, "-pat_period"); AddArgument(start, "0.2");
        // A predictable transport rate also avoids very long byte-based receiver
        // prebuffers on static desktops. Null TS packets do not improve image quality.
        AddArgument(start, "-muxrate"); AddArgument(start, $"{quality.TransportBitrateKbps}k");
        AddArgument(start, "-pcr_period"); AddArgument(start, "20");
        AddArgument(start, "-muxdelay"); AddArgument(start, "0");
        AddArgument(start, "-muxpreload"); AddArgument(start, "0");
        AddArgument(start, "-max_interleave_delta"); AddArgument(start, "100000");
        AddArgument(start, "-avioflags"); AddArgument(start, "direct");
        AddArgument(start, "-flush_packets"); AddArgument(start, "1");
        AddArgument(start, "pipe:1");

        var process = new Process { StartInfo = start };
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException($"Unable to start live FFmpeg encoder {encoderName}.");
        }

        return (process, process.StandardError.ReadToEndAsync(), encoderName);
    }

    private static void AddRateOptions(ProcessStartInfo start, StreamQuality quality)
    {
        AddArgument(start, "-b:v"); AddArgument(start, $"{quality.VideoBitrateKbps}k");
        AddArgument(start, "-maxrate"); AddArgument(start, $"{quality.VideoBitrateKbps}k");
        // 200 ms VBV, rather than increasing latency along with the bitrate.
        AddArgument(start, "-bufsize"); AddArgument(start, $"{quality.VideoBitrateKbps / 5}k");
    }

    private static void AddEncoderOptions(ProcessStartInfo start, string name)
    {
        AddArgument(start, "-c:v"); AddArgument(start, name);
        AddArgument(start, "-profile:v");
        AddArgument(start, name == "h264_mf" ? "66" : name == "libopenh264" ? "constrained_baseline" : "baseline");
        if (name == "h264_mf") { AddArgument(start, "-hw_encoding"); AddArgument(start, "1"); }
        if (name == "h264_nvenc")
        {
            AddArgument(start, "-preset"); AddArgument(start, "p4");
            AddArgument(start, "-tune"); AddArgument(start, "ull");
            AddArgument(start, "-zerolatency"); AddArgument(start, "1");
            AddArgument(start, "-rc-lookahead"); AddArgument(start, "0");
            AddArgument(start, "-delay"); AddArgument(start, "0");
            AddArgument(start, "-surfaces"); AddArgument(start, "2");
            AddArgument(start, "-rc"); AddArgument(start, "cbr");
        }
        if (name == "h264_qsv")
        {
            AddArgument(start, "-preset"); AddArgument(start, "veryfast");
            AddArgument(start, "-async_depth"); AddArgument(start, "1");
            AddArgument(start, "-low_delay_brc"); AddArgument(start, "1");
            AddArgument(start, "-look_ahead"); AddArgument(start, "0");
            AddArgument(start, "-scenario"); AddArgument(start, "videoconference");
        }
        if (name == "h264_amf")
        {
            AddArgument(start, "-usage"); AddArgument(start, "ultralowlatency");
            AddArgument(start, "-latency"); AddArgument(start, "1");
            AddArgument(start, "-async_depth"); AddArgument(start, "1");
            AddArgument(start, "-preanalysis"); AddArgument(start, "0");
            AddArgument(start, "-quality"); AddArgument(start, "speed");
        }
        if (name == "h264_mf")
        {
            AddArgument(start, "-scenario"); AddArgument(start, "video_conference");
            AddArgument(start, "-rate_control"); AddArgument(start, "ld_vbr");
        }
        if (name == "libopenh264")
        {
            AddArgument(start, "-rc_mode"); AddArgument(start, "bitrate");
            AddArgument(start, "-allow_skip_frames"); AddArgument(start, "1");
        }
    }

    private async Task AcceptClientsAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient? tcp = null;
            try
            {
                tcp = await _listener.AcceptTcpClientAsync(cancellationToken);
                tcp.NoDelay = true;
                tcp.SendBufferSize = 8 * 1024;
                _ = HandleClientAsync(tcp, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { tcp?.Dispose(); break; }
            catch (SocketException) when (cancellationToken.IsCancellationRequested) { tcp?.Dispose(); break; }
        }
    }

    private async Task HandleClientAsync(TcpClient tcp, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        ClientConnection? connection = null;
        try
        {
            var stream = tcp.GetStream();
            var requestLine = await ReadRequestLineAsync(stream, cancellationToken);
            if (requestLine is null) return;

            var pieces = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (pieces.Length < 2)
            {
                await WriteResponseAsync(stream, "400 Bad Request", "text/plain", "Bad Request", cancellationToken);
                return;
            }

            var headOnly = pieces[0].Equals("HEAD", StringComparison.OrdinalIgnoreCase);
            if (!headOnly && !pieces[0].Equals("GET", StringComparison.OrdinalIgnoreCase))
            {
                await WriteResponseAsync(stream, "405 Method Not Allowed", "text/plain", "Method Not Allowed", cancellationToken);
                return;
            }

            if (!Uri.TryCreate("http://localhost" + pieces[1], UriKind.Absolute, out var requestUri) || requestUri.AbsolutePath != StreamPath)
            {
                await WriteResponseAsync(stream, "404 Not Found", "text/plain", "Not Found", cancellationToken);
                return;
            }

            // Both GET and HEAD describe the same unknown-length live representation.
            // ClientConnection writes real HTTP chunks, not raw bytes under a chunked header.
            // Do not claim a named DLNA profile unless all its codec constraints are met.
            var colon = MediaProtocolInfo.IndexOf(':');
            colon = colon < 0 ? colon : MediaProtocolInfo.IndexOf(':', colon + 1);
            colon = colon < 0 ? colon : MediaProtocolInfo.IndexOf(':', colon + 1);
            var contentFeatures = colon >= 0 ? MediaProtocolInfo[(colon + 1)..] : "DLNA.ORG_OP=00;DLNA.ORG_CI=1";
            var header = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Type: {MediaMimeType}\r\n" +
                "Transfer-Encoding: chunked\r\nConnection: close\r\n" +
                "Cache-Control: no-cache, no-store\r\nAccept-Ranges: none\r\n" +
                "transferMode.dlna.org: Streaming\r\n" +
                $"contentFeatures.dlna.org: {contentFeatures}\r\n\r\n");
            await stream.WriteAsync(header, cancellationToken);
            await stream.FlushAsync(cancellationToken);
            if (headOnly) return;

            connection = new ClientConnection(tcp, stream);
            _clients[id] = connection;
            await connection.WriteLoopAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (IOException) { }
        catch (SocketException) { }
        finally
        {
            _clients.TryRemove(id, out _);
            connection?.Dispose();
            if (connection is null) tcp.Dispose();

        }
    }

    private async Task CaptureAndEncodeAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1000.0 / Quality.FramesPerSecond));
            var frameNumber = 0;
            var input = _encoder.StandardInput.BaseStream;
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                var pixels = _capture.CaptureFrame();
                await input.WriteAsync(pixels, cancellationToken);
                if (frameNumber++ % (Quality.FramesPerSecond / 5) == 0) FrameCaptured?.Invoke(pixels, _capture.Width, _capture.Height);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (IOException exception) when (cancellationToken.IsCancellationRequested || _encoder.HasExited)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                var detail = await _encoderErrorTask;
                ReportCaptureFailure(new InvalidOperationException(
                    $"FFmpeg {EncoderName} stopped. Restart casting. {Tail(detail)}", exception));
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            ReportCaptureFailure(exception);
        }
    }

    private async Task BroadcastEncodedVideoAsync(CancellationToken cancellationToken)
    {
        // Every subscriber must start on an MPEG-TS packet boundary. Pipe reads can
        // split packets anywhere; publishing arbitrary reads corrupts late joiners.
        // Emit 7 MPEG-TS packets (1,316 bytes) per live chunk so a slow receiver
        // can make progress without forcing a large frame-sized burst into TCP.
        var buffer = new byte[188 * 7];
        var output = _encoder.StandardOutput.BaseStream;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var read = 0;
                while (read < buffer.Length)
                {
                    var count = await output.ReadAsync(buffer.AsMemory(read), cancellationToken);
                    if (count == 0) break;
                    read += count;
                }
                if (read == 0)
                {
                    if (_encoder.HasExited && !cancellationToken.IsCancellationRequested)
                    {
                        var detail = await _encoderErrorTask;
                        ReportCaptureFailure(new InvalidOperationException(
                            $"Bundled H.264 encoder exited; video cannot continue. {Tail(detail)}"));
                    }
                    break;
                }

                var completeLength = read - (read % 188);
                if (completeLength == 0) continue;
                var bytes = buffer.AsMemory(0, completeLength).ToArray();
                foreach (var client in _clients.Values)
                {
                    // Preserve MPEG-TS continuity. Pause reading FFmpeg output until
                    // the TV catches up; WGC keeps the most recent capture frame.
                    await client.EnqueueAsync(bytes, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (IOException exception) when (cancellationToken.IsCancellationRequested || _encoder.HasExited)
        {
            if (!cancellationToken.IsCancellationRequested)
                ReportCaptureFailure(new InvalidOperationException("Failed to read the H.264 stream from FFmpeg.", exception));
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            ReportCaptureFailure(exception);
        }
    }

    private async Task SendAudioAsync(CancellationToken cancellationToken)
    {
        try { await _audio.SendAsync(cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            ReportCaptureFailure(exception);
        }
    }

    private void ReportCaptureFailure(Exception exception)
    {
        if (Interlocked.Exchange(ref _failureReported, 1) != 0) return;

        CaptureFailed?.Invoke(exception);
        foreach (var (id, client) in _clients)
            if (_clients.TryRemove(id, out var failedClient)) failedClient.Dispose();
    }

    private static async Task<string?> ReadRequestLineAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        var count = 0;
        while (count < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(count, 1), cancellationToken);
            if (read == 0) return count == 0 ? null : throw new IOException("Incomplete HTTP request.");
            count += read;
            if (count >= 4 && buffer[count - 4] == '\r' && buffer[count - 3] == '\n' && buffer[count - 2] == '\r' && buffer[count - 1] == '\n')
                break;
        }
        if (count == buffer.Length) throw new IOException("HTTP request headers are too long.");
        return Encoding.ASCII.GetString(buffer, 0, count).Split("\r\n", StringSplitOptions.None)[0];
    }

    private static async Task WriteResponseAsync(Stream stream, string status, string contentType, string message, CancellationToken cancellationToken)
    {
        var body = Encoding.UTF8.GetBytes(message);
        var header = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: {contentType}; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(body, cancellationToken);
    }

    private static List<IPAddress> GetLocalAddresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up && adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
        .Where(unicast => unicast.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(unicast.Address))
        .Select(unicast => unicast.Address).Distinct().ToList();

    private static async Task<IPAddress> SelectLocalAddressAsync(Uri? receiverUrl, CancellationToken cancellationToken)
    {
        if (receiverUrl is not null)
        {
            var addresses = await Dns.GetHostAddressesAsync(receiverUrl.DnsSafeHost, cancellationToken);
            var receiver = addresses.FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork)
                ?? throw new InvalidOperationException("The receiver has no usable IPv4 address.");
            using var route = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            // UDP connect selects the OS route without sending any packets.
            route.Connect(new IPEndPoint(receiver, receiverUrl.Port));
            return ((IPEndPoint)route.LocalEndPoint!).Address;
        }

        return GetLocalAddresses().FirstOrDefault()
            ?? throw new InvalidOperationException("No active LAN IPv4 address was found. Check your Wi-Fi or Ethernet connection.");
    }

    private static string Tail(string text)
    {
        var clean = text.Trim();
        return clean.Length <= 500 ? clean : clean[^500..];
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _shutdown.Cancel();
        _listener.Stop();
        foreach (var client in _clients.Values) client.Dispose();
        try { if (!_encoder.HasExited) _encoder.Kill(true); } catch (InvalidOperationException) { }
        try { await Task.WhenAll(_acceptTask, _captureTask, _broadcastTask, _audioTask); }
        catch (OperationCanceledException) { }
        _encoder.Dispose();
        _capture.Dispose();
        _audio.Dispose();
        _shutdown.Dispose();

    }

    private sealed class ClientConnection(TcpClient client, NetworkStream stream)
        : IDisposable
    {
        private readonly Channel<byte[]> _queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(MaximumQueuedChunks)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });

        public async Task EnqueueAsync(byte[] bytes, CancellationToken cancellationToken)
        {
            if (!_queue.Writer.TryWrite(bytes))
            {
                try { await _queue.Writer.WriteAsync(bytes, cancellationToken); }
                catch (ChannelClosedException) { return; } // A receiver may disconnect while the queue is full.
            }
        }

        public async Task WriteLoopAsync(CancellationToken cancellationToken)
        {
            while (await _queue.Reader.WaitToReadAsync(cancellationToken))
            {
                if (!_queue.Reader.TryRead(out var frame)) continue;
                var chunkHeader = Encoding.ASCII.GetBytes(frame.Length.ToString("X", System.Globalization.CultureInfo.InvariantCulture) + "\r\n");
                // One socket write per chunk, not three tiny TCP writes at 600+ chunks/s.
                var packet = new byte[chunkHeader.Length + frame.Length + 2];
                chunkHeader.CopyTo(packet, 0);
                frame.CopyTo(packet, chunkHeader.Length);
                packet[^2] = (byte)'\r';
                packet[^1] = (byte)'\n';
                await stream.WriteAsync(packet, cancellationToken);
            }
            await stream.FlushAsync(cancellationToken);
        }

        public void Dispose()
        {
            _queue.Writer.TryComplete();
            client.Dispose();
        }
    }
}

