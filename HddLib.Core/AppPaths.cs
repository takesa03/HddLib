namespace HddLib.Core;

/// <summary>DB と設定の置き場所。既定はアプリ（exe）と同じフォルダの Data\。</summary>
public static class AppPaths
{
    public const string DataDirName = "Data";
    public const string CatalogFileName = "catalog.db";

    /// <summary>環境変数 HDDLIB_DATA があればそれを、無ければ exe と同じフォルダの Data\ を使う。</summary>
    public static string DefaultDataDir()
    {
        var env = Environment.GetEnvironmentVariable("HDDLIB_DATA");
        if (!string.IsNullOrWhiteSpace(env)) return Path.GetFullPath(env);
        return Path.Combine(AppContext.BaseDirectory, DataDirName);
    }

    public static string CatalogPath(string dataDir) => Path.Combine(dataDir, CatalogFileName);
}
