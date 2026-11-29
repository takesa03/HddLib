using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace HddLib.Core.Settings;

/// <summary>
/// アプリフォルダの Data\ にある設定ファイルの読み書き。
/// ファイルが無ければ組み込みの既定値（Defaults\*.json）を書き出してから使う。
/// </summary>
public sealed class SettingsStore
{
    public const string ExcludeFileName = "exclude_presets.json";
    public const string ExtensionsFileName = "extensions.json";
    public const string AppFileName = "app_settings.json";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),   // 日本語をそのまま書く
    };

    public SettingsStore(string dataDir)
    {
        DataDir = dataDir;
    }

    public string DataDir { get; }

    public ExcludeSettings LoadExclude() => Load<ExcludeSettings>(ExcludeFileName);
    public ExtensionSettings LoadExtensions() => Load<ExtensionSettings>(ExtensionsFileName);

    public void Save(ExcludeSettings s) => Save(ExcludeFileName, s);
    public void Save(ExtensionSettings s) => Save(ExtensionsFileName, s);
    public void Save(AppSettings s) => Save(AppFileName, s);

    /// <summary>アプリの動作の設定。ファイルが無ければ既定値（書き出さない）。</summary>
    public AppSettings LoadApp()
    {
        var path = Path.Combine(DataDir, AppFileName);
        if (!File.Exists(path)) return new AppSettings();
        using var fs = File.OpenRead(path);
        return JsonSerializer.Deserialize<AppSettings>(fs, Json) ?? new AppSettings();
    }

    /// <summary>組み込みの既定値（「既定に戻す」用）。</summary>
    public static ExcludeSettings DefaultExclude() => ReadDefault<ExcludeSettings>(ExcludeFileName);
    public static ExtensionSettings DefaultExtensions() => ReadDefault<ExtensionSettings>(ExtensionsFileName);

    private T Load<T>(string fileName) where T : class
    {
        var path = Path.Combine(DataDir, fileName);
        if (File.Exists(path))
        {
            using var fs = File.OpenRead(path);
            return JsonSerializer.Deserialize<T>(fs, Json) ?? throw new InvalidDataException($"{path} を読めません");
        }
        var def = ReadDefault<T>(fileName);
        Save(fileName, def);
        return def;
    }

    private void Save<T>(string fileName, T value)
    {
        Directory.CreateDirectory(DataDir);
        var path = Path.Combine(DataDir, fileName);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Json));
        File.Move(tmp, path, overwrite: true);
    }

    private static T ReadDefault<T>(string fileName)
    {
        var asm = Assembly.GetExecutingAssembly();
        using var s = asm.GetManifestResourceStream("HddLib.Core." + fileName)
            ?? throw new InvalidOperationException($"組み込みの既定値 {fileName} がありません");
        return JsonSerializer.Deserialize<T>(s, Json)!;
    }
}
