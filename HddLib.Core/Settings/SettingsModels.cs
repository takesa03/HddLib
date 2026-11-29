using System.Text.Json.Serialization;

namespace HddLib.Core.Settings;

/// <summary>除外フォルダのプリセット一式（Data\exclude_presets.json）。</summary>
public sealed class ExcludeSettings
{
    /// <summary>隠し属性のファイルを記録しない。</summary>
    [JsonPropertyName("skipHiddenFiles")] public bool SkipHiddenFiles { get; set; }

    [JsonPropertyName("presets")] public List<ExcludePreset> Presets { get; set; } = new();
}

/// <summary>名前付きの除外ルールの組。</summary>
public sealed class ExcludePreset
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;

    /// <summary>1行1ルール。書き方は <see cref="Scanning.ExcludeRuleSet"/> を参照。</summary>
    [JsonPropertyName("rules")] public List<string> Rules { get; set; } = new();
}

/// <summary>管理対象の拡張子（Data\extensions.json）。</summary>
public sealed class ExtensionSettings
{
    [JsonPropertyName("categories")] public List<ExtensionCategory> Categories { get; set; } = new();
}

public sealed class ExtensionCategory
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;

    /// <summary>管理対象の拡張子（ドットなし・大文字小文字は区別しない）。</summary>
    [JsonPropertyName("extensions")] public List<string> Extensions { get; set; } = new();

    /// <summary>追加候補（設定画面で有効にすると <see cref="Extensions"/> へ移す）。</summary>
    [JsonPropertyName("candidates")] public List<string> Candidates { get; set; } = new();
}

/// <summary>アプリの動作の設定（Data\app_settings.json）。</summary>
public sealed class AppSettings
{
    /// <summary>スキャンのあと、重複の可能性があるファイル（同じサイズの相手がいるもの）の部分ハッシュを続けて計算する。</summary>
    [JsonPropertyName("quickHashAfterScan")] public bool QuickHashAfterScan { get; set; } = true;
}
