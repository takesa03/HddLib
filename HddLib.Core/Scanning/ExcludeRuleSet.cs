using System.Text;
using System.Text.RegularExpressions;
using HddLib.Core.Settings;

namespace HddLib.Core.Scanning;

/// <summary>フォルダをどう扱うか。</summary>
public enum DirDecision
{
    /// <summary>通常どおり中を調べる。</summary>
    Include,
    /// <summary>除外されているが、例外ルール（!）に当たるものが中にあるかもしれないので、中を辿るだけ辿る。</summary>
    TraverseOnly,
    /// <summary>中に入らない。</summary>
    Skip,
}

/// <summary>
/// 除外ルールを解釈したもの。1行1ルールで、書き方は次のとおり。
/// <list type="bullet">
/// <item><c>\Windows</c> のように <c>\</c> で始まる → ボリュームのルートからのパスに一致</item>
/// <item><c>node_modules</c> のように名前だけ → どの階層でもその名前に一致</item>
/// <item>末尾が <c>\</c> → フォルダだけに一致（無ければフォルダとファイルの両方）</item>
/// <item><c>*</c> と <c>?</c> のワイルドカード（<c>\</c> はまたがない）</item>
/// <item><c>re:</c> で始まる → ルートからの相対パス（例 <c>Users\taro\Pictures</c>）への正規表現</item>
/// <item><c>!</c> で始まる → 例外（除外しない）。除外より優先する</item>
/// <item>空行と <c>#</c> で始まる行は無視</item>
/// </list>
/// 大文字小文字は区別しない。相対パスはボリュームのルートからで、先頭に <c>\</c> を付けない（ルート自身は空文字）。
/// </summary>
public sealed class ExcludeRuleSet
{
    /// <summary>アプリ自身が置く ID ファイル。どの設定でも常に除外する。</summary>
    public const string IdFileName = ".hddlib_id";

    private readonly List<Rule> _excludes = new();
    private readonly List<Rule> _includes = new();

    private ExcludeRuleSet() { }

    public static ExcludeRuleSet Empty { get; } = new();

    public int Count => _excludes.Count + _includes.Count;

    /// <summary>プリセットのうち有効なもの（ボリュームで無効にしたものを除く）と、追加ルールから作る。</summary>
    public static ExcludeRuleSet FromSettings(ExcludeSettings settings, IEnumerable<string>? disabledPresets = null, IEnumerable<string>? extraRules = null)
    {
        var disabled = new HashSet<string>(disabledPresets ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        var lines = settings.Presets.Where(p => p.Enabled && !disabled.Contains(p.Name)).SelectMany(p => p.Rules);
        if (extraRules != null) lines = lines.Concat(extraRules);
        return Compile(lines);
    }

    public static ExcludeRuleSet Compile(IEnumerable<string> lines)
    {
        var set = new ExcludeRuleSet();
        foreach (var raw in lines)
        {
            var rule = Rule.Parse(raw);
            if (rule == null) continue;
            (rule.Negate ? set._includes : set._excludes).Add(rule);
        }
        return set;
    }

    /// <summary>ルールの書き方が正しいか調べる（設定画面用）。正しければ null。</summary>
    public static string? Validate(string line)
    {
        try { Rule.Parse(line); return null; }
        catch (ArgumentException ex) { return ex.Message; }
    }

    /// <summary>フォルダの扱いを決める。</summary>
    /// <param name="relPath">フォルダの相対パス</param>
    /// <param name="name">フォルダ名</param>
    /// <param name="parentExcluded">親が <see cref="DirDecision.TraverseOnly"/> だったか</param>
    public DirDecision EvaluateDir(string relPath, string name, bool parentExcluded)
    {
        if (Matches(_includes, relPath, name, isDir: true)) return DirDecision.Include;
        bool excluded = parentExcluded || Matches(_excludes, relPath, name, isDir: true);
        if (!excluded) return DirDecision.Include;
        return MayContainInclude(relPath) ? DirDecision.TraverseOnly : DirDecision.Skip;
    }

    /// <summary>ファイルを記録しないか。</summary>
    /// <param name="dirExcluded">ファイルのあるフォルダが <see cref="DirDecision.TraverseOnly"/> か</param>
    public bool IsFileExcluded(string relPath, string name, bool dirExcluded)
    {
        if (name.Equals(IdFileName, StringComparison.OrdinalIgnoreCase)) return true;
        if (Matches(_includes, relPath, name, isDir: false)) return false;
        return dirExcluded || Matches(_excludes, relPath, name, isDir: false);
    }

    private static bool Matches(List<Rule> rules, string relPath, string name, bool isDir)
    {
        foreach (var r in rules)
            if (r.IsMatch(relPath, name, isDir)) return true;
        return false;
    }

    /// <summary>このフォルダの下に、ルートから書いた例外ルールに当たるものがあり得るか。</summary>
    private bool MayContainInclude(string relPath)
    {
        if (_includes.Count == 0) return false;
        var segs = relPath.Length == 0 ? Array.Empty<string>() : relPath.Split('\\');
        foreach (var r in _includes)
            if (r.MayHaveDescendantMatch(segs)) return true;
        return false;
    }

    private enum Kind { Name, Anchored, Regex }

    private sealed class Rule
    {
        public bool Negate;
        public bool DirOnly;
        public Kind Kind;
        public Regex Regex = null!;
        public Regex[] Segments = Array.Empty<Regex>();   // Anchored のときの各階層

        public static Rule? Parse(string raw)
        {
            var s = raw.Trim();
            if (s.Length == 0 || s.StartsWith('#')) return null;

            var r = new Rule();
            if (s.StartsWith('!')) { r.Negate = true; s = s[1..].Trim(); }

            if (s.StartsWith("re:", StringComparison.OrdinalIgnoreCase))
            {
                r.Kind = Kind.Regex;
                r.Regex = new Regex(s[3..], RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                return r;
            }

            s = s.Replace('/', '\\');
            if (s.EndsWith('\\')) { r.DirOnly = true; s = s.TrimEnd('\\'); }
            if (s.Length == 0) throw new ArgumentException($"ルールが空です: {raw}");

            if (s.StartsWith('\\') || s.Contains('\\'))
            {
                r.Kind = Kind.Anchored;
                var parts = s.TrimStart('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
                r.Segments = parts.Select(p => new Regex("^" + WildcardToRegex(p) + "$", Opts)).ToArray();
                r.Regex = new Regex("^" + string.Join(@"\\", parts.Select(WildcardToRegex)) + "$", Opts);
            }
            else
            {
                r.Kind = Kind.Name;
                r.Regex = new Regex("^" + WildcardToRegex(s) + "$", Opts);
            }
            return r;
        }

        private const RegexOptions Opts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        public bool IsMatch(string relPath, string name, bool isDir)
        {
            if (DirOnly && !isDir) return false;
            return Kind switch
            {
                Kind.Name => Regex.IsMatch(name),
                _ => Regex.IsMatch(relPath),
            };
        }

        /// <summary>
        /// フォルダ（階層 <paramref name="dirSegs"/>）の下にこのルールに一致するものがあり得るか。
        /// 名前だけのルールや正規表現はどこにでも一致し得るので true。
        /// </summary>
        public bool MayHaveDescendantMatch(string[] dirSegs)
        {
            if (Kind != Kind.Anchored) return true;
            if (dirSegs.Length >= Segments.Length) return false;
            for (int i = 0; i < dirSegs.Length; i++)
                if (!Segments[i].IsMatch(dirSegs[i])) return false;
            return true;
        }

        private static string WildcardToRegex(string pattern)
        {
            var sb = new StringBuilder();
            foreach (var c in pattern)
            {
                sb.Append(c switch
                {
                    '*' => @"[^\\]*",
                    '?' => @"[^\\]",
                    _ => Regex.Escape(c.ToString()),
                });
            }
            return sb.ToString();
        }
    }
}
