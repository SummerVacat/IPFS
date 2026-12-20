using SQLite;

namespace IPFSMediaLibrary;

/// <summary>专辑标签：名称与归一化名称（忽略大小写查重）</summary>
[Table("Tag")]
public class TagRecord
{
    [PrimaryKey, AutoIncrement]
    public int Id { get; set; }

    public string Name { get; set; } = "";

    [Unique]
    public string NormalizedName { get; set; } = "";
}

/// <summary>专辑与标签的多对多关联，AlbumId 对应 Album.Id，TagId 对应 Tag.Id</summary>
[Table("AlbumTag")]
public class AlbumTag
{
    [PrimaryKey, AutoIncrement]
    public int Id { get; set; }

    [Indexed(Name = "IX_AlbumTag_Album", Order = 1)]
    public int AlbumId { get; set; }

    [Indexed(Name = "IX_AlbumTag_Tag", Order = 1)]
    public int TagId { get; set; }
}

/// <summary>标签及使用次数，用于补全和标签管理</summary>
public sealed record TagUsage(int Id, string Name, int UsageCount);

/// <summary>
/// 专辑元数据与标签的领域数据服务：只负责 SQLite 持久化、标签规范化和事务一致性，
/// 不访问 IPFS 网络，也不直接触发发布。
/// </summary>
public sealed class AlbumMetadataService
{
    public const int MaxTagLength = 32;
    public const int MaxDescriptionLength = 32 * 1024;

    /// <summary>创建或补齐元数据表结构；Album 表由 sqlite-net 自动补充新增列</summary>
    public async Task InitializeAsync(SQLiteKit db)
    {
        await db.SQLCx.CreateTableAsync<Album>();
        await db.SQLCx.CreateTableAsync<TagRecord>();
        await db.SQLCx.CreateTableAsync<AlbumTag>();
        await db.SQLCx.ExecuteAsync(
            "CREATE UNIQUE INDEX IF NOT EXISTS UX_AlbumTag ON AlbumTag (AlbumId, TagId)");
    }

    /// <summary>标签归一化：去首尾空格并忽略大小写</summary>
    public static string NormalizeTagName(string name)
        => name.Trim().ToLowerInvariant();

    /// <summary>整理简介文本并限制最大长度</summary>
    public static string NormalizeDescription(string? text)
    {
        var value = (text ?? string.Empty).Trim();
        return value.Length <= MaxDescriptionLength ? value : value[..MaxDescriptionLength];
    }

    /// <summary>获取单个专辑的标签名称列表</summary>
    public async Task<List<string>> GetAlbumTagsAsync(SQLiteKit db, int albumId)
    {
        var rows = await db.SQLCx.QueryAsync<TagNameRow>(
            "SELECT t.Name AS Name FROM Tag t INNER JOIN AlbumTag at ON at.TagId = t.Id " +
            "WHERE at.AlbumId = ? ORDER BY t.Name", albumId);
        return rows.Select(row => row.Name).ToList();
    }

    /// <summary>批量获取全部专辑标签，键为 Album.Id；表不存在时返回空集合</summary>
    public async Task<Dictionary<int, List<string>>> GetAllAlbumTagsAsync(SQLiteKit db)
        => await GetAllAlbumTagsAsync(db.SQLCx);

    /// <summary>批量获取全部专辑标签，供只读订阅数据库复用</summary>
    public async Task<Dictionary<int, List<string>>> GetAllAlbumTagsAsync(SQLiteAsyncConnection connection)
    {
        var result = new Dictionary<int, List<string>>();
        try
        {
            var rows = await connection.QueryAsync<AlbumTagNameRow>(
                "SELECT at.AlbumId AS AlbumId, t.Name AS Name FROM AlbumTag at " +
                "INNER JOIN Tag t ON t.Id = at.TagId ORDER BY t.Name");
            foreach (var row in rows)
            {
                if (!result.TryGetValue(row.AlbumId, out var tags))
                {
                    tags = [];
                    result[row.AlbumId] = tags;
                }
                tags.Add(row.Name);
            }
        }
        catch (Exception e)
        {
            //旧数据库可能没有标签表，读取标签失败不影响专辑加载
            AppLog.Error(e, "读取专辑标签失败");
        }
        return result;
    }

    /// <summary>获取全部标签及使用次数</summary>
    public async Task<List<TagUsage>> GetTagUsagesAsync(SQLiteKit db)
    {
        var rows = await db.SQLCx.QueryAsync<TagUsageRow>(
            "SELECT t.Id AS Id, t.Name AS Name, COUNT(at.Id) AS UsageCount FROM Tag t " +
            "LEFT JOIN AlbumTag at ON at.TagId = t.Id GROUP BY t.Id, t.Name " +
            "ORDER BY UsageCount DESC, t.Name");
        return rows.Select(row => new TagUsage(row.Id, row.Name, row.UsageCount)).ToList();
    }

    /// <summary>获取所有非空分类</summary>
    public async Task<List<string>> GetCategoriesAsync(SQLiteKit db)
    {
        var rows = await db.SQLCx.QueryAsync<StringRow>(
            "SELECT DISTINCT Category AS Value FROM Album WHERE Category <> '' ORDER BY Category");
        return rows.Select(row => row.Value).ToList();
    }

    /// <summary>获取所有非空年份，按降序排列</summary>
    public async Task<List<int>> GetYearsAsync(SQLiteKit db)
    {
        var rows = await db.SQLCx.QueryAsync<IntRow>(
            "SELECT DISTINCT Year AS Value FROM Album WHERE Year IS NOT NULL ORDER BY Year DESC");
        return rows.Select(row => row.Value).ToList();
    }

    /// <summary>更新专辑分类、年份和简介</summary>
    public async Task UpdateAlbumMetadataAsync(SQLiteKit db, int albumId, string? category,
        int? year, string? description)
    {
        await db.SQLCx.ExecuteAsync(
            "UPDATE Album SET Category = ?, Year = ?, Description = ? WHERE Id = ?",
            (category ?? string.Empty).Trim(),
            (object?)year,
            NormalizeDescription(description),
            albumId);
    }

    /// <summary>完整替换专辑标签关联：空标签忽略，重复标签去重，新标签自动创建</summary>
    public async Task SetAlbumTagsAsync(SQLiteKit db, int albumId, IReadOnlyList<string>? tags)
    {
        var normalized = new List<(string Name, string Key)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in tags ?? [])
        {
            var name = (raw ?? string.Empty).Trim();
            if (name.Length == 0) continue;
            if (name.Length > MaxTagLength) name = name[..MaxTagLength];
            if (!seen.Add(name)) continue;
            normalized.Add((name, NormalizeTagName(name)));
        }

        await db.SQLCx.RunInTransactionAsync(tran =>
        {
            tran.Execute("DELETE FROM AlbumTag WHERE AlbumId = ?", albumId);
            foreach (var (name, key) in normalized)
            {
                var tag = tran.FindWithQuery<TagRecord>(
                    "SELECT * FROM Tag WHERE NormalizedName = ?", key);
                if (tag == null)
                {
                    tag = new TagRecord { Name = name, NormalizedName = key };
                    tran.Insert(tag);
                    if (tag.Id == 0)
                        tag = tran.FindWithQuery<TagRecord>(
                            "SELECT * FROM Tag WHERE NormalizedName = ?", key);
                }
                if (tag == null) continue;
                tran.Execute("INSERT OR IGNORE INTO AlbumTag (AlbumId, TagId) VALUES (?, ?)",
                    albumId, tag.Id);
            }
        });
    }

    /// <summary>删除专辑及其全部 AlbumTag 关联；Tag 表标签保留</summary>
    public async Task DeleteAlbumWithTagsAsync(SQLiteKit db, Album album)
    {
        await db.SQLCx.RunInTransactionAsync(tran =>
        {
            tran.Execute("DELETE FROM AlbumTag WHERE AlbumId = ?", album.Id);
            tran.Delete(album);
        });
    }

    /// <summary>重命名标签；返回错误文本，成功返回 null</summary>
    public async Task<string?> RenameTagAsync(SQLiteKit db, int tagId, string? newName)
    {
        var name = (newName ?? string.Empty).Trim();
        if (name.Length == 0) return "标签名称不能为空。";
        if (name.Length > MaxTagLength) return $"标签名称不能超过 {MaxTagLength} 个字符。";
        var key = NormalizeTagName(name);
        var duplicate = await db.SQLCx.FindWithQueryAsync<TagRecord>(
            "SELECT * FROM Tag WHERE NormalizedName = ? AND Id <> ?", key, tagId);
        if (duplicate != null) return $"标签「{duplicate.Name}」已存在。";
        await db.SQLCx.ExecuteAsync(
            "UPDATE Tag SET Name = ?, NormalizedName = ? WHERE Id = ?", name, key, tagId);
        return null;
    }

    /// <summary>删除标签及其全部专辑关联</summary>
    public async Task DeleteTagAsync(SQLiteKit db, int tagId)
    {
        await db.SQLCx.RunInTransactionAsync(tran =>
        {
            tran.Execute("DELETE FROM AlbumTag WHERE TagId = ?", tagId);
            tran.Execute("DELETE FROM Tag WHERE Id = ?", tagId);
        });
    }

    /// <summary>清理未被任何专辑使用的标签，返回删除数量</summary>
    public async Task<int> CleanupUnusedTagsAsync(SQLiteKit db)
        => await db.SQLCx.ExecuteAsync(
            "DELETE FROM Tag WHERE Id NOT IN (SELECT DISTINCT TagId FROM AlbumTag)");

    public sealed class TagNameRow
    {
        public string Name { get; set; } = "";
    }

    public sealed class AlbumTagNameRow
    {
        public int AlbumId { get; set; }
        public string Name { get; set; } = "";
    }

    public sealed class TagUsageRow
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int UsageCount { get; set; }
    }

    public sealed class StringRow
    {
        public string Value { get; set; } = "";
    }

    public sealed class IntRow
    {
        public int Value { get; set; }
    }
}
