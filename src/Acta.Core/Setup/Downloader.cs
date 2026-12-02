using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace Acta.Core.Setup;

public sealed record TransferProgress(string Stage, long Received, long? Total)
{
    public double? Fraction => Total is > 0 ? Math.Min(1, Received / (double)Total) : null;
}

/// <summary>Descargas con avance, cancelación, reanudación y comprobación SHA-256.</summary>
public static class Downloader
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true }) { Timeout = Timeout.InfiniteTimeSpan };
        c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Acta", "0.1"));
        return c;
    }

    /// <summary>Tamaño que anuncia el servidor, o null si no lo informa.</summary>
    public static async Task<long?> SizeAsync(string url, CancellationToken ct = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(12));
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            return resp.IsSuccessStatusCode ? resp.Content.Headers.ContentLength : null;
        }
        catch { return null; }
    }

    public static async Task<string?> TextAsync(string url, CancellationToken ct = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            return (await Http.GetStringAsync(url, cts.Token)).Trim();
        }
        catch { return null; }
    }

    /// <summary>
    /// Descarga a «destino.part» y renombra al terminar. Si quedó una descarga a medias, la reanuda.
    /// Si se indica <paramref name="sha256"/>, el archivo se rechaza cuando no coincide.
    /// </summary>
    public static async Task DownloadAsync(string url, string destination, string? sha256, string stage,
        IProgress<TransferProgress>? progress, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var part = destination + ".part";
        var existing = File.Exists(part) ? new FileInfo(part).Length : 0;

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (existing > 0) req.Headers.Range = new RangeHeaderValue(existing, null);
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (existing > 0 && resp.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // El archivo parcial ya estaba completo (o es inválido): se empieza de nuevo.
            File.Delete(part);
            await DownloadAsync(url, destination, sha256, stage, progress, ct);
            return;
        }
        resp.EnsureSuccessStatusCode();
        var resumed = existing > 0 && resp.StatusCode == System.Net.HttpStatusCode.PartialContent;
        if (!resumed) existing = 0;
        var total = resp.Content.Headers.ContentLength is { } len ? len + existing : (long?)null;

        await using (var source = await resp.Content.ReadAsStreamAsync(ct))
        await using (var target = new FileStream(part, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, true))
        {
            var buffer = new byte[1 << 16];
            var received = existing;
            var lastReport = Environment.TickCount64;
            int n;
            while ((n = await source.ReadAsync(buffer, ct)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, n), ct);
                received += n;
                if (Environment.TickCount64 - lastReport > 150)
                {
                    lastReport = Environment.TickCount64;
                    progress?.Report(new TransferProgress(stage, received, total));
                }
            }
            progress?.Report(new TransferProgress(stage, received, total));
        }

        if (!string.IsNullOrEmpty(sha256))
        {
            progress?.Report(new TransferProgress("Comprobando la integridad", 0, null));
            var actual = await Sha256Async(part, ct);
            if (!actual.Equals(sha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(part);
                throw new InvalidDataException("La descarga no coincide con la suma de verificación publicada por la fuente. Se descartó; vuelve a intentarlo.");
            }
        }
        File.Move(part, destination, overwrite: true);
    }

    public static async Task<string> Sha256Async(string file, CancellationToken ct = default)
    {
        await using var fs = File.OpenRead(file);
        return Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
    }
}
