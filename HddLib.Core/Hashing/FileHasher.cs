using System.Buffers;
using System.IO.Hashing;

namespace HddLib.Core.Hashing;

/// <summary>
/// 重複検出のためのハッシュ（XxHash128、16 バイト）。
/// <list type="bullet">
/// <item>部分ハッシュ: 先頭・中央・末尾の 64KB とサイズから作る。巨大なファイルでも 192KB しか読まないので速い</item>
/// <item>全体ハッシュ: ファイル全体から作る。部分ハッシュが一致したものだけを確定させるのに使う</item>
/// </list>
/// どちらも読み取り専用で開き、他のアプリが使っていても読める範囲で読む。
/// </summary>
public static class FileHasher
{
    public const int ChunkSize = 64 * 1024;

    /// <summary>クラウド同期のプレースホルダなど、読むとダウンロードが始まるファイルの属性。これらは読まない。</summary>
    public const int DoNotReadAttributes = 0x00001000 /* Offline */ | 0x00040000 /* RecallOnOpen */ | 0x00400000 /* RecallOnDataAccess */;

    public static bool ShouldNotRead(int attributes) => (attributes & DoNotReadAttributes) != 0;

    public static byte[] QuickHash(string path)
    {
        using var fs = Open(path, ChunkSize);
        long size = fs.Length;
        var h = new XxHash128();
        h.Append(BitConverter.GetBytes(size));
        var buf = ArrayPool<byte>.Shared.Rent(ChunkSize);
        try
        {
            if (size <= 3L * ChunkSize)
            {
                int n;
                while ((n = fs.Read(buf, 0, ChunkSize)) > 0) h.Append(buf.AsSpan(0, n));
            }
            else
            {
                foreach (var pos in new[] { 0L, size / 2 - ChunkSize / 2, size - ChunkSize })
                {
                    fs.Position = pos;
                    int got = ReadFully(fs, buf, ChunkSize);
                    h.Append(buf.AsSpan(0, got));
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
        return h.GetCurrentHash();
    }

    /// <summary>全体ハッシュ。<paramref name="bytesRead"/> に読んだバイト数を少しずつ知らせる。</summary>
    public static byte[] FullHash(string path, Action<long>? bytesRead = null, CancellationToken ct = default)
    {
        const int bufSize = 1024 * 1024;
        using var fs = Open(path, bufSize);
        var h = new XxHash128();
        var buf = ArrayPool<byte>.Shared.Rent(bufSize);
        try
        {
            int n;
            while ((n = fs.Read(buf, 0, bufSize)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                h.Append(buf.AsSpan(0, n));
                bytesRead?.Invoke(n);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
        return h.GetCurrentHash();
    }

    private static FileStream Open(string path, int bufferSize)
        => new(path, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = 0,   // 自前のバッファで読む
            Options = FileOptions.SequentialScan,
        });

    private static int ReadFully(Stream s, byte[] buf, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = s.Read(buf, total, count - total);
            if (n == 0) break;
            total += n;
        }
        return total;
    }
}
