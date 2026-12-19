using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace IPFSMediaLibrary;

/// <summary>快照包中的单个文件记录</summary>
public sealed class BackupFileEntry
{
    /// <summary>相对程序目录的路径，zip 条目使用 / 分隔</summary>
    public string Path { get; set; } = string.Empty;

    public long Size { get; set; }

    public string Sha256 { get; set; } = string.Empty;
}

/// <summary>快照包中的 backup-manifest.json 结构</summary>
public sealed class BackupManifest
{
    public int FormatVersion { get; set; } = RestorePlan.SupportedFormatVersion;

    public DateTimeOffset CreatedAt { get; set; }

    public string AppVersion { get; set; } = string.Empty;

    /// <summary>是否包含日志文件</summary>
    public bool IncludeLogs { get; set; }

    /// <summary>备份原因：启动 / 手动 / 操作名</summary>
    public string Reason { get; set; } = string.Empty;

    public List<BackupFileEntry> Files { get; set; } = [];
}

/// <summary>
/// 恢复计划：校验快照包并解压到临时目录，重启后由 <see cref="ApplyPendingRestore"/> 在打开数据库前覆盖 Data。
/// </summary>
public sealed class RestorePlan
{
    /// <summary>当前支持的快照格式版本</summary>
    public const int SupportedFormatVersion = 1;

    /// <summary>恢复标记文件名：位于程序目录 Data 下</summary>
    public const string PendingFileName = "restore-pending.json";

    static readonly JsonSerializerOptions jsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    RestorePlan(string zipPath, bool includeLogs, IReadOnlyList<BackupFileEntry> files)
    {
        ZipPath = zipPath;
        IncludeLogs = includeLogs;
        Files = files;
    }

    /// <summary>快照包完整路径</summary>
    public string ZipPath { get; }

    /// <summary>包内是否包含日志</summary>
    public bool IncludeLogs { get; }

    /// <summary>清单中的文件列表</summary>
    public IReadOnlyList<BackupFileEntry> Files { get; }

    /// <summary>校验快照包：manifest 存在、版本受支持、文件齐全且 SHA256 一致</summary>
    /// <returns>校验通过返回计划，否则返回 null 并输出错误信息</returns>
    public static RestorePlan? Validate(string zipPath, out string? error)
    {
        error = null;
        try
        {
            if (!File.Exists(zipPath))
            {
                error = "备份文件不存在。";
                return null;
            }

            using var archive = ZipFile.OpenRead(zipPath);
            var manifestEntry = archive.GetEntry(BackupService.ManifestFileName);
            if (manifestEntry == null)
            {
                error = "备份包缺少 backup-manifest.json，可能不是本程序生成的备份。";
                return null;
            }

            BackupManifest? manifest;
            using (var stream = manifestEntry.Open())
                manifest = JsonSerializer.Deserialize<BackupManifest>(stream);
            if (manifest == null)
            {
                error = "备份清单内容无效。";
                return null;
            }
            if (manifest.FormatVersion != SupportedFormatVersion)
            {
                error = $"备份格式版本 {manifest.FormatVersion} 不受支持（当前支持 {SupportedFormatVersion}）。";
                return null;
            }
            if (manifest.Files.Count == 0)
            {
                error = "备份包中没有数据文件。";
                return null;
            }

            foreach (var file in manifest.Files)
            {
                if (string.IsNullOrWhiteSpace(file.Path))
                {
                    error = "备份清单包含无效条目。";
                    return null;
                }

                var entry = archive.GetEntry(file.Path);
                if (entry == null)
                {
                    error = $"备份包缺少文件：{file.Path}";
                    return null;
                }
                if (entry.Length != file.Size)
                {
                    error = $"备份文件大小不一致：{file.Path}";
                    return null;
                }

                using var stream = entry.Open();
                using var sha = SHA256.Create();
                var actual = Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
                if (!string.Equals(actual, file.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    error = $"备份文件校验失败（SHA256 不匹配）：{file.Path}";
                    return null;
                }
            }

            return new RestorePlan(zipPath, manifest.IncludeLogs, manifest.Files);
        }
        catch (Exception e)
        {
            AppLog.Error(e, "校验备份包失败");
            error = $"校验备份包失败：{e.Message}";
            return null;
        }
    }

    /// <summary>解压全部条目到指定临时目录（先清空，拒绝越界条目）</summary>
    public void ExtractTo(string directory)
    {
        var root = Path.GetFullPath(directory);
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        Directory.CreateDirectory(root);

        using var archive = ZipFile.OpenRead(ZipPath);
        foreach (var entry in archive.Entries)
        {
            //目录条目没有文件名，跳过
            if (string.IsNullOrEmpty(entry.Name)) continue;

            var normalized = entry.FullName.Replace('\\', '/');
            if (normalized.Split('/').Any(part => part == "..")) continue;

            var destination = Path.GetFullPath(
                Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar)));
            if (!destination.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                continue;

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            entry.ExtractToFile(destination, overwrite: true);
        }
    }

    /// <summary>恢复标记文件路径：固定为程序目录 Data\restore-pending.json</summary>
    public static string GetPendingPath(string programRoot) =>
        Path.Combine(programRoot, "Data", PendingFileName);

    /// <summary>写入待恢复标记，供下次启动时应用</summary>
    public static void WritePendingRestore(string programRoot, string tmpFolder, string sourceZip)
    {
        var path = GetPendingPath(programRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var pending = new PendingRestore
        {
            TmpFolder = Path.GetFullPath(tmpFolder),
            SourceZip = sourceZip,
            CreatedAt = DateTimeOffset.Now
        };
        File.WriteAllText(path, JsonSerializer.Serialize(pending, jsonOptions));
    }

    /// <summary>
    /// 启动早期应用待恢复备份：把临时目录中的文件按相对路径覆盖回程序目录，
    /// 完成后删除标记与临时目录。失败只记日志，不阻塞启动。
    /// </summary>
    public static void ApplyPendingRestore(string programRoot)
    {
        var pendingPath = GetPendingPath(programRoot);
        if (!File.Exists(pendingPath)) return;

        try
        {
            var pending = JsonSerializer.Deserialize<PendingRestore>(File.ReadAllText(pendingPath));
            if (pending == null ||
                string.IsNullOrWhiteSpace(pending.TmpFolder) ||
                !Directory.Exists(pending.TmpFolder))
            {
                AppLog.Notify("待恢复备份的临时目录不存在，已取消本次恢复。");
                TryDeleteFile(pendingPath);
                return;
            }

            var root = Path.GetFullPath(programRoot);
            foreach (var file in Directory.EnumerateFiles(pending.TmpFolder, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(pending.TmpFolder, file);
                //清单只用于校验，不属于需要还原的数据文件
                if (string.Equals(relative, BackupService.ManifestFileName, StringComparison.OrdinalIgnoreCase))
                    continue;

                var destination = Path.GetFullPath(Path.Combine(root, relative));
                if (!destination.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    continue;

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }

            AppLog.Notify($"已从备份[{Path.GetFileName(pending.SourceZip ?? string.Empty)}]恢复数据。");
            TryDeleteDirectory(pending.TmpFolder);
            TryDeleteFile(pendingPath);
        }
        catch (Exception e)
        {
            AppLog.Error(e, "应用待恢复备份失败");
        }
    }

    static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception e)
        {
            AppLog.Error(e, "删除恢复标记失败");
        }
    }

    static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception e)
        {
            AppLog.Error(e, "删除恢复临时目录失败");
        }
    }

    /// <summary>恢复标记的数据结构</summary>
    sealed class PendingRestore
    {
        public string? TmpFolder { get; set; }

        public string? SourceZip { get; set; }

        public DateTimeOffset CreatedAt { get; set; }
    }
}
