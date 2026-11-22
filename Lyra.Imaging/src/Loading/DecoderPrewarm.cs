using System.Diagnostics;
using Lyra.Common;
using Lyra.Common.SystemExtensions;
using Lyra.Imaging.Content;
using Lyra.Imaging.Decoding.Support;
using Lyra.Imaging.Detection;
using Lyra.Imaging.Interop;

namespace Lyra.Imaging.Loading;

/// <summary>
/// Pays a decoder's first-use cost - loading managed assemblies, JIT, type initializers, a native
/// library's own tables - on a low-priority thread, by decoding a tiny embedded sample, so the first
/// such image the user opens does not hitch. Waits whenever the image on screen is loading. Each
/// target is tried once per run; a failure is logged and never shown.
/// </summary>
internal sealed class DecoderPrewarm : IDisposable
{
    private static readonly TimeSpan JoinOnDispose = TimeSpan.FromMilliseconds(250);

    private readonly Func<bool> _foregroundBusy;
    private readonly Action<WarmTarget, CancellationToken> _warm;

    private readonly Lock _gate = new();
    private readonly HashSet<WarmTarget> _attempted = [];
    private CancellationTokenSource? _cts;
    private Thread? _worker;
    private bool _disposed;

    public DecoderPrewarm(Func<bool> foregroundBusy, Action<WarmTarget, CancellationToken>? warm = null)
    {
        _foregroundBusy = foregroundBusy;
        _warm = warm ?? Warm;
    }
    
    public void Request(IReadOnlySet<WarmTarget> targets)
    {
        try
        {
            lock (_gate)
            {
                if (_disposed)
                    return;

                _cts?.Cancel();
                _cts = null;

                var pending = Enum.GetValues<WarmTarget>().Where(t => targets.Contains(t) && !_attempted.Contains(t)).ToArray();
                if (pending.Length == 0)
                    return;

                var cts = new CancellationTokenSource();
                var previous = _worker;

                var worker = new Thread(() => Run(previous, pending, cts.Token))
                {
                    IsBackground = true,
                    Name = "Decoder prewarm"
                };

                worker.Start();
                _cts = cts;
                _worker = worker;
            }
        }
        catch (Exception e)
        {
            Logger.Warning(typeof(DecoderPrewarm), $"Could not start: {e.Message}");
        }
    }

    internal bool WaitIdle(TimeSpan timeout)
    {
        Thread? worker;
        lock (_gate)
            worker = _worker;

        return worker is null || worker.Join(timeout);
    }

    private void Run(Thread? previous, WarmTarget[] targets, CancellationToken ct)
    {
        try
        {
            try
            {
                Thread.CurrentThread.Priority = ThreadPriority.Lowest;
            }
            catch (Exception e) when (e is ThreadStateException or PlatformNotSupportedException) { }

            // One run at a time, so a target is never warmed twice at once.
            previous?.Join();

            using var yielding = ForegroundYield.EnterLoad("decoder prewarm", _foregroundBusy, _ => { });

            foreach (var target in targets)
            {
                ForegroundYield.WaitForForeground(ct);
                ct.ThrowIfCancellationRequested();

                lock (_gate)
                {
                    if (_attempted.Contains(target))
                        continue;
                }

                if (TryWarm(target, ct))
                {
                    lock (_gate)
                        _attempted.Add(target);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Logger.Warning(typeof(DecoderPrewarm), $"Stopped: {e}");
        }
    }

    private bool TryWarm(WarmTarget target, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();

        try
        {
            _warm(target, ct);
            Logger.Debug(typeof(DecoderPrewarm), $"{target} warmed in {clock.Elapsed.TotalMilliseconds:F0} ms.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception e)
        {
            Logger.Warning(typeof(DecoderPrewarm), $"{target} could not be warmed: {e.Message}");
        }

        return true;
    }

    #region Samples

    private sealed record Sample(string Resource, ImageFormatType Format);

    private static Sample SampleOf(WarmTarget target) => target switch
    {
        WarmTarget.Svg  => new Sample("svg.svg", ImageFormatType.Svg),
        WarmTarget.Avif => new Sample("avif.avif", ImageFormatType.Heif),
        WarmTarget.Psd  => new Sample("psd.psd", ImageFormatType.Psd),
        WarmTarget.Heic => new Sample("heic.heic", ImageFormatType.Heif),
        WarmTarget.Hdr  => new Sample("hdr.hdr", ImageFormatType.Hdr),
        WarmTarget.Exr  => new Sample("exr.exr", ImageFormatType.Exr),
        WarmTarget.Tiff => new Sample("tiff.tif", ImageFormatType.Tiff),
        _ => throw new ArgumentOutOfRangeException(nameof(target), target, null)
    };

    internal static byte[] ReadSample(WarmTarget target)
    {
        var name = $"Lyra.Imaging.Warmup.{SampleOf(target).Resource}";
        using var stream = typeof(DecoderPrewarm).Assembly.GetManifestResourceStream(name)
                           ?? throw new InvalidOperationException($"The sample {name} is missing.");

        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }

    internal static void Warm(WarmTarget target, CancellationToken ct)
    {
        if (target == WarmTarget.Basis)
        {
            WarmBasis();
            return;
        }

        var sample = SampleOf(target);
        var bytes = ReadSample(target);
        var path = ScratchFileCopy.NewPath() ?? throw new IOException("There is no scratch directory to write the sample to.");

        try
        {
            File.WriteAllBytes(path, bytes);
            Decode(path, sample.Format, bytes, ct);
        }
        finally
        {
            ScratchFileCopy.TryDelete(path);
        }
    }

    private static void Decode(string path, ImageFormatType format, byte[] bytes, CancellationToken ct)
    {
        using var composite = new Composite(new FileInfo(path));
        composite.ImageFormatType = format;
        composite.Head = bytes[..Math.Min(bytes.Length, ImageSignature.HeadBytes)];

        DecoderManager.GetDecoder(format).DecodeAsync(composite, ct).GetAwaiter().GetResult();
        StandaloneDecode.AwaitBackgroundDecode(composite, ct);

        if (composite.Content is null)
            throw new InvalidOperationException($"Nothing was decoded from the {format.Description()} sample.");
    }

    private static void WarmBasis()
    {
        BasisNative.basis_decode_ktx2_rgba([0], 1, 0, 0, 0, out var pixels, out _, out _);

        if (pixels != IntPtr.Zero)
            BasisNative.basis_free_pixels(pixels);
    }

    #endregion

    public void Dispose()
    {
        Thread? worker;

        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            _cts?.Cancel();
            worker = _worker;
        }

        worker?.Join(JoinOnDispose);
    }
}