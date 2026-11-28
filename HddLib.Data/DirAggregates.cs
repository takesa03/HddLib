using Microsoft.Data.Sqlite;

namespace HddLib.Data;

/// <summary>フォルダごとの合計サイズ・ファイル数（配下すべて）の計算と、空のフォルダの整理。</summary>
internal static class DirAggregates
{
    /// <summary>
    /// ボリュームのフォルダの合計を計算し直す。管理対象のファイルが1つも無いフォルダは、<paramref name="keep"/> が true のもの以外を消す。
    /// </summary>
    /// <returns>消したフォルダの数</returns>
    public static long Recalculate(SqliteConnection conn, SqliteTransaction tx, long volumeId, Func<string, bool> keep)
    {
        SqliteCommand Cmd(string sql)
        {
            var c = conn.CreateCommand();
            c.CommandText = sql;
            c.Transaction = tx;
            c.Parameters.AddWithValue("$v", volumeId);
            return c;
        }

        var nodes = new Dictionary<long, Node>();
        using (var cmd = Cmd("SELECT id, parent_id, rel_path, total_size, file_count FROM dirs WHERE volume_id = $v"))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                nodes[r.GetInt64(0)] = new Node(r.IsDBNull(1) ? null : r.GetInt64(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4));

        using (var cmd = Cmd("SELECT f.dir_id, SUM(f.size), COUNT(*) FROM files f JOIN dirs d ON d.id = f.dir_id WHERE d.volume_id = $v GROUP BY f.dir_id"))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                var n = nodes[r.GetInt64(0)];
                n.Size = r.GetInt64(1);
                n.Count = r.GetInt64(2);
            }

        // 深い順に親へ足し込む
        foreach (var n in nodes.Values.OrderByDescending(n => n.Depth))
            if (n.Parent is long p && nodes.TryGetValue(p, out var pn))
            {
                pn.Size += n.Size;
                pn.Count += n.Count;
            }

        bool Removable(Node n) => n.Count == 0 && !keep(n.Rel);

        long pruned = 0;
        using (var del = Cmd("DELETE FROM dirs WHERE id = $id"))
        {
            var idp = del.Parameters.Add("$id", SqliteType.Integer);
            // 親から消せば子は連鎖で消えるので、親が残るものだけ消す
            foreach (var (id, n) in nodes)
            {
                if (!Removable(n)) continue;
                if (n.Parent is long p && nodes.TryGetValue(p, out var pn) && Removable(pn)) continue;
                idp.Value = id;
                pruned += del.ExecuteNonQuery();
            }
        }

        using var upd = Cmd("UPDATE dirs SET total_size = $s, file_count = $c WHERE id = $id");
        var sp = upd.Parameters.Add("$s", SqliteType.Integer);
        var cp = upd.Parameters.Add("$c", SqliteType.Integer);
        var ip = upd.Parameters.Add("$id", SqliteType.Integer);
        foreach (var (id, n) in nodes)
        {
            if (Removable(n) || (n.Size == n.OldSize && n.Count == n.OldCount)) continue;
            sp.Value = n.Size;
            cp.Value = n.Count;
            ip.Value = id;
            upd.ExecuteNonQuery();
        }
        return pruned;
    }

    private sealed class Node(long? parent, string rel, long oldSize, long oldCount)
    {
        public long? Parent { get; } = parent;
        public string Rel { get; } = rel;
        public int Depth { get; } = rel.Length == 0 ? 0 : rel.Count(c => c == '\\') + 1;
        public long OldSize { get; } = oldSize;
        public long OldCount { get; } = oldCount;
        public long Size { get; set; }
        public long Count { get; set; }
    }
}
