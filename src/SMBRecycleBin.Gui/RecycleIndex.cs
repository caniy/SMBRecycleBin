using Microsoft.Data.Sqlite;

namespace SMBRecycleBin.Gui;

/// <summary>
/// SQLite 回收站索引: 加速大量文件的搜索与分页显示
/// 文件系统是真相源, DB 是缓存层 — 坏了大不了删掉重建
/// </summary>
public sealed class RecycleIndex : IDisposable
{
    private readonly SqliteConnection _conn;

    public RecycleIndex(string dbPath)
    {
        var dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        _conn = new SqliteConnection($"Data Source={dbPath}");
        _conn.Open();

        using var pragmaCmd = _conn.CreateCommand();
        pragmaCmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;";
        pragmaCmd.ExecuteNonQuery();

        using var schemaCmd = _conn.CreateCommand();
        schemaCmd.CommandText = @"
            CREATE TABLE IF NOT EXISTS recycle_items (
                recycle_path    TEXT NOT NULL PRIMARY KEY,
                original_name   TEXT NOT NULL,
                original_rel    TEXT NOT NULL,
                delete_time     TEXT NOT NULL,
                delete_date     TEXT NOT NULL,
                file_size       INTEGER NOT NULL,
                share_name      TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_ri_date  ON recycle_items(delete_date);
            CREATE INDEX IF NOT EXISTS idx_ri_name  ON recycle_items(original_name);
            CREATE INDEX IF NOT EXISTS idx_ri_share ON recycle_items(share_name);
            -- 分页查询按 share_name 过滤 + delete_time 排序, 缺这个复合索引时
            -- 每次 LIMIT/OFFSET 都要全表排序, 滚动到列表后段会明显卡顿
            CREATE INDEX IF NOT EXISTS idx_ri_share_time ON recycle_items(share_name, delete_time DESC);
        ";
        schemaCmd.ExecuteNonQuery();
    }

    // ========== 同步 ==========

    /// <summary>
    /// 将磁盘上的回收站目录与数据库同步
    /// 回收站目录不存在时视为「离线」(硬盘轮换/盘符变更), 跳过同步并保留全部索引记录,
    /// 避免把"暂时看不到"误判为"全部被删除"而清空历史
    /// </summary>
    /// <param name="onProgress">(当前序号, 总新增数), 每约 1% 回调一次, null=不汇报</param>
    /// <returns>(新插入, 已删除)</returns>
    public (int Inserted, int Deleted) SyncFiles(string recycleRoot, string shareRoot, string shareName,
        Action<int, int>? onProgress = null)
    {
        // 0. 离线保护: 目录不存在 → 不做任何增删, 索引原样保留
        if (!Directory.Exists(recycleRoot))
            return (0, 0);

        // 1. 枚举磁盘上的所有回收站文件路径
        var diskPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(recycleRoot, "*", SearchOption.AllDirectories))
            diskPaths.Add(file);

        // 2. 查询 DB 中该共享已有的文件路径
        var dbPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "SELECT recycle_path FROM recycle_items WHERE share_name = @share";
            cmd.Parameters.AddWithValue("@share", shareName);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                dbPaths.Add(reader.GetString(0));
        }

        // 3. 新文件 → INSERT (需 Parse 获取元数据)
        var newPaths = diskPaths.Except(dbPaths).ToList();
        int inserted = 0;
        if (newPaths.Count > 0)
        {
            using var txn = _conn.BeginTransaction();
            using var insertCmd = _conn.CreateCommand();
            insertCmd.CommandText = @"
                INSERT OR IGNORE INTO recycle_items
                    (recycle_path, original_name, original_rel,
                     delete_time, delete_date, file_size, share_name)
                VALUES
                    (@p, @n, @r, @t, @d, @s, @sh)";

            var total = newPaths.Count;
            var reportStep = Math.Max(1, total / 100); // ~1% 步进

            for (int i = 0; i < newPaths.Count; i++)
            {
                var path = newPaths[i];
                var item = RecycleItem.Parse(path, recycleRoot, shareRoot, shareName);
                if (item == null) continue;

                insertCmd.Parameters.Clear();
                insertCmd.Parameters.AddWithValue("@p", item.RecyclePath);
                insertCmd.Parameters.AddWithValue("@n", item.OriginalName);
                insertCmd.Parameters.AddWithValue("@r", item.OriginalRelativePath);
                insertCmd.Parameters.AddWithValue("@t", item.DeleteTime);
                insertCmd.Parameters.AddWithValue("@d", item.DeleteTime[..10]);
                insertCmd.Parameters.AddWithValue("@s", item.FileSize);
                insertCmd.Parameters.AddWithValue("@sh", item.ShareName);
                // INSERT OR IGNORE 命中已有主键时返回 0, 不能无条件自增
                inserted += insertCmd.ExecuteNonQuery();

                if (i % reportStep == 0)
                    onProgress?.Invoke(inserted, total);
            }
            txn.Commit();
        }

        // 4. 已从磁盘消失的文件 → DELETE
        var deletedPaths = dbPaths.Except(diskPaths).ToList();
        int deleted = 0;
        if (deletedPaths.Count > 0)
        {
            using var txn = _conn.BeginTransaction();
            using var delCmd = _conn.CreateCommand();
            delCmd.CommandText = "DELETE FROM recycle_items WHERE recycle_path = @p";
            foreach (var path in deletedPaths)
            {
                delCmd.Parameters.Clear();
                delCmd.Parameters.AddWithValue("@p", path);
                delCmd.ExecuteNonQuery();
                deleted++;
            }
            txn.Commit();
        }

        return (inserted, deleted);
    }

    // ========== 查询 ==========

    /// <summary>获取符合条件的条目总数</summary>
    public int GetCount(string shareName, DateTime? from, DateTime? to, string? search)
    {
        return (int)GetStats(shareName, from, to, search).Count;
    }

    /// <summary>获取符合条件的条目总大小</summary>
    public long GetTotalSize(string shareName, DateTime? from, DateTime? to, string? search)
    {
        return GetStats(shareName, from, to, search).TotalSize;
    }

    /// <summary>
    /// 一次查询同时拿到条数与总大小。
    /// 原实现分两次查询, 同样的 WHERE 条件各扫一遍, 刷新时白花一倍开销。
    /// </summary>
    public (long Count, long TotalSize) GetStats(string shareName, DateTime? from, DateTime? to,
        string? search)
    {
        var (sql, parameters) = BuildFilter(
            "SELECT COUNT(*), COALESCE(SUM(file_size), 0) FROM recycle_items WHERE share_name = @share",
            shareName, from, to, search);
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var p in parameters) cmd.Parameters.AddWithValue(p.name, p.value);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return (0, 0);
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    /// <summary>获取单行数据(供 VirtualMode CellValueNeeded 使用)</summary>
    public RecycleItem? GetRow(string shareName, int rowIndex, DateTime? from, DateTime? to,
        string? search, string orderBy = "delete_time DESC")
    {
        var (baseSql, parameters) = BuildFilter(
            @"SELECT recycle_path, original_name, original_rel, delete_time, file_size, share_name
              FROM recycle_items WHERE share_name = @share",
            shareName, from, to, search);

        var sql = $"{baseSql} ORDER BY {orderBy} LIMIT 1 OFFSET @offset";
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var p in parameters) cmd.Parameters.AddWithValue(p.name, p.value);
        cmd.Parameters.AddWithValue("@offset", rowIndex);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;

        return new RecycleItem
        {
            RecyclePath = reader.GetString(0),
            OriginalName = reader.GetString(1),
            OriginalRelativePath = reader.GetString(2),
            DeleteTime = reader.GetString(3),
            FileSize = reader.GetInt64(4),
            ShareName = reader.GetString(5)
        };
    }

    /// <summary>获取所有符合条件的 recycle_path(用于全部恢复/清空等批量操作)</summary>
    public List<string> GetAllPaths(string shareName, DateTime? from, DateTime? to, string? search)
    {
        var (sql, parameters) = BuildFilter(
            "SELECT recycle_path FROM recycle_items WHERE share_name = @share",
            shareName, from, to, search);
        sql += " ORDER BY delete_time DESC";

        var result = new List<string>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var p in parameters) cmd.Parameters.AddWithValue(p.name, p.value);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            result.Add(reader.GetString(0));
        return result;
    }

    // ========== 增删 ==========

    /// <summary>从索引中删除单条记录</summary>
    public void DeletePath(string recyclePath)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "DELETE FROM recycle_items WHERE recycle_path = @p";
        cmd.Parameters.AddWithValue("@p", recyclePath);
        cmd.ExecuteNonQuery();
    }

    /// <summary>删除指定共享的所有索引记录</summary>
    public void ClearShare(string shareName)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "DELETE FROM recycle_items WHERE share_name = @share";
        cmd.Parameters.AddWithValue("@share", shareName);
        cmd.ExecuteNonQuery();
    }

    /// <summary>清空整个索引(全部重建)</summary>
    public void ClearAll()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "DELETE FROM recycle_items";
        cmd.ExecuteNonQuery();
    }

    // ========== 工具 ==========

    /// <summary>构建带过滤条件的 SQL 片段</summary>
    private static (string sql, List<(string name, object value)> parameters) BuildFilter(
        string baseSql, string shareName, DateTime? from, DateTime? to, string? search)
    {
        var parameters = new List<(string, object)>();
        parameters.Add(("@share", shareName));

        var sql = baseSql;

        if (from.HasValue)
        {
            sql += " AND delete_date >= @from";
            parameters.Add(("@from", from.Value.ToString("yyyy-MM-dd")));
        }
        if (to.HasValue)
        {
            sql += " AND delete_date <= @to";
            parameters.Add(("@to", to.Value.ToString("yyyy-MM-dd")));
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            sql += " AND original_name LIKE @search";
            parameters.Add(("@search", $"%{search}%"));
        }

        return (sql, parameters);
    }

    public void Dispose()
    {
        _conn?.Close();
        _conn?.Dispose();
    }
}
