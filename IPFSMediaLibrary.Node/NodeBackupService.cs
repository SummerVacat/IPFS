using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace IPFSMediaLibrary.Node;

/// <summary>密钥备份状态：数量、备份时间与来源仓库</summary>
public sealed record KeyBackupStatus(int Count, DateTimeOffset CreatedAt, string RepositoryPath);

/// <summary>密钥包中的密钥记录：keystore 文件名与对应的密钥名、IPNS ID</summary>
public sealed class KeyBackupEntry
{
    /// <summary>对应 keystore 中的文件名（key_ 开头）</summary>
    public string File { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Id { get; set; } = string.Empty;
}

/// <summary>密钥包中的 backup-manifest.json 结构</summary>
public sealed class KeyBackupManifest
{
    public int FormatVersion { get; set; } = 1;

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>备份时来源仓库的绝对路径</summary>
    public string RepositoryPath { get; set; } = string.Empty;

    public int Count { get; set; }

    /// <summary>备份的密钥文件名</summary>
    public List<string> Files { get; set; } = [];

    /// <summary>每个备份文件的密钥名与 IPNS ID；名称由文件名反解或节点 API 提供</summary>
    public List<KeyBackupEntry> Keys { get; set; } = [];
}

/// <summary>
/// 节点配置与 IPNS 密钥的独立备份：把 Node\node.json 与仓库 keystore 中的密钥复制到
/// &lt;备份位置&gt;\Keys；导入时要求节点已停止，可按 node.json 一并恢复仓库路径。
/// self 是节点身份、存放在仓库 config 中，不进入 keystore，因此天然不参与备份。
/// </summary>
public sealed class NodeBackupService
{
    public const string ManifestFileName = "backup-manifest.json";
    public const string NodeSettingsFileName = "node.json";

    static readonly JsonSerializerOptions jsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    readonly IPFSNodeService node;
    readonly Func<string> backupFolderProvider;
    readonly SemaphoreSlim gate = new(1, 1);

    public NodeBackupService(IPFSNodeService node, Func<string> backupFolderProvider)
    {
        this.node = node;
        this.backupFolderProvider = backupFolderProvider;
    }

    /// <summary>密钥备份目录：&lt;备份位置&gt;\Keys</summary>
    public string KeysBackupFolder
    {
        get
        {
            var folder = backupFolderProvider();
            if (string.IsNullOrWhiteSpace(folder))
                folder = Path.GetFullPath(AppConfig.DefaultBackupFolderName, AppContext.BaseDirectory);
            return Path.Combine(folder, "Keys");
        }
    }

    /// <summary>是否已存在密钥备份</summary>
    public bool HasBackup => File.Exists(Path.Combine(KeysBackupFolder, ManifestFileName));

    /// <summary>读取密钥备份状态；尚未备份或清单损坏时返回 null</summary>
    public KeyBackupStatus? GetStatus()
    {
        try
        {
            var path = Path.Combine(KeysBackupFolder, ManifestFileName);
            if (!File.Exists(path)) return null;
            var manifest = JsonSerializer.Deserialize<KeyBackupManifest>(File.ReadAllText(path));
            return manifest == null
                ? null
                : new KeyBackupStatus(manifest.Count, manifest.CreatedAt, manifest.RepositoryPath);
        }
        catch (Exception e)
        {
            AppLog.Error(e, "读取密钥备份状态失败");
            return null;
        }
    }

    /// <summary>启动时若尚无密钥备份，则全量备份一次；失败只记日志</summary>
    public async Task EnsureInitialBackupAsync(CancellationToken token = default)
    {
        try
        {
            if (HasBackup) return;
            //仓库还没准备好时不创建空备份，等首次新建密钥或手动触发
            if (!Directory.Exists(Path.Combine(node.ResolveRepositoryPath(), "keystore"))) return;
            await BackupAllAsync(token);
        }
        catch (Exception e)
        {
            AppLog.Error(e, "首次备份 IPNS 密钥失败");
        }
    }

    /// <summary>备份当前仓库全部密钥与 node.json；成功返回 null</summary>
    public async Task<string?> BackupAllAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            return await BackupAllCoreAsync(token);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>新建密钥后的增量备份：密钥数量很少，直接全量覆盖保证一致</summary>
    public Task<string?> BackupKeyAsync(string keyName, CancellationToken token = default)
        => BackupAllAsync(token);

    /// <summary>导入一个或多个密钥文件；源中含 node.json 时先恢复仓库路径</summary>
    public Task<string?> ImportFilesAsync(IReadOnlyList<string> files, CancellationToken token = default)
    {
        var nodeJson = files.FirstOrDefault(file =>
            string.Equals(Path.GetFileName(file), NodeSettingsFileName, StringComparison.OrdinalIgnoreCase));
        var keys = files.Where(IsKeyFile).ToList();
        return ImportCoreAsync(nodeJson, keys, token);
    }

    /// <summary>从密钥备份目录导入：读取其中的 node.json 与全部密钥文件</summary>
    public Task<string?> ImportDirectoryAsync(string directory, CancellationToken token = default)
    {
        if (!Directory.Exists(directory))
            return Task.FromResult<string?>("密钥备份目录不存在。");

        var nodeJson = Path.Combine(directory, NodeSettingsFileName);
        var keys = Directory.EnumerateFiles(directory).Where(IsKeyFile).ToList();
        return ImportCoreAsync(File.Exists(nodeJson) ? nodeJson : null, keys, token);
    }

    /// <summary>完整恢复：node.json + 全部密钥（等价于从备份目录导入）</summary>
    public Task<string?> RestoreAsync(string backupDirectory, CancellationToken token = default)
        => ImportDirectoryAsync(backupDirectory, token);

    async Task<string?> BackupAllCoreAsync(CancellationToken token)
    {
        try
        {
            var repository = node.ResolveRepositoryPath();
            if (!Directory.Exists(repository))
                return $"仓库不存在，无法备份密钥：{repository}";

            var keystore = Path.Combine(repository, "keystore");
            if (!Directory.Exists(keystore))
                return "仓库中没有 keystore 目录，未发现可备份的 IPNS 密钥。";

            var keyFiles = Directory.EnumerateFiles(keystore, "key_*").ToList();
            var folder = KeysBackupFolder;
            Directory.CreateDirectory(folder);

            foreach (var file in keyFiles)
            {
                token.ThrowIfCancellationRequested();
                CopyOverwrite(file, Path.Combine(folder, Path.GetFileName(file)));
            }

            //每次备份都同步覆盖 node.json，保证仓库路径与密钥来自同一状态
            var nodeJson = IPFSNodeService.SettingsFilePath;
            if (File.Exists(nodeJson))
                CopyOverwrite(nodeJson, Path.Combine(folder, NodeSettingsFileName));

            var manifest = new KeyBackupManifest
            {
                CreatedAt = DateTimeOffset.Now,
                RepositoryPath = repository,
                Count = keyFiles.Count,
                Files = keyFiles.Select(Path.GetFileName).Where(name => name != null).Select(name => name!).ToList()
            };

            //以文件为主生成记录：节点未就绪时也能从文件名反解密钥名
            var entries = new Dictionary<string, KeyBackupEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in keyFiles)
            {
                var fileName = Path.GetFileName(file);
                var entry = new KeyBackupEntry { File = fileName };
                if (TryDecodeKeyFileName(fileName, out var decoded)) entry.Name = decoded;
                entries[fileName] = entry;
            }

            //节点就绪时用 API 的名称与 IPNS ID 覆盖反解结果，保证名称准确
            if (node.IsReady)
            {
                var (keys, _) = await node.ListKeysAsync(token);
                if (keys != null)
                {
                    foreach (var key in keys)
                    {
                        if (string.Equals(key.Name, "self", StringComparison.OrdinalIgnoreCase)) continue;
                        if (!entries.TryGetValue(EncodeKeyFileName(key.Name), out var entry)) continue;
                        entry.Name = key.Name;
                        entry.Id = key.Id;
                    }
                }
            }

            manifest.Keys = entries.Values
                .OrderBy(entry => string.IsNullOrEmpty(entry.Name) ? 1 : 0)
                .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(entry => entry.File, StringComparer.OrdinalIgnoreCase)
                .ToList();

            File.WriteAllText(Path.Combine(folder, ManifestFileName), JsonSerializer.Serialize(manifest, jsonOptions));
            AppLog.Notify($"已备份 {keyFiles.Count} 个 IPNS 密钥到 {folder}。");
            return null;
        }
        catch (Exception e)
        {
            AppLog.Error(e, "备份 IPNS 密钥失败");
            return $"备份密钥失败：{e.Message}";
        }
    }

    async Task<string?> ImportCoreAsync(string? nodeJsonPath, List<string> keyFiles, CancellationToken token)
    {
        if (node.State is IpfsNodeState.RunningManaged or IpfsNodeState.Starting or IpfsNodeState.Stopping)
            return "请先停止节点再导入密钥。";
        if (keyFiles.Count == 0)
            return "没有找到可导入的密钥文件。";

        await gate.WaitAsync(token);
        try
        {
            var repository = node.ResolveRepositoryPath();

            if (nodeJsonPath != null)
            {
                var imported = NodeSettings.Load(nodeJsonPath, out _);
                string resolved;
                try
                {
                    resolved = Path.GetFullPath(imported.RepositoryPath, IPFSNodeService.NodeDirectory);
                }
                catch (Exception e)
                {
                    return $"密钥包中的仓库路径无效：{e.Message}";
                }

                if (!Directory.Exists(resolved) || !File.Exists(Path.Combine(resolved, "config")))
                    return $"密钥包指定的仓库不存在或不是有效仓库：{resolved}。请先创建或选择该仓库后再导入。";

                if (!string.Equals(resolved, repository, StringComparison.OrdinalIgnoreCase))
                {
                    var settings = node.Settings.Clone();
                    settings.RepositoryPath = resolved;
                    var saveError = node.SaveSettings(settings);
                    if (saveError != null) return saveError;
                }
                repository = resolved;
            }

            var keystore = Path.Combine(repository, "keystore");
            Directory.CreateDirectory(keystore);
            foreach (var file in keyFiles)
            {
                token.ThrowIfCancellationRequested();
                var name = Path.GetFileName(file);
                if (!name.StartsWith("key_", StringComparison.Ordinal))
                    name = "key_" + name;
                CopyOverwrite(file, Path.Combine(keystore, name));
            }

            AppLog.Notify($"已导入 {keyFiles.Count} 个 IPNS 密钥到仓库 {repository}。");
            //导入后同步刷新 Keys 备份，保持备份与当前仓库一致
            await BackupAllCoreAsync(token);
            return null;
        }
        catch (Exception e)
        {
            AppLog.Error(e, "导入 IPNS 密钥失败");
            return $"导入密钥失败：{e.Message}";
        }
        finally
        {
            gate.Release();
        }
    }

    static bool IsKeyFile(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith("key_", StringComparison.Ordinal) ||
               name.EndsWith(".key", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>覆盖复制文件：目标存在时先去掉只读属性，kubo 密钥带只读，直接覆盖会被拒绝</summary>
    static void CopyOverwrite(string source, string destination)
    {
        if (File.Exists(destination))
        {
            var attributes = File.GetAttributes(destination);
            if (attributes.HasFlag(FileAttributes.ReadOnly))
                File.SetAttributes(destination, attributes & ~FileAttributes.ReadOnly);
        }
        File.Copy(source, destination, overwrite: true);
    }

    /// <summary>kubo keystore 文件名：key_ + UTF-8 密钥名的小写 base32（a-z2-7、无填充）</summary>
    static string EncodeKeyFileName(string keyName)
        => "key_" + ToBase32(Encoding.UTF8.GetBytes(keyName));

    /// <summary>反解 keystore 文件名；不是 kubo 标准命名或内容不可读时返回 false</summary>
    static bool TryDecodeKeyFileName(string fileName, out string keyName)
    {
        keyName = string.Empty;
        if (!fileName.StartsWith("key_", StringComparison.Ordinal)) return false;
        var encoded = fileName["key_".Length..].ToLowerInvariant();
        if (encoded.Length == 0) return false;
        //标准命名只含 a-z2-7；带 . 等字符的是手工导入文件，不做猜测
        foreach (var c in encoded)
        {
            if (!((c >= 'a' && c <= 'z') || (c >= '2' && c <= '7'))) return false;
        }

        try
        {
            var name = new UTF8Encoding(false, true).GetString(FromBase32(encoded));
            if (name.Length == 0 || name.Any(char.IsControl)) return false;
            keyName = name;
            return true;
        }
        catch (Exception)
        {
            //非法 base32 或非 UTF-8 内容：保留文件记录，不推断名称
            return false;
        }
    }

    const string Base32Alphabet = "abcdefghijklmnopqrstuvwxyz234567";

    static string ToBase32(byte[] data)
    {
        var builder = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                builder.Append(Base32Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }
        if (bits > 0) builder.Append(Base32Alphabet[(buffer << (5 - bits)) & 31]);
        return builder.ToString();
    }

    static byte[] FromBase32(string text)
    {
        var bytes = new List<byte>(text.Length * 5 / 8 + 1);
        int buffer = 0, bits = 0;
        foreach (var c in text)
        {
            var value = Base32Alphabet.IndexOf(c);
            if (value < 0) throw new FormatException("非法的 base32 字符。");
            buffer = (buffer << 5) | value;
            bits += 5;
            if (bits >= 8)
            {
                bytes.Add((byte)((buffer >> (bits - 8)) & 0xFF));
                bits -= 8;
            }
        }
        return bytes.ToArray();
    }
}
