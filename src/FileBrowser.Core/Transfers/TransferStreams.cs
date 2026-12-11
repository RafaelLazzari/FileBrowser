using System.Diagnostics;
using Microsoft.Win32.SafeHandles;

namespace FileBrowser.Core.Transfers;

/// <summary>
/// Limite de banda compartilhado por todas as transferências (token bucket). <see cref="BytesPerSecond"/> = 0 desliga.
/// </summary>
public sealed class BandwidthLimiter
{
    private readonly Lock _gate = new();
    private double _tokens;
    private long _lastTimestamp = Stopwatch.GetTimestamp();
    private long _bytesPerSecond;

    public long BytesPerSecond
    {
        get => Interlocked.Read(ref _bytesPerSecond);
        set
        {
            lock (_gate)
            {
                _bytesPerSecond = Math.Max(0, value);
                _tokens = Math.Min(_tokens, _bytesPerSecond);
            }
        }
    }

    public async ValueTask WaitAsync(int bytes, CancellationToken cancellationToken)
    {
        while (true)
        {
            TimeSpan delay;
            lock (_gate)
            {
                if (_bytesPerSecond <= 0)
                {
                    return;
                }

                var now = Stopwatch.GetTimestamp();
                _tokens = Math.Min(_bytesPerSecond, _tokens + (Stopwatch.GetElapsedTime(_lastTimestamp, now).TotalSeconds * _bytesPerSecond));
                _lastTimestamp = now;

                // Pedidos maiores que o balde passam quando ele está cheio (o saldo fica negativo e cobra depois).
                if (_tokens >= Math.Min(bytes, _bytesPerSecond))
                {
                    _tokens -= bytes;
                    return;
                }

                delay = TimeSpan.FromSeconds((Math.Min(bytes, _bytesPerSecond) - _tokens) / _bytesPerSecond);
            }

            await Task.Delay(delay < TimeSpan.FromMilliseconds(5) ? TimeSpan.FromMilliseconds(5) : delay, cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>Trecho somente leitura de um arquivo aberto, lido por posição (várias partes em paralelo no mesmo handle).</summary>
public sealed class FileSegmentStream(SafeFileHandle handle, long start, long length) : Stream
{
    private long _position;

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => length;

    public override long Position
    {
        get => _position;
        set => _position = Math.Clamp(value, 0, length);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var toRead = (int)Math.Min(buffer.Length, length - _position);
        if (toRead <= 0)
        {
            return 0;
        }

        var read = RandomAccess.Read(handle, buffer[..toRead], start + _position);
        _position += read;
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var toRead = (int)Math.Min(buffer.Length, length - _position);
        if (toRead <= 0)
        {
            return 0;
        }

        var read = await RandomAccess.ReadAsync(handle, buffer[..toRead], start + _position, cancellationToken).ConfigureAwait(false);
        _position += read;
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
    {
        SeekOrigin.Begin => offset,
        SeekOrigin.Current => _position + offset,
        _ => length + offset,
    };

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>
/// Envolve um stream de leitura: aplica o limite de banda e informa o progresso. O progresso é a maior posição já
/// lida, então releituras do SDK (rewind em retry interno) não contam duas vezes.
/// </summary>
public sealed class TransferReadStream(Stream inner, BandwidthLimiter limiter, Action<long> onProgress, bool leaveOpen = false) : Stream
{
    private long _reported;

    public override bool CanRead => true;

    public override bool CanSeek => inner.CanSeek;

    public override bool CanWrite => false;

    public override long Length => inner.Length;

    public override long Position
    {
        get => inner.Position;
        set => inner.Position = value;
    }

    public long Reported => _reported;

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        limiter.WaitAsync(buffer.Length, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var read = inner.Read(buffer);
        Report(read);
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        // Lê em blocos de até 64 KiB para o limite de banda ficar suave.
        var slice = buffer.Length > 65536 ? buffer[..65536] : buffer;
        await limiter.WaitAsync(slice.Length, cancellationToken).ConfigureAwait(false);
        var read = await inner.ReadAsync(slice, cancellationToken).ConfigureAwait(false);
        Report(read);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !leaveOpen)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }

    private void Report(int read)
    {
        if (read <= 0)
        {
            return;
        }

        var position = inner.CanSeek ? inner.Position : _reported + read;
        if (position > _reported)
        {
            onProgress(position - _reported);
            _reported = position;
        }
    }
}

/// <summary>Content-Type pela extensão, para o navegador abrir o arquivo corretamente a partir da URL.</summary>
public static class MimeTypes
{
    private static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        [".txt"] = "text/plain",
        [".log"] = "text/plain",
        [".csv"] = "text/csv",
        [".htm"] = "text/html",
        [".html"] = "text/html",
        [".css"] = "text/css",
        [".js"] = "text/javascript",
        [".mjs"] = "text/javascript",
        [".json"] = "application/json",
        [".xml"] = "application/xml",
        [".md"] = "text/markdown",
        [".yaml"] = "application/yaml",
        [".yml"] = "application/yaml",
        [".pdf"] = "application/pdf",
        [".zip"] = "application/zip",
        [".gz"] = "application/gzip",
        [".tar"] = "application/x-tar",
        [".7z"] = "application/x-7z-compressed",
        [".doc"] = "application/msword",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xls"] = "application/vnd.ms-excel",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".ppt"] = "application/vnd.ms-powerpoint",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".svg"] = "image/svg+xml",
        [".ico"] = "image/x-icon",
        [".bmp"] = "image/bmp",
        [".tif"] = "image/tiff",
        [".tiff"] = "image/tiff",
        [".mp3"] = "audio/mpeg",
        [".wav"] = "audio/wav",
        [".mp4"] = "video/mp4",
        [".webm"] = "video/webm",
        [".mov"] = "video/quicktime",
        [".woff"] = "font/woff",
        [".woff2"] = "font/woff2",
        [".parquet"] = "application/vnd.apache.parquet",
    };

    public static string Get(string fileName) =>
        Map.TryGetValue(Path.GetExtension(fileName), out var type) ? type : "application/octet-stream";
}
