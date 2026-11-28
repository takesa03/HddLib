using HddLib.Core.Settings;

namespace HddLib.Core.Scanning;

/// <summary>管理対象の拡張子の集合。大文字小文字は区別しない。</summary>
public sealed class ExtensionFilter
{
    private readonly HashSet<string> _exts;
    private readonly Dictionary<string, string> _category;

    public ExtensionFilter(IEnumerable<(string Ext, string Category)> items)
    {
        _exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _category = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (ext, cat) in items)
        {
            var e = Normalize(ext);
            if (e.Length == 0) continue;
            _exts.Add(e);
            _category.TryAdd(e, cat);
        }
    }

    public static ExtensionFilter FromSettings(ExtensionSettings s)
        => new(s.Categories.Where(c => c.Enabled).SelectMany(c => c.Extensions.Select(e => (e, c.Name))));

    /// <summary>すべての拡張子を対象にする（テスト・調査用）。</summary>
    public static ExtensionFilter All { get; } = new(Array.Empty<(string, string)>()) { _all = true };

    private bool _all;

    public int Count => _exts.Count;

    public IReadOnlyCollection<string> Extensions => _exts;

    public bool IsTarget(string ext) => _all || _exts.Contains(ext);

    public string? CategoryOf(string ext) => _category.TryGetValue(ext, out var c) ? c : null;

    /// <summary>ファイル名から拡張子を取り出す（ドットなし・小文字）。無ければ空文字。</summary>
    public static string ExtensionOf(string fileName)
    {
        int dot = fileName.LastIndexOf('.');
        if (dot <= 0 || dot == fileName.Length - 1) return "";
        return fileName[(dot + 1)..].ToLowerInvariant();
    }

    public static string Normalize(string ext) => ext.Trim().TrimStart('.').ToLowerInvariant();
}
