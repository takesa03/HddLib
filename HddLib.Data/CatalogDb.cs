using System.Globalization;
using System.Reflection;
using Microsoft.Data.Sqlite;

namespace HddLib.Data;

/// <summary>カタログ DB（SQLite）への接続。開くときにスキーマを作る・更新する。</summary>
public sealed class CatalogDb : IDisposable
{
    public const int SchemaVersion = 1;

    private CatalogDb(SqliteConnection conn, string path)
    {
        Connection = conn;
        Path = path;
    }

    public SqliteConnection Connection { get; }
    public string Path { get; }

    public static CatalogDb Open(string path)
    {
        var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        conn.Open();

        var db = new CatalogDb(conn, path);
        db.Exec("PRAGMA journal_mode = WAL;");
        db.Exec("PRAGMA synchronous = NORMAL;");
        db.Exec("PRAGMA foreign_keys = ON;");
        db.Exec("PRAGMA temp_store = MEMORY;");
        db.Exec("PRAGMA cache_size = -65536;");   // 64MB
        db.EnsureSchema();
        return db;
    }

    private void EnsureSchema()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("HddLib.Data.schema.sql")!;
        using var r = new StreamReader(s);
        Exec(r.ReadToEnd());

        var v = Scalar("SELECT value FROM meta WHERE key = 'schema_version'");
        if (v == null)
            Exec("INSERT INTO meta(key, value) VALUES ('schema_version', $v)", ("$v", SchemaVersion.ToString(CultureInfo.InvariantCulture)));
        else if (int.Parse((string)v, CultureInfo.InvariantCulture) > SchemaVersion)
            throw new InvalidOperationException($"この DB は新しい版のアプリで作られています（スキーマ版 {v}）");
    }

    public int Exec(string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = Command(sql, args);
        return cmd.ExecuteNonQuery();
    }

    public object? Scalar(string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = Command(sql, args);
        var v = cmd.ExecuteScalar();
        return v is DBNull ? null : v;
    }

    public SqliteCommand Command(string sql, params (string Name, object? Value)[] args)
    {
        var cmd = Connection.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, val) in args) cmd.Parameters.AddWithValue(n, val ?? DBNull.Value);
        return cmd;
    }

    /// <summary>DB を別のファイルへコピーする（使用中でも壊れない SQLite のバックアップ機能を使う）。</summary>
    public void BackupTo(string destPath)
    {
        using var dest = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = destPath, Pooling = false }.ToString());
        dest.Open();
        Connection.BackupDatabase(dest);
    }

    public static string Now() => DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public void Dispose() => Connection.Dispose();
}
