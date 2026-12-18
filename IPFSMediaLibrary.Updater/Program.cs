using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace IPFSMediaLibrary.Updater;

/// <summary>Update\apply-plan.json 的镜像结构：由主程序写入，更新器只读</summary>
internal sealed class ApplyPlan
{
    public string Version { get; set; } = string.Empty;

    public string Package { get; set; } = string.Empty;

    public string Sha256 { get; set; } = string.Empty;

    public int AppPid { get; set; }

    public string Exe { get; set; } = "IPFSMediaLibrary.exe";

    public string Target { get; set; } = string.Empty;

    public string RootFolder { get; set; } = "IPFSMediaLibrary";

    /// <summary>installed：已安装更新器执行；temporary：包内临时副本执行</summary>
    public string UpdaterMode { get; set; } = "installed";

    public string UpdaterVersion { get; set; } = string.Empty;

    public string NodeVersion { get; set; } = string.Empty;
}

/// <summary>
/// 一次性更新器：等待主程序与节点退出 → 解压校验 → 备份 → 替换主程序/更新器/节点 → 启动新程序。
/// 任何异常都会从 previous-&lt;旧版本&gt; 还原并启动旧程序，不驻留、不监听。
/// </summary>
internal static class Program
{
    static readonly UTF8Encoding Utf8NoBom = new(false);

    static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    static string logPath = string.Empty;

    static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; }
        catch { /* 无控制台时忽略 */ }
        try { Console.Title = "IPFS 媒体库更新程序 - 更新中，请勿关闭窗口……"; }
        catch { /* 无控制台时忽略 */ }
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            Console.WriteLine("更新进行中，请勿中断……");
        };

        var planPath = args.Length > 0
            ? Path.GetFullPath(args[0])
            : Path.Combine(AppContext.BaseDirectory, "apply-plan.json");
        var updateRoot = Path.GetDirectoryName(planPath) ?? AppContext.BaseDirectory;
        logPath = Path.Combine(updateRoot, "update.log");

        Console.WriteLine("IPFS 媒体库更新程序");
        Console.WriteLine("更新中，请勿关闭窗口……");
        Console.WriteLine($"日志文件：{logPath}");
        Console.WriteLine();

        ApplyPlan? plan = null;
        string? previousDir = null;
        string? stagingDir = null;
        try
        {
            if (!File.Exists(planPath)) throw new FileNotFoundException("更新计划不存在。", planPath);
            plan = JsonSerializer.Deserialize<ApplyPlan>(File.ReadAllText(planPath), JsonOptions)
                   ?? throw new InvalidOperationException("更新计划为空。");
            if (string.IsNullOrWhiteSpace(plan.Target) || string.IsNullOrWhiteSpace(plan.Package))
                throw new InvalidOperationException("更新计划缺少目标目录或更新包路径。");

            Log($"开始更新到 {plan.Version}：{plan.Target}");
            WaitForAppExit(plan.AppPid);
            WaitForIpfsExit();

            VerifyPackage(plan.Package, plan.Sha256);
            stagingDir = Path.Combine(updateRoot, $"staging-{Sanitize(plan.Version)}");
            var packageRoot = ExtractPackage(plan.Package, stagingDir, plan.RootFolder);
            Log("更新包解压与校验完成。");

            BackupAndReplace(plan, packageRoot, updateRoot, out previousDir);

            TryDeleteFile(planPath);
            StartApp(plan);
            Log($"更新完成：{plan.Version}");
            TryDeleteDirectory(stagingDir);
            return 0;
        }
        catch (Exception e)
        {
            Log($"更新失败：{e}");
            try
            {
                if (plan != null)
                {
                    Log("正在还原被替换的文件并启动旧版本…");
                    Restore(previousDir, plan);
                    TryDeleteFile(planPath);
                    StartApp(plan);
                }
            }
            catch (Exception restoreError)
            {
                Log($"回滚失败：{restoreError}");
            }
            Thread.Sleep(2000);
            return 1;
        }
    }

    /// <summary>等待主程序进程退出，超时后继续尝试（文件占用失败会触发回滚）</summary>
    static void WaitForAppExit(int pid)
    {
        if (pid <= 0) return;
        try
        {
            using var process = Process.GetProcessById(pid);
            Log("等待主程序退出…");
            if (!process.WaitForExit(120000))
                Log("等待主程序退出超时，继续尝试替换文件。");
        }
        catch (ArgumentException)
        {
            //进程已退出
        }
    }

    /// <summary>等待内置节点退出；不主动结束进程，避免误伤外部节点</summary>
    static void WaitForIpfsExit()
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            var processes = Process.GetProcessesByName("ipfs");
            if (processes.Length == 0) return;
            foreach (var process in processes) process.Dispose();
            Thread.Sleep(1000);
        }
        Log("ipfs.exe 仍在运行；若替换节点程序失败将自动回滚。");
    }

    /// <summary>解压前按清单校验包的 SHA256</summary>
    static void VerifyPackage(string packagePath, string sha256)
    {
        if (!File.Exists(packagePath)) throw new FileNotFoundException("更新包不存在。", packagePath);
        if (string.IsNullOrWhiteSpace(sha256)) return;

        using var stream = File.OpenRead(packagePath);
        var hash = Convert.ToHexString(SHA256.HashData(stream));
        if (!string.Equals(hash, sha256.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("更新包 SHA256 校验失败。");
        Log("更新包 SHA256 校验通过。");
    }

    /// <summary>解压到 staging 并返回外层固定文件夹的路径</summary>
    static string ExtractPackage(string packagePath, string stagingDir, string rootFolder)
    {
        if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, true);
        Directory.CreateDirectory(stagingDir);

        var basePath = Path.GetFullPath(stagingDir);
        using (var archive = ZipFile.OpenRead(packagePath))
        {
            foreach (var entry in archive.Entries)
            {
                var name = entry.FullName.Replace('\\', '/');
                if (string.IsNullOrEmpty(name) || name.EndsWith('/')) continue;

                var destination = Path.GetFullPath(Path.Combine(basePath, name));
                if (!destination.StartsWith(basePath + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"压缩包条目路径越界：{entry.FullName}");

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                entry.ExtractToFile(destination, true);
            }
        }

        var root = string.IsNullOrWhiteSpace(rootFolder)
            ? "IPFSMediaLibrary"
            : rootFolder.Trim('/');
        var packageRoot = Path.Combine(basePath, root);
        if (!Directory.Exists(packageRoot))
            throw new IOException($"更新包内缺少外层目录 {root}。");
        return packageRoot;
    }

    /// <summary>
    /// 备份将被覆盖的文件后按规则替换：主程序全部覆盖；更新器仅在临时副本模式下整目录覆盖；
    /// 节点程序仅在包内版本更高时覆盖，node.json 永不触碰。
    /// </summary>
    static void BackupAndReplace(ApplyPlan plan, string packageRoot, string updateRoot,
        out string previousDir)
    {
        var target = Path.GetFullPath(plan.Target);
        if (!Directory.Exists(target))
            throw new DirectoryNotFoundException($"程序目录不存在：{target}");

        var oldVersion = ReadFileVersion(Path.Combine(target, plan.Exe)) ?? "0.0.0";
        previousDir = Path.Combine(updateRoot, $"previous-{Sanitize(oldVersion)}");
        if (Directory.Exists(previousDir)) Directory.Delete(previousDir, true);
        Directory.CreateDirectory(previousDir);
        Log($"被替换文件备份到 {Path.GetFileName(previousDir)}");

        var replaceUpdater = string.Equals(plan.UpdaterMode, "temporary",
            StringComparison.OrdinalIgnoreCase);
        if (replaceUpdater)
        {
            //临时副本执行说明包内更新器更高：旧目录整目录备份后删除，避免残留旧文件
            var oldUpdater = Path.Combine(target, "Updater");
            if (Directory.Exists(oldUpdater))
            {
                CopyDirectory(oldUpdater, Path.Combine(previousDir, "Updater"));
                Directory.Delete(oldUpdater, true);
            }
        }

        var replaceNode = ShouldReplaceNode(packageRoot, target);

        foreach (var source in Directory.GetFiles(packageRoot, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(packageRoot, source);
            if (IsUnder(relative, "Updater") && !replaceUpdater) continue;

            if (IsUnder(relative, "Node"))
            {
                if (string.Equals(Path.GetFileName(relative), "node.json",
                        StringComparison.OrdinalIgnoreCase))
                    continue; //节点配置永不覆盖
                if (!replaceNode) continue;
            }

            var destination = Path.Combine(target, relative);
            if (File.Exists(destination))
            {
                var backup = Path.Combine(previousDir, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                File.Copy(destination, backup, true);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination, true);
        }
    }

    /// <summary>比较包内与目标的节点版本，仅包内更高（或目标缺失）才替换</summary>
    static bool ShouldReplaceNode(string packageRoot, string target)
    {
        var source = Path.Combine(packageRoot, "Node", "ipfs.exe");
        if (!File.Exists(source)) return false;

        var destination = Path.Combine(target, "Node", "ipfs.exe");
        if (!File.Exists(destination))
        {
            Log("目标未安装节点程序，将安装包内节点。");
            return true;
        }

        var sourceVersion = ReadIpfsVersion(source);
        var targetVersion = ReadIpfsVersion(destination);
        if (sourceVersion == null || targetVersion == null)
        {
            Log("无法比较节点版本，跳过节点更新。");
            return false;
        }

        if (CompareDotted(sourceVersion, targetVersion) > 0)
        {
            Log($"节点程序将更新：{targetVersion} -> {sourceVersion}");
            return true;
        }

        Log($"节点程序版本 {targetVersion} 不低于包内 {sourceVersion}，跳过。");
        return false;
    }

    /// <summary>执行 ipfs version --number 读取版本号；失败返回 null</summary>
    static string? ReadIpfsVersion(string executable)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = "version --number",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var process = Process.Start(startInfo);
            if (process == null) return null;

            var output = process.StandardOutput.ReadToEnd().Trim();
            if (!process.WaitForExit(15000))
            {
                try { process.Kill(true); }
                catch { /* 进程可能已退出 */ }
                return null;
            }
            return string.IsNullOrWhiteSpace(output)
                ? null
                : output.Split('\n')[0].Trim();
        }
        catch (Exception e)
        {
            Log($"读取节点版本失败：{e.Message}");
            return null;
        }
    }

    /// <summary>按点分数字比较版本，缺失位按 0 处理</summary>
    static int CompareDotted(string left, string right)
    {
        var leftParts = left.Split('.');
        var rightParts = right.Split('.');
        var count = Math.Max(leftParts.Length, rightParts.Length);
        for (int i = 0; i < count; i++)
        {
            int.TryParse(i < leftParts.Length ? leftParts[i] : "0",
                NumberStyles.Integer, CultureInfo.InvariantCulture, out var a);
            int.TryParse(i < rightParts.Length ? rightParts[i] : "0",
                NumberStyles.Integer, CultureInfo.InvariantCulture, out var b);
            if (a != b) return a.CompareTo(b);
        }
        return 0;
    }

    /// <summary>用备份还原被替换文件；临时副本模式下整目录恢复 Updater</summary>
    static void Restore(string? previousDir, ApplyPlan plan)
    {
        if (string.IsNullOrWhiteSpace(previousDir) || !Directory.Exists(previousDir))
        {
            Log("没有可回滚的备份。");
            return;
        }

        var target = Path.GetFullPath(plan.Target);
        if (string.Equals(plan.UpdaterMode, "temporary", StringComparison.OrdinalIgnoreCase))
        {
            var updater = Path.Combine(target, "Updater");
            if (Directory.Exists(updater)) Directory.Delete(updater, true);
        }

        CopyDirectory(previousDir, target);
        Log("已还原被替换的文件。");
    }

    static void CopyDirectory(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceDir, file);
            var destination = Path.Combine(targetDir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, true);
        }
    }

    /// <summary>启动目标目录的主程序</summary>
    static void StartApp(ApplyPlan plan)
    {
        var target = Path.GetFullPath(plan.Target);
        var executable = Path.Combine(target, plan.Exe);
        if (!File.Exists(executable))
        {
            Log($"未找到主程序：{executable}");
            return;
        }

        Process.Start(new ProcessStartInfo(executable)
        {
            WorkingDirectory = target,
            UseShellExecute = true
        });
        Log("已启动主程序。");
    }

    static string? ReadFileVersion(string path)
    {
        try
        {
            return File.Exists(path) ? FileVersionInfo.GetVersionInfo(path).FileVersion : null;
        }
        catch
        {
            return null;
        }
    }

    static bool IsUnder(string relative, string folder)
        => relative.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    static string Sanitize(string value)
    {
        var text = value?.Trim() ?? string.Empty;
        foreach (var c in Path.GetInvalidFileNameChars())
            text = text.Replace(c, '_');
        return text.Length == 0 ? "unknown" : text;
    }

    static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            //清理失败不影响更新结果
        }
    }

    static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch
        {
            //清理失败由主程序下次启动继续处理
        }
    }

    /// <summary>写 Update\update.log（无 BOM），失败静默</summary>
    static void Log(string message)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}";
        try
        {
            var directory = Path.GetDirectoryName(logPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.AppendAllText(logPath, line + Environment.NewLine, Utf8NoBom);
        }
        catch
        {
            //日志写入失败不影响更新
        }
        try
        {
            Console.WriteLine(line);
        }
        catch
        {
            //无控制台时忽略
        }
    }
}
