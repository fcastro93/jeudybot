using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Acta.Core.Capture;

/// <summary>
/// Captura una ventana o un monitor con Windows.Graphics.Capture y mantiene en memoria el último
/// fotograma (BGRA) con un tamaño fijo, listo para codificar o guardar como captura.
/// </summary>
public sealed class ScreenCapturer : IDisposable
{
    private readonly GraphicsCaptureItem _item;
    private readonly IDirect3DDevice _device;
    private readonly object _frameGate = new();
    private readonly long _minTicksBetweenCopies;
    private Direct3D11CaptureFramePool? _pool;
    private GraphicsCaptureSession? _session;
    private SizeInt32 _poolSize;
    private byte[] _latest;
    private byte[] _scratch = [];
    private long _lastCopyTicks;
    private volatile bool _disposed;

    public ScreenCapturer(ResolvedVideoSource source, int maxFps = 15)
    {
        _item = source.Kind == "ventana" ? Native.CreateItemForWindow(source.Handle) : Native.CreateItemForMonitor(source.Handle);
        _device = Native.CreateDirect3DDevice();
        _poolSize = _item.Size;
        if (_poolSize.Width <= 0 || _poolSize.Height <= 0) throw new InvalidOperationException("La fuente de video no tiene tamaño (¿ventana minimizada?).");

        // Las pantallas muy grandes (4K) se reducen a la mitad al capturar para no saturar el codificador.
        var factor = _poolSize.Width > 2560 ? 2 : 1;
        Width = Math.Max(2, _poolSize.Width / factor & ~1);
        Height = Math.Max(2, _poolSize.Height / factor & ~1);
        _latest = new byte[Width * Height * 4];
        _minTicksBetweenCopies = (long)(Stopwatch.Frequency / (double)maxFps * 0.8);
        _item.Closed += (_, _) => { SourceClosed = true; Closed?.Invoke(); };
    }

    /// <summary>Tamaño fijo (par) de los fotogramas que entrega <see cref="CopyLatest"/>.</summary>
    public int Width { get; }
    public int Height { get; }
    public long FramesCaptured { get; private set; }
    public bool HasFrame { get; private set; }
    public bool SourceClosed { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>La ventana grabada se cerró.</summary>
    public event Action? Closed;

    public void Start()
    {
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _poolSize);
        _pool.FrameArrived += OnFrameArrived;
        _session = _pool.CreateCaptureSession(_item);
        try { _session.IsCursorCaptureEnabled = true; } catch { /* no disponible en versiones antiguas */ }
        _session.StartCapture();
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        if (_disposed) return;
        try
        {
            using var frame = sender.TryGetNextFrame();
            if (frame is null) return;

            var now = Stopwatch.GetTimestamp();
            var content = frame.ContentSize;
            if (now - _lastCopyTicks >= _minTicksBetweenCopies || !HasFrame)
            {
                _lastCopyTicks = now;
                using var bitmap = SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface, BitmapAlphaMode.Ignore)
                    .AsTask().GetAwaiter().GetResult();
                var sw = bitmap.PixelWidth;
                var sh = bitmap.PixelHeight;
                var needed = sw * sh * 4;
                if (_scratch.Length < needed) _scratch = new byte[needed];
                bitmap.CopyToBuffer(_scratch.AsBuffer(0, needed, needed));

                // La superficie puede ser mayor que el contenido justo después de cambiar el tamaño.
                var cw = Math.Clamp(content.Width, 1, sw);
                var ch = Math.Clamp(content.Height, 1, sh);
                lock (_frameGate)
                {
                    Blit(_scratch, sw, cw, ch, _latest, Width, Height);
                    HasFrame = true;
                    FramesCaptured++;
                }
            }

            if (content.Width != _poolSize.Width || content.Height != _poolSize.Height)
            {
                if (content.Width > 0 && content.Height > 0)
                {
                    _poolSize = content;
                    sender.Recreate(_device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _poolSize);
                }
            }
        }
        catch (Exception ex)
        {
            if (LastError is null) Log.Warn($"Fallo al leer un fotograma: {ex.Message}");
            LastError = ex.Message;
        }
    }

    /// <summary>Copia el último fotograma en <paramref name="destination"/> (Width × Height × 4 bytes BGRA).</summary>
    public bool CopyLatest(byte[] destination)
    {
        lock (_frameGate)
        {
            if (!HasFrame) return false;
            System.Buffer.BlockCopy(_latest, 0, destination, 0, _latest.Length);
            return true;
        }
    }

    /// <summary>
    /// Lleva la imagen de origen al lienzo fijo. Copia directa si coinciden, promedio 2×2 si el
    /// origen es el doble, y ajuste proporcional con bandas negras en cualquier otro caso
    /// (p. ej. cuando el usuario cambia el tamaño de la ventana durante la grabación).
    /// </summary>
    private static unsafe void Blit(byte[] src, int srcStrideWidth, int sw, int sh, byte[] dst, int dw, int dh)
    {
        fixed (byte* ps = src)
        fixed (byte* pd = dst)
        {
            var s = (uint*)ps;
            var d = (uint*)pd;
            if (sw == dw && sh == dh)
            {
                for (var y = 0; y < dh; y++)
                    System.Buffer.MemoryCopy(s + (long)y * srcStrideWidth, d + (long)y * dw, dw * 4L, dw * 4L);
                return;
            }
            if (sw / 2 == dw && sh / 2 == dh)
            {
                for (var y = 0; y < dh; y++)
                {
                    var r0 = (byte*)(s + (long)(y * 2) * srcStrideWidth);
                    var r1 = (byte*)(s + (long)(y * 2 + 1) * srcStrideWidth);
                    var o = (byte*)(d + (long)y * dw);
                    for (var x = 0; x < dw; x++)
                    {
                        var i = x * 8;
                        o[x * 4] = (byte)((r0[i] + r0[i + 4] + r1[i] + r1[i + 4]) >> 2);
                        o[x * 4 + 1] = (byte)((r0[i + 1] + r0[i + 5] + r1[i + 1] + r1[i + 5]) >> 2);
                        o[x * 4 + 2] = (byte)((r0[i + 2] + r0[i + 6] + r1[i + 2] + r1[i + 6]) >> 2);
                        o[x * 4 + 3] = 255;
                    }
                }
                return;
            }

            var scale = Math.Min(dw / (double)sw, dh / (double)sh);
            var tw = Math.Max(1, (int)(sw * scale));
            var th = Math.Max(1, (int)(sh * scale));
            var ox = (dw - tw) / 2;
            var oy = (dh - th) / 2;
            new Span<byte>(pd, dw * dh * 4).Clear();
            for (var y = 0; y < th; y++)
            {
                var sy = Math.Min(sh - 1, (int)(y / scale));
                var srow = s + (long)sy * srcStrideWidth;
                var drow = d + (long)(y + oy) * dw + ox;
                for (var x = 0; x < tw; x++)
                    drow[x] = srow[Math.Min(sw - 1, (int)(x / scale))];
            }
        }
    }

    /// <summary>Guarda un fotograma BGRA como PNG.</summary>
    public static async Task SavePngAsync(byte[] bgra, int width, int height, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, bgra);
        await encoder.FlushAsync();
        stream.Seek(0);
        await using var file = File.Create(path);
        await stream.AsStreamForRead().CopyToAsync(file);
    }

    /// <summary>
    /// Firma reducida de un fotograma (cuadrícula de luminancia) para detectar cambios de pantalla.
    /// </summary>
    public static byte[] Signature(byte[] bgra, int width, int height, int cols = 48, int rows = 27)
    {
        var sig = new byte[cols * rows];
        for (var r = 0; r < rows; r++)
        {
            var y = (int)((r + 0.5) * height / rows);
            for (var c = 0; c < cols; c++)
            {
                var x = (int)((c + 0.5) * width / cols);
                var i = (y * width + x) * 4;
                sig[r * cols + c] = (byte)((bgra[i] * 29 + bgra[i + 1] * 150 + bgra[i + 2] * 77) >> 8);
            }
        }
        return sig;
    }

    /// <summary>Fracción de celdas (0–1) que cambian de forma apreciable entre dos firmas.</summary>
    public static double SignatureDistance(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return 1;
        var changed = 0;
        for (var i = 0; i < a.Length; i++)
            if (Math.Abs(a[i] - b[i]) > 24) changed++;
        return changed / (double)a.Length;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _session?.Dispose(); } catch { }
        try { if (_pool is not null) { _pool.FrameArrived -= OnFrameArrived; _pool.Dispose(); } } catch { }
        try { _device.Dispose(); } catch { }
    }
}
