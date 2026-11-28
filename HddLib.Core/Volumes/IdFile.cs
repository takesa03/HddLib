using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;

namespace HddLib.Core.Volumes;

/// <summary>
/// スキャンルートの最上位に置く <c>.hddlib_id</c>。ボリュームを ID で見分けるための小さな JSON ファイル。
/// 隠し属性を付ける。書けない場所（読み取り専用・権限なし）では使わない。
/// </summary>
public sealed class IdFile
{
    public const string FileName = ".hddlib_id";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };

    [JsonPropertyName("uid")] public string Uid { get; set; } = "";
    [JsonPropertyName("created")] public string Created { get; set; } = "";
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("app")] public string App { get; set; } = "HddLib";

    public static string NewUid() => "id:" + Guid.NewGuid().ToString("N");

    /// <summary>ID ファイルを読む。無い・読めない・壊れているときは null。</summary>
    public static IdFile? TryRead(string rootPath)
    {
        try
        {
            var path = Path.Combine(rootPath, FileName);
            if (!File.Exists(path)) return null;
            var f = JsonSerializer.Deserialize<IdFile>(File.ReadAllText(path), Json);
            return f != null && f.Uid.StartsWith("id:", StringComparison.Ordinal) ? f : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>ID ファイルを書く。書けなかったら false（理由は <paramref name="error"/>）。</summary>
    public static bool TryWrite(string rootPath, IdFile id, out string? error)
    {
        var path = Path.Combine(rootPath, FileName);
        try
        {
            if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal);   // 隠し属性のままだと上書きできない
            File.WriteAllText(path, JsonSerializer.Serialize(id, Json));
            File.SetAttributes(path, FileAttributes.Hidden);
            // 書いたものを読み戻して確認する（書き込みが黙って捨てられる共有もある）
            var back = TryRead(rootPath);
            if (back?.Uid != id.Uid) { error = "書き込んだ内容を読み戻せませんでした"; return false; }
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }
}
