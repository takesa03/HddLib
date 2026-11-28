using System.Diagnostics;
using HddLib.Core.Hashing;

namespace HddLib.Data;

public sealed record HashProgress(int Done, int Total, long Bytes, long TotalBytes, int Errors, string Current, TimeSpan Elapsed);

public sealed record HashResult(int Hashed, int Errors, long Bytes, TimeSpan Elapsed, bool Cancelled);

/// <summary>部分ハッシュ・全体ハッシュをまとめて計算し、少しずつ DB に保存する（途中でキャンセルしても計算済みの分は残る）。</summary>
public sealed class HashRunner
{
    private const int SaveEvery = 200;
    private readonly DuplicateRepository _repo;

    public HashRunner(DuplicateRepository repo) => _repo = repo;

    /// <summary>重複の可能性があるファイルの部分ハッシュを計算する。</summary>
    public HashResult RunQuick(IReadOnlyList<HashTarget> targets, IProgress<HashProgress>? progress = null, CancellationToken ct = default)
        => Run(targets, full: false, progress, ct);

    /// <summary>全体ハッシュを計算する（ファイル全体を読むので時間がかかる）。</summary>
    public HashResult RunFull(IReadOnlyList<HashTarget> targets, IProgress<HashProgress>? progress = null, CancellationToken ct = default)
        => Run(targets, full: true, progress, ct);

    private HashResult Run(IReadOnlyList<HashTarget> targets, bool full, IProgress<HashProgress>? progress, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var pending = new List<(long, byte[])>();
        long totalBytes = full ? targets.Sum(t => t.Size) : targets.Sum(t => Math.Min(t.Size, 3L * FileHasher.ChunkSize));
        long bytes = 0;
        int done = 0, errors = 0;
        var last = TimeSpan.Zero;
        bool cancelled = false;

        void Flush()
        {
            if (pending.Count == 0) return;
            if (full) _repo.SaveFullHashes(pending); else _repo.SaveQuickHashes(pending);
            pending.Clear();
        }

        foreach (var t in targets)
        {
            if (ct.IsCancellationRequested) { cancelled = true; break; }
            try
            {
                byte[] h;
                if (full)
                {
                    h = FileHasher.FullHash(t.Path, n =>
                    {
                        bytes += n;
                        if (progress != null && sw.Elapsed - last > TimeSpan.FromMilliseconds(250))
                        {
                            last = sw.Elapsed;
                            progress.Report(new HashProgress(done, targets.Count, bytes, totalBytes, errors, t.Path, sw.Elapsed));
                        }
                    }, ct);
                }
                else
                {
                    h = FileHasher.QuickHash(t.Path);
                    bytes += Math.Min(t.Size, 3L * FileHasher.ChunkSize);
                }
                pending.Add((t.FileId, h));
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors++;   // 消えた・読めないファイル。次のスキャンで記録が直る
            }
            done++;
            if (pending.Count >= SaveEvery) Flush();
            if (progress != null && sw.Elapsed - last > TimeSpan.FromMilliseconds(250))
            {
                last = sw.Elapsed;
                progress.Report(new HashProgress(done, targets.Count, bytes, totalBytes, errors, t.Path, sw.Elapsed));
            }
        }
        Flush();
        progress?.Report(new HashProgress(done, targets.Count, bytes, totalBytes, errors, "", sw.Elapsed));
        return new HashResult(done - errors, errors, bytes, sw.Elapsed, cancelled);
    }
}
