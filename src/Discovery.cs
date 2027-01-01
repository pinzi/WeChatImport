using System.Text.RegularExpressions;

namespace WeChatMerge;

internal record Source(string Path, string Format, string Detail, int Count = 0, bool Eligible = false)
{
    public bool Alternate => System.IO.Path.GetFileName(Path) == "Msg_bak";
}

internal record LocalAccount(string Root, string Folder, string Id, int Shards)
{
    public override string ToString() => $"{Id}    ·    {Shards} 个消息分库    ·    目录：{Folder}";

    public bool IsCurrent() => Discovery.Accounts(Root).Any(item => item.Folder == Folder && item.Id == Id);
}

internal static class Discovery
{
    private static readonly Regex FolderSuffix = new(@"_[0-9a-fA-F]{4}$");
    private static readonly Regex OldMessage = new(@"^MSG([0-9]+)\.db$", RegexOptions.IgnoreCase);
    private static readonly Regex NewMessage = new(@"^message_[0-9]+\.db$", RegexOptions.IgnoreCase);
    private static readonly StringComparison Ignore = StringComparison.OrdinalIgnoreCase;

    public static string Local(string path)
    {
        if (!Regex.IsMatch(path, @"^[a-ce-zA-CE-Z]:[\\/]")) throw new IOException("仅接受本地路径，已排除 D 盘和网络路径。");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (new DriveInfo(Path.GetPathRoot(full)!).DriveType == DriveType.Network) throw new IOException("不读取网络盘。");
        Storage.Safe(full);
        return full;
    }

    public static bool Inside(string path, string parent) => path.Equals(parent, Ignore) || path.StartsWith(parent + Path.DirectorySeparatorChar, Ignore);

    public static string Detect()
    {
        var settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"Tencent\xwechat\config");
        if (!settings.StartsWith("D:", Ignore) && Directory.Exists(settings))
        {
            Storage.Safe(settings);
            var locations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in new DirectoryInfo(settings).EnumerateFiles("*.ini"))
            {
                if (!Regex.IsMatch(file.Name, @"^[a-fA-F0-9]{32}\.ini$") ||
                    file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length > 4096) continue;
                var configured = File.ReadAllText(file.FullName).Trim().Trim('\0', '"');
                if (!Path.IsPathFullyQualified(configured)) continue;
                locations.Add(Current(configured));
            }
            if (locations.Count > 1) throw new IOException("发现多个微信存储路径，请手动指定现用目录。");
            if (locations.Count == 1) return locations.Single();
        }
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments, Environment.SpecialFolderOption.DoNotVerify);
        if (documents.Length == 0) throw new IOException("未找到微信路径配置，请手动确认现用目录。");
        return Current(documents);
    }

    public static string Current(string location)
    {
        var folder = Local(location);
        if (!Path.GetFileName(folder).Equals("xwechat_files", Ignore)) folder = Local(Path.Join(folder, "xwechat_files"));
        return folder;
    }

    public static int MessageCount(string folder)
    {
        var messages = Path.Join(folder, "db_storage", "message");
        if (!Directory.Exists(messages)) return 0;
        return new DirectoryInfo(Local(messages)).EnumerateFiles().Count(file => NewMessage.IsMatch(file.Name) &&
            !file.Attributes.HasFlag(FileAttributes.ReparsePoint) && file.Length > 0);
    }

    public static List<LocalAccount> Accounts(string location)
    {
        var root = Current(location);
        var login = Path.Join(root, "all_users", "login");
        if (!Directory.Exists(login)) throw new IOException("缺少本地账号列表 all_users\\login，无法核实账号归属。");
        var ids = new DirectoryInfo(Local(login)).EnumerateDirectories()
            .Where(folder => !folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
            .Select(folder => folder.Name).ToHashSet(StringComparer.Ordinal);
        var found = new List<LocalAccount>();
        foreach (var folder in new DirectoryInfo(root).EnumerateDirectories())
        {
            if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                folder.Name is "all_users" or "Backup" or "old_backup" or "WMPF") continue;
            var stripped = FolderSuffix.Replace(folder.Name, "");
            var exact = ids.Contains(folder.Name);
            var suffixed = stripped != folder.Name && ids.Contains(stripped);
            if (exact == suffixed) continue;
            var count = MessageCount(folder.FullName);
            if (count > 0) found.Add(new(root, folder.Name, exact ? folder.Name : stripped, count));
        }
        var accounts = found.GroupBy(item => item.Id).Where(group => group.Count() == 1)
            .Select(group => group.Single()).OrderBy(item => item.Id, StringComparer.OrdinalIgnoreCase).ToList();
        if (accounts.Count == 0) throw new IOException("未找到能与本机登录目录唯一匹配的非空消息库，请检查 xwechat_files。");
        return accounts;
    }

    public static Source Legacy(string path, LocalAccount selected)
    {
        var database = new DirectoryInfo(Local(path));
        var account = database.Parent?.Name;
        var label = database.Name == "Msg_bak" ? "旧版 · 备用库" : "旧版 · 电脑";
        Source Problem(string reason) => new(path, label, reason);
        if (database.Name is not ("Msg" or "Msg_bak")) return Problem("非标准旧版目录");
        if (account != selected.Id) return Problem($"其他账号或无法确认：{account}");
        var multi = Path.Join(database.FullName, "Multi");
        if (!Directory.Exists(multi)) return Problem("没有 Multi 分库，不能确认格式");
        var parts = new DirectoryInfo(Local(multi)).GetFiles().Where(file => OldMessage.IsMatch(file.Name)).ToArray();
        if (parts.Length == 0) return Problem("未发现 MSG 分库");
        var names = parts.Select(file => file.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (parts.Any(file => file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length == 0) ||
            Enumerable.Range(0, parts.Length).Any(number => !names.Contains($"MSG{number}.db")))
            return Problem("分库为空、编号不连续或含链接");
        var index = new FileInfo(Path.Join(path, "MicroMsg.db"));
        if (!index.Exists || index.Attributes.HasFlag(FileAttributes.ReparsePoint) || index.Length == 0)
            return Problem("缺少有效的 MicroMsg.db");
        var note = database.Name == "Msg_bak" ? "可选，可能与主库重复" : "可交由微信识别";
        if (!Directory.Exists(Path.Join(database.Parent!.FullName, "FileStorage"))) note += "；未见附件目录";
        return new(path, label, note, parts.Length, true);
    }

    public static List<Source> Scan(string selected, LocalAccount account, CancellationToken cancel, Action<string> report)
    {
        var root = Local(selected);
        if (Path.GetPathRoot(root) == root) throw new IOException("请选择历史文件夹，而不是整个磁盘。");
        var start = new DirectoryInfo(root);
        if (start.Name.Equals("Multi", Ignore) && start.Parent?.Name is "Msg" or "Msg_bak") start = start.Parent;
        var stack = new Stack<DirectoryInfo>();
        stack.Push(start);
        var results = new List<Source>();
        var seen = 0;
        var lastReport = 0L;
        while (stack.TryPop(out var folder))
        {
            cancel.ThrowIfCancellationRequested();
            var path = folder.FullName;
            void Skip(string format, string reason) => results.Add(new(path, format, reason));
            seen++;
            if (Environment.TickCount64 - lastReport > 300)
            {
                report($"已检查 {seen:N0} 个目录，发现 {results.Count} 项…");
                lastReport = Environment.TickCount64;
            }
            try
            {
                if (Inside(path, account.Root)) { Skip("现用目录", "不能导入自身"); continue; }
                if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) { Skip("目录链接", "不跟随链接"); continue; }
                if (folder.Name is "Msg" or "Msg_bak" && (folder.Parent?.Name == account.Id || Directory.Exists(Path.Join(path, "Multi"))))
                {
                    results.Add(Legacy(path, account));
                    continue;
                }
                if (folder.Name.Equals("db_storage", Ignore) || (folder.Name.Equals("message", Ignore) && folder.Parent?.Name == "db_storage"))
                {
                    var dir = folder.Name == "message" ? path : Path.Join(path, "message");
                    var count = Directory.Exists(dir) ? new DirectoryInfo(Local(dir)).EnumerateFiles().Count(file => NewMessage.IsMatch(file.Name)) : 0;
                    results.Add(new(path, "新版 · 电脑", count == 0 ? "未发现完整消息库" : "无法将新版库直接追加到现用库", count));
                    continue;
                }
                var backup = folder.Name is "Backup" or "BackupFiles" or "old_backup";
                var package = false;
                var backupLogs = false;
                var loose = false;
                var mediaOnly = false;
                var hasStore = false;
                foreach (var child in folder.EnumerateFileSystemInfos())
                {
                    cancel.ThrowIfCancellationRequested();
                    if (child is DirectoryInfo directory)
                    {
                        if (backup && (directory.Name.StartsWith("android_", Ignore) || directory.Name.StartsWith("iphone_", Ignore))) package = true;
                        if (backup && directory.Name.Equals("Log", Ignore)) backupLogs = true;
                        if (directory.Name is "Msg" or "Msg_bak" or "db_storage") hasStore = true;
                        if (directory.Name is "FileStorage" or "msg") mediaOnly = true;
                        stack.Push(directory);
                    }
                    else if (backup || (child.Extension.Equals(".bak", Ignore) && child.Name.Contains("wechat", Ignore))) package = true;
                    else if (OldMessage.IsMatch(child.Name) || NewMessage.IsMatch(child.Name) ||
                        child.Name.Equals("MicroMsg.db", Ignore) || child.Name.Equals("MSG.db", Ignore)) loose = true;
                }
                if (package) Skip("备份目录", "不是旧版电脑库，请由微信核对恢复");
                else if (backupLogs) Skip("备份日志", "发现日志，未识别到可导入的备份包");
                if (loose && !hasStore) Skip("散落的数据库", "缺少标准目录结构，无法确认账号");
                if (mediaOnly && !hasStore) Skip("附件目录", "未找到配套消息库");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Skip("读取失败", error.Message);
            }
        }
        return results.OrderByDescending(row => row.Eligible).ThenBy(row => row.Alternate)
            .ThenBy(row => row.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
