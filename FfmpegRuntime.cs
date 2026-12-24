using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;

namespace LanCast;

/// <summary>Extracts the bundled FFmpeg helper to the per-user application cache.</summary>
public static class FfmpegRuntime
{
    private const string ResourceName = "LanCast.Runtime.ffmpeg.exe.gz";
    private const string Sha256 = "d30204d25b85f6f26b6044702d7ba2d2a1285f906fb8bb47223d018acd1ffe12";
    private const string RuntimeDirectory = "ffmpeg-n8.1.4-lgpl-20261205";
    private static readonly SemaphoreSlim ExtractionLock = new(1, 1);

    public static async Task<string> EnsureAvailableAsync(CancellationToken cancellationToken = default)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanCast", RuntimeDirectory);
        var executable = Path.Combine(root, "ffmpeg.exe");

        await ExtractionLock.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(root);
            if (File.Exists(executable) && await MatchesBundledHashAsync(executable, cancellationToken)) return executable;

            var temporary = Path.Combine(root, $"ffmpeg.{Guid.NewGuid():N}.tmp");
            try
            {
                await using (var compressed = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
                    ?? throw new InvalidOperationException("应用内置的视频编码器资源不存在。请重新安装 LanCast。"))
                await using (var source = new GZipStream(compressed, CompressionMode.Decompress))
                await using (var target = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    await source.CopyToAsync(target, 1024 * 1024, cancellationToken);
                    await target.FlushAsync(cancellationToken);
                }

                if (!await MatchesBundledHashAsync(temporary, cancellationToken))
                    throw new InvalidDataException("内置的视频编码器完整性验证失败。");

                File.Move(temporary, executable, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { }
            }

            return executable;
        }
        finally
        {
            ExtractionLock.Release();
        }
    }

    private static async Task<bool> MatchesBundledHashAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var hash = await SHA256.HashDataAsync(input, cancellationToken);
            return Convert.ToHexStringLower(hash) == Sha256;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
