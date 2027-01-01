using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace WeChatMerge;

internal record Entry(string Name, long Size, long Modified, string? Hash = null);

internal sealed class Storage(Action<string> report, CancellationToken cancel, Func<bool> running)
{
    private long lastCheck;
    private long lastReport;

    public void Check(bool force = true)
    {
        cancel.ThrowIfCancellationRequested();
        if (!force && Environment.TickCount64 - lastCheck < 1000) return;
        if (running()) throw new IOException("请先退出微信和旧版迁移助手，再继续。未完成的副本不能用于导入。");
        lastCheck = Environment.TickCount64;
    }

    public static void Safe(string path)
    {
        for (var part = new DirectoryInfo(path); part != null; part = part.Parent)
        {
            if (File.GetAttributes(part.FullName).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"拒绝访问链接或挂载点：{part.FullName}");
        }
    }

    public static void EmptySlot(string path)
    {
        Safe(Path.GetDirectoryName(path)!);
        if (Path.Exists(path)) throw new IOException($"已存在，不能覆盖或混入：{path}");
    }

    public static void NewFolder(string path)
    {
        EmptySlot(path);
        var permissions = new DirectorySecurity();
        permissions.SetAccessRuleProtection(true, false);
        using var user = WindowsIdentity.GetCurrent();
        permissions.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(permissions);
        Safe(path);
    }

    public List<Entry> Inventory(string root, string? legacy = null)
    {
        Safe(root);
        var entries = new List<Entry>();
        void Visit(DirectoryInfo parent, string prefix)
        {
            foreach (var child in parent.EnumerateFileSystemInfos())
            {
                Check(false);
                var name = child.Name;
                if (legacy != null && prefix.Length == 0)
                {
                    if (name is "Msg" or "Msg_bak")
                    {
                        if (name != legacy) continue;
                        name = "Msg";
                    }
                    else if (name is not ("FileStorage" or "config" or "Attachment" or "CustomEmotions" or "CustomEmoV1" or "Data")) continue;
                }
                if (child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException($"遇到链接，操作停止：{child.FullName}");
                var relative = Path.Combine(prefix, name);
                if (child is DirectoryInfo folder)
                {
                    entries.Add(new(relative, -1, 0));
                    Visit(folder, relative);
                }
                else entries.Add(new(relative, ((FileInfo)child).Length, child.LastWriteTimeUtc.Ticks));
            }
        }
        Visit(new DirectoryInfo(root), "");
        entries.Sort((left, right) => string.CompareOrdinal(left.Name, right.Name));
        return entries;
    }

    public static string Digest(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public static void Match(IEnumerable<Entry> expected, IEnumerable<Entry> actual, string label)
    {
        if (!expected.SequenceEqual(actual)) throw new IOException($"{label}：文件或目录有变化，已停止。请保留原件，重新扫描。");
    }

    public List<Entry> Transfer(string source, string? destination, string label, string? legacy = null)
    {
        Check();
        report($"{label} · 清点文件…");
        var entries = Inventory(source, legacy);
        if (entries.Count == 0) throw new IOException($"空目录：{source}");
        if (destination != null)
        {
            var available = new DriveInfo(Path.GetPathRoot(destination)!).AvailableFreeSpace;
            if (available < entries.Sum(item => Math.Max(item.Size, 0)) + (10L << 30))
                throw new IOException("剩余空间不足，需另留至少 10 GiB。未删除任何原件。");
            NewFolder(destination);
        }
        var result = new List<Entry>(entries.Count);
        foreach (var item in entries)
        {
            Check(false);
            if (Environment.TickCount64 - lastReport > 250)
            {
                report($"{label} · {result.Count:N0} / {entries.Count:N0}");
                lastReport = Environment.TickCount64;
            }
            var relative = item.Name;
            if (legacy == "Msg_bak" && (relative == "Msg" || relative.StartsWith(@"Msg\", StringComparison.Ordinal)))
                relative = "Msg_bak" + relative[3..];
            var input = Path.Join(source, relative);
            var output = destination == null ? null : Path.Join(destination, item.Name);
            if (item.Size < 0)
            {
                if (output != null) Directory.CreateDirectory(output);
                result.Add(item);
                continue;
            }
            if (File.GetAttributes(input).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("文件变成了链接。");
            var hash = Digest(input);
            if (output != null)
            {
                File.Copy(input, output, false);
                if (Digest(output) != hash) throw new IOException($"副本 SHA-256 不匹配：{item.Name}");
            }
            result.Add(item with { Hash = hash });
        }
        Match(entries, Inventory(source, legacy), label);
        if (destination != null) Match(entries, Inventory(destination), label);
        Check();
        return result;
    }
}
