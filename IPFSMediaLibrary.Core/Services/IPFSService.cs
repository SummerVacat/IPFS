using SQLite;
using System.Collections.Concurrent;
using System.Text.Json;

namespace IPFSMediaLibrary;

public partial class IPFSService : IDisposable
{
    public SQLiteKit SQLKit;
    public ConcurrentDictionary<string, Album> AlbumDict { get; } = [];

    /// <summary>该实例对应的本地库（数据库、发布密钥与暂存目录都由它决定）</summary>
    public LocalLibrary Library { get; }

    /// <summary>数据库写入与发布快照复制互斥，避免上传写库时复制出不一致的快照</summary>
    readonly SemaphoreSlim dbGate = new(1, 1);

    /// <summary>发布请求转发给 LibraryService 的统一发布队列</summary>
    readonly Action<IPFSService>? publishRequester;

    /// <summary>专辑元数据与标签数据服务</summary>
    readonly AlbumMetadataService metadata;

    public IPFSService(LocalLibrary library, Action<IPFSService>? publishRequester = null,
        AlbumMetadataService? metadata = null)
    {
        Library = library;
        this.publishRequester = publishRequester;
        this.metadata = metadata ?? new AlbumMetadataService();
        //数据库固定名放在库目录下：改名不会搬动文件，迁移失败时临时指向老路径
        SQLKit = new SQLiteKit(Path.GetFileName(library.DatabaseFilePath), Path.GetDirectoryName(library.DatabaseFilePath)!);
    }

    public async Task InitializeAsync(IProgress<string> progress)
    {
        //创建或补齐专辑、标签与关联表
        await metadata.InitializeAsync(SQLKit);
        //从数据库专辑列表
        await UpdateAlbumAsync(progress);
        //从IPFS网络加载文件信息
        //await GetAlbumInfoAsync(progress);
    }
    /// <summary>
    /// 加载专辑列表从数据库
    /// </summary>
    /// <returns></returns>
    public async Task UpdateAlbumAsync(IProgress<string> progress)
    {
        try
        {
            AlbumDict.Clear();
            List<Album>? sourceList = await SQLKit.SQLCx.Table<Album>().ToListAsync();
            if (sourceList == null) return;
            var tagsMap = await metadata.GetAllAlbumTagsAsync(SQLKit);
            foreach (Album album in sourceList)
            {
                if (tagsMap.TryGetValue(album.Id, out var tags))
                    album.Tags = tags;
                AlbumDict.AddOrUpdate(album.Name, album, (key, oldValue) => album);
            }
            progress?.Report("数据库加载完成。");
        }
        catch (Exception e)
        {
            AppLog.Error(e, "更新专辑列表失败");
            progress?.Report($"{e.Message}，数据库加载失败。");
        }
    }
    /// <summary>
    /// 从IPFS网络加载全部专辑文件信息，初始化时使用
    /// </summary>
    /// <returns></returns>
    public async Task GetAlbumInfoAsync(IProgress<string> progress)
    {
        try
        {
            foreach (var album in AlbumDict.Values)
                await album.GetFolderInfoAsync();
            progress?.Report("IPFS文件信息加载完成。");
        }
        catch (Exception e)
        {
            AppLog.Error(e, "加载专辑文件信息失败");
            progress?.Report($"{e.Message}，IPFS文件信息加载失败。");
        }
    }

    public async Task GetAlbumInfoAsync(string albumName)
    {
        if (AlbumDict.TryGetValue(albumName, out var album))
        {
            await album.GetFolderInfoAsync();
            await album.LoadInfoAsync();
        }
        else
            throw new Exception($"未找到该专辑{albumName}信息。");
    }
    /// <summary>
    /// 上传一个文件夹到IPFS网络并更新数据库；写库成功后只把发布请求加入后台队列，不等待发布完成
    /// </summary>
    /// <param name="path">专辑路径，最后不得有'\'</param>
    /// <param name="progress"></param>
    /// <returns></returns>
    public async Task UploadAsync(string path, IProgress<string> progress, CancellationToken token = default)
    {
        string albumName = Path.GetFileName(path);
        //上传文件夹到IPFS网络（失败时抛异常，由调用方处理）
        var result = await IPFSHttpAPI.UploadFolderAsync(path, progress: progress, token: token);
        progress?.Report($"上传[{albumName}]成功");
        Album album = new(albumName, result);
        //本地根目录的 Content.txt/md 作为简介首次导入，已有手工简介时由 DataUpdateAsync 保留
        var contentText = ReadLocalContentDescription(path);
        if (!string.IsNullOrWhiteSpace(contentText))
            album.Description = AlbumMetadataService.NormalizeDescription(contentText);
        await dbGate.WaitAsync(token);
        try
        {
            await album.DataUpdateAsync(SQLKit);//根据结果更新数据库
            album.Tags = await metadata.GetAlbumTagsAsync(SQLKit, album.Id);
        }
        finally
        {
            dbGate.Release();
        }
        AlbumDict.AddOrUpdate(album.Name, album, (key, oldValue) => album);
        RequestPublish();//只入队发布，不等待发布完成
        progress?.Report($"上传[{albumName}]完成，数据库已加入后台发布队列。");
    }
    /// <summary>
    /// 删除一个专辑：解除 IPFS 固定、删除数据库记录，随后在后台重新发布数据库。
    /// 固定释放过程中出现真实错误（节点未启动、网络异常）时中止删除，数据库记录保留。
    /// </summary>
    /// <param name="albumName">名称</param>
    /// <param name="progress">进度与结果提示</param>
    /// <returns>删除成功返回 true</returns>
    public async Task<bool> RemoveAsync(string albumName, IProgress<string> progress)
    {
        if (!AlbumDict.TryGetValue(albumName, out var album))
        {
            progress?.Report($"删除{albumName}失败：专辑不存在。");
            return false;
        }

        try
        {
            await UnpinAlbumAsync(album, progress);
            await dbGate.WaitAsync();
            try
            {
                await metadata.DeleteAlbumWithTagsAsync(SQLKit, album);
                AlbumDict.TryRemove(albumName, out _);
            }
            finally
            {
                dbGate.Release();
            }
        }
        catch (Exception e)
        {
            AppLog.Error(e, "删除专辑失败");
            progress?.Report($"删除{albumName}失败：{e.Message}");
            return false;
        }

        //数据库已变更：发布耗时较长，交给后台队列，避免卡住界面
        RequestPublish();
        progress?.Report($"已删除{albumName}，数据库将在后台发布到 IPNS。");
        return true;
    }

    /// <summary>
    /// 解除专辑文件夹及其中所有文件的固定；文件夹优先释放，递归固定会一并覆盖其下内容
    /// </summary>
    async Task UnpinAlbumAsync(Album album, IProgress<string>? progress)
    {
        progress?.Report($"正在解除[{album.Name}]的固定…");
        await IPFSHttpAPI.TryUnpinAsync(album.Hash);
        foreach (var file in album.Files)
            await IPFSHttpAPI.TryUnpinAsync(file.Cid);
    }

    /// <summary>读取专辑根目录的 Content.txt/Content.md 文本，不存在或读取失败返回 null</summary>
    static string? ReadLocalContentDescription(string folderPath)
    {
        try
        {
            if (!Directory.Exists(folderPath)) return null;
            var file = Directory.EnumerateFiles(folderPath)
                .FirstOrDefault(path =>
                {
                    var extension = Path.GetExtension(path);
                    if (!extension.Equals(".txt", StringComparison.OrdinalIgnoreCase) &&
                        !extension.Equals(".md", StringComparison.OrdinalIgnoreCase))
                        return false;
                    return string.Equals(Path.GetFileNameWithoutExtension(path), "Content",
                        StringComparison.OrdinalIgnoreCase);
                });
            return file == null ? null : File.ReadAllText(file);
        }
        catch (Exception e)
        {
            AppLog.Error(e, $"读取专辑简介文件失败：{folderPath}");
            return null;
        }
    }
}

#region 数据结构
public class Album : FolderData, ISQLData
{
    [PrimaryKey, AutoIncrement]
    public int Id { get; set; }
    [Unique]
    public override string Name { get; set; } = "NoName";
    public string Date { get; set; } = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

    /// <summary>分类，空字符串表示未分类</summary>
    public string Category { get; set; } = "";

    /// <summary>年份，null 表示未填写</summary>
    public int? Year { get; set; }

    /// <summary>简介，可由 Content.txt 导入，也可在应用内编辑</summary>
    public string Description { get; set; } = "";

    /// <summary>标签名称列表，运行时从 AlbumTag/Tag 加载，不直接存 Album 表</summary>
    [Ignore]
    public List<string> Tags { get; set; } = [];

    [Ignore]
    public override List<FileData> Files { get => base.Files; set => base.Files = value; }
    public string? FilesJson//Files的Json序列化字符串，用于数据库存储
    {
        get => Files?.Count > 0 ? JsonSerializer.Serialize(Files) : "";
        set//给FilesJson赋值相当于给Files赋值
        {
            if (string.IsNullOrEmpty(value)) Files = [];
            else
            {
                try
                {
                    Files = JsonSerializer.Deserialize<List<FileData>>(value) ?? [];
                }
                catch (JsonException e)
                {
                    // 记录日志或使用默认值
                    AppLog.Error(e, "解析专辑文件列表失败");
                    Files = [];
                }
            }
        }
    }

    public Album(string name, FolderData folderData)
    {
        Name = name;
        Hash = folderData.Hash;
        Files = folderData.Files;
    }

    public Album()
    {

    }

    public async Task GetFolderInfoAsync()
    {
        var result = await IPFSHttpAPI.GetFolderAsync(Hash);
        if (result != null) Files = result.Files;
    }
    /// <summary>
    /// 简介为空时从专辑内的 Content.* 文件回退读取一次，兼容未导入简介的旧专辑
    /// </summary>
    public async Task LoadInfoAsync()
    {
        if (!string.IsNullOrWhiteSpace(Description)) return;
        var content = Files.Find((arg) => string.Equals(Path.GetFileNameWithoutExtension(arg.Name), "Content", StringComparison.OrdinalIgnoreCase));
        if (content == null || string.IsNullOrEmpty(content.Cid)) return;
        using var contentStream = await IPFSHttpAPI.DownloadAsync(IPFSHttpAPI.BuildCommand("cat", content.Cid));
        using StreamReader reader = new(contentStream);
        Description = AlbumMetadataService.NormalizeDescription(reader.ReadToEnd());
    }
    /// <summary>
    /// 更新或插入专辑数据；同名重传保留已有分类、年份、手工简介和标签
    /// </summary>
    public async Task DataUpdateAsync(SQLiteKit sqlite)
    {
        //数据插入（先读取是否存在，使用专辑名称查找）
        var data = await sqlite.SQLCx.FindAsync<Album>((arg) => arg.Name == Name);
        if (data == null)
        {
            await sqlite.SQLCx.InsertAsync(this);
            if (Id == 0)
            {
                var saved = await sqlite.SQLCx.FindAsync<Album>((arg) => arg.Name == Name);
                if (saved != null) Id = saved.Id;
            }
        }
        else
        {
            //新旧根 CID 相同说明内容未变化：此时新根就是旧根，解除固定会连同刚固定的同一根一起删掉
            if (data.Hash != Hash)
                await IPFSHttpAPI.TryUnpinAsync(data.Hash);//删除旧的IPFS网络数据
            data.Hash = Hash;
            data.FilesJson = FilesJson;
            //重传只补充空简介，不覆盖用户已编辑的分类、年份和简介
            if (string.IsNullOrWhiteSpace(data.Description) && !string.IsNullOrWhiteSpace(Description))
                data.Description = AlbumMetadataService.NormalizeDescription(Description);
            await sqlite.SQLCx.UpdateAsync(data);
            Id = data.Id;
            Category = data.Category;
            Year = data.Year;
            Description = data.Description;
        }
    }
    /// <summary>
    /// 用字符串显示类信息
    /// </summary>
    /// <returns></returns>
    public override string Show()
    {
        string info = $"专辑名称：{Name}{Environment.NewLine}{Hash}{Environment.NewLine}日期：{Date}" +
            $"{Environment.NewLine}简介：{Description} {Environment.NewLine}{Environment.NewLine}";
        foreach (var file in Files)
            info += $"{file.Show()}{Environment.NewLine}";
        return info;
    }
}
#endregion
