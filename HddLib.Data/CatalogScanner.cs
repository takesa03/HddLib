using HddLib.Core.Scanning;
using HddLib.Core.Settings;
using HddLib.Core.Volumes;

namespace HddLib.Data;

/// <summary>1つのフォルダ（スキャン対象フォルダ、または部分スキャンで選んだフォルダ）の結果。</summary>
public sealed record RootScanResult(string RelPath, ScanSummary Summary, ApplyResult? Applied, string? Error);

/// <summary>ボリュームのスキャン全体の結果。</summary>
public sealed record VolumeScanResult(VolumeRecord Volume, bool IsNewVolume, string? Warning, IReadOnlyList<RootScanResult> Roots, bool Cancelled);

/// <summary>
/// パスからボリュームを特定・登録し、スキャンして DB に反映する（アプリと hddscan の共通処理）。
/// </summary>
public sealed class CatalogScanner
{
    private readonly CatalogDb _db;
    private readonly SettingsStore _settings;
    private readonly VolumeRepository _volumes;

    public CatalogScanner(CatalogDb db, SettingsStore settings)
    {
        _db = db;
        _settings = settings;
        _volumes = new VolumeRepository(db);
    }

    public VolumeRepository Volumes => _volumes;

    /// <summary>パスのボリュームを特定し、無ければ登録する（スキャンはしない）。</summary>
    public VolumeMatch Register(string path, bool writeIdFile = true, string? displayName = null)
    {
        var loc = VolumeIdentifier.Locate(path);
        var probe = VolumeIdentifier.Probe(loc.RootPath);
        return _volumes.FindOrRegister(probe, writeIdFile, displayName);
    }

    /// <summary>
    /// スキャンする。<paramref name="path"/> がボリュームのルートならスキャン対象フォルダをすべて、
    /// それより下のフォルダならそのフォルダだけを調べる（部分スキャン）。
    /// </summary>
    public VolumeScanResult Scan(string path, bool writeIdFile = true, string? displayName = null,
        IProgress<(string Root, ScanProgress Progress)>? progress = null, CancellationToken ct = default)
    {
        var loc = VolumeIdentifier.Locate(path);
        var probe = VolumeIdentifier.Probe(loc.RootPath);
        var match = _volumes.FindOrRegister(probe, writeIdFile, displayName);
        var vol = match.Volume;
        var roots = _volumes.Roots(vol.Id);

        List<string> targets;
        bool full;
        if (loc.RelPath.Length == 0)
        {
            targets = roots.Where(r => r.Enabled).Select(r => r.RelPath).ToList();
            // 別のスキャン対象フォルダの中にあるものは重複するので除く
            targets = targets.Where(t => !targets.Any(o => o != t && (o.Length == 0 || t.StartsWith(o + "\\", StringComparison.OrdinalIgnoreCase)))).ToList();
            full = true;
        }
        else
        {
            targets = new List<string> { loc.RelPath };
            full = false;
        }

        var exclude = _settings.LoadExclude();
        var options = new ScanOptions
        {
            Rules = ExcludeRuleSet.FromSettings(exclude, vol.DisabledPresets, vol.ExtraRules),
            Extensions = ExtensionFilter.FromSettings(_settings.LoadExtensions()),
            SkipHiddenFiles = exclude.SkipHiddenFiles,
        };

        var scanner = new FileSystemScanner();
        var results = new List<RootScanResult>();
        var now = CatalogDb.Now();
        bool cancelled = false;
        var rootRels = roots.Select(r => r.RelPath).ToList();

        // 管理対象外の拡張子の集計は、スキャン対象フォルダすべてを調べるときに作り直す（部分スキャンでは変えない）
        if (full) _db.Exec("DELETE FROM ext_stats WHERE volume_id = $v", ("$v", vol.Id));

        foreach (var rel in targets)
        {
            using var writer = new ScanWriter(_db, vol.Id, rel, now, full, rootRels);
            var p = progress == null ? null : new Progress<ScanProgress>(sp => progress.Report((rel, sp)));
            var summary = scanner.Scan(probe.RootPath, rel, options, writer, p, ct);
            if (summary.Cancelled)
            {
                writer.Abort();
                results.Add(new RootScanResult(rel, summary, null, "キャンセルしました"));
                cancelled = true;
                break;
            }
            try
            {
                var applied = writer.Complete();
                results.Add(new RootScanResult(rel, summary, applied, null));
                _db.Exec("UPDATE scan_roots SET last_scanned_at = $now WHERE volume_id = $v AND rel_path = $r",
                    ("$now", now), ("$v", vol.Id), ("$r", rel));
            }
            catch (IOException ex)
            {
                results.Add(new RootScanResult(rel, summary, null, ex.Message));
            }
        }

        // フォルダの重複検出用の署名を作り直す（名前とサイズだけから作るので速い）
        if (results.Any(r => r.Applied != null))
            new DuplicateRepository(_db).RecomputeFolderSignatures(vol.Id);

        if (full && !cancelled && results.Any(r => r.Applied != null))
        {
            _db.Exec("UPDATE volumes SET last_scanned_at = $now, last_scan_source = $src WHERE id = $id",
                ("$now", now), ("$src", probe.Kind == MediaKind.Network ? "network" : "local"), ("$id", vol.Id));
        }

        return new VolumeScanResult(_volumes.Get(vol.Id)!, match.IsNew, match.Warning, results, cancelled);
    }
}
