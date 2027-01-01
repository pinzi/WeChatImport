using System.Globalization;
using System.Text.Json;
using static WeChatMerge.Discovery;

namespace WeChatMerge;

internal record CleanupItem(string Path, string Kind, long Bytes, string Snapshot, Receipt? Receipt = null, string? Error = null)
{
    public bool Backup => Kind == "旧版备份";
    public static string Size(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):N2} GiB" :
        bytes >= 1L << 20 ? $"{bytes / (double)(1L << 20):N1} MiB" : $"{bytes:N0} B";
}

internal sealed class Cleanup(LocalAccount selected, string history, Storage storage)
{
    private string Parent => Path.GetDirectoryName(selected.Root)!;
    private string Backups => Path.Join(Parent, "WeChatMergeBackup");
    private string Work => Path.Join(Parent, "WeChatMergeWork");

    private IEnumerable<string> Candidates()
    {
        foreach (var path in Directory.EnumerateDirectories(Parent, "WeChatImport-*"))
            if (Path.GetExtension(path) is ".imported" or ".skipped" or ".partial") yield return path;
        if (Directory.Exists(Work)) yield return Work;
        if (!Directory.Exists(Backups)) yield break;
        Storage.Safe(Backups);
        if (!Directory.EnumerateFileSystemEntries(Backups).Any()) yield return Backups;
        else foreach (var path in Directory.EnumerateDirectories(Backups)) yield return path;
    }

    public List<CleanupItem> Preview(Action<string> report)
    {
        if (!selected.IsCurrent()) throw new IOException("现用账号已变化，请重新识别。");
        var items = new List<CleanupItem>();
        foreach (var path in Candidates().Order(StringComparer.OrdinalIgnoreCase))
        {
            storage.Check();
            report("只读统计：" + path);
            try { items.Add(Inspect(path)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                items.Add(new(path, "受保护", 0, "", Error: error.Message));
            }
        }
        return items;
    }

    private static bool Overlaps(string path, string other) => Inside(path, other) || Inside(other, path);

    private CleanupItem Inspect(string path)
    {
        if (Local(path) != path || Overlaps(path, selected.Root) || (history.Length > 0 && Overlaps(path, history)))
            throw new IOException("与现用目录或所选历史目录重叠。");
        var name = Path.GetFileName(path);
        var parent = Path.GetDirectoryName(path);
        string kind;
        Receipt? receipt = null;
        if (path == Work || path == Backups)
        {
            if (Directory.EnumerateFileSystemEntries(path).Any()) throw new IOException("非空旧版工作目录，无法确认归属。");
            kind = "空目录";
        }
        else if (parent == Backups)
        {
            if (name.Length != 48 || name[15] != '-' || !Guid.TryParseExact(name[16..], "N", out _) ||
                !DateTime.TryParseExact(name[..15], "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
                Directory.EnumerateFileSystemEntries(path).Count() != 1 || Current(path) != Path.Join(path, "xwechat_files"))
                throw new IOException("不是可确认的旧版备份。");
            var snapshot = Path.Join(path, "xwechat_files");
            if (MessageCount(Path.Join(snapshot, selected.Folder)) == 0 || Directory.EnumerateFileSystemEntries(snapshot).Any(child =>
                    Path.GetFileName(child) != selected.Folder && Path.GetFileName(child) is not ("all_users" or "Backup" or "old_backup" or "WMPF")))
                throw new IOException("备份中含其他账号或未知内容。");
            foreach (var relative in new[] { @"all_users\login", "Backup", "old_backup" })
            {
                var root = Path.Join(snapshot, relative);
                if (Directory.Exists(root) && Directory.EnumerateDirectories(Local(root)).Any(child => Path.GetFileName(child) != selected.Id))
                    throw new IOException("旧版备份同时包含其他账号，不能按单个账号清理。");
            }
            kind = "旧版备份";
        }
        else
        {
            var prefix = "WeChatImport-";
            if (parent != Parent || !name.StartsWith(prefix, StringComparison.Ordinal) ||
                !Guid.TryParseExact(Path.GetFileNameWithoutExtension(name)[prefix.Length..], "N", out var id))
                throw new IOException("目录不是助手生成的批次。");
            kind = Path.GetExtension(name) switch
            {
                ".imported" => "已导入副本",
                ".skipped" => "已跳过副本",
                ".partial" => "临时副本",
                _ => throw new IOException("不是已结束的批次。")
            };
            receipt = NativeImport.ReadReceipt(path);
            if (!receipt.BelongsTo(selected)) throw new IOException($"属于其他账号：{receipt.SourceAccount()}。");
            var account = Path.Join(path, selected.Id);
            if (receipt.Id != id || Directory.EnumerateFileSystemEntries(path).Count() != 2 || !Directory.Exists(account))
                throw new IOException("批次标记、账号或目录内容不一致。");
            Storage.Safe(account);
            if (Directory.EnumerateFileSystemEntries(account).Any(child =>
                    Path.GetFileName(child) is not ("Msg" or "FileStorage" or "config" or "Attachment" or "CustomEmotions" or "CustomEmoV1" or "Data")))
                throw new IOException("副本中含未知内容。");
            var source = Local(receipt.SourcePath);
            if (Overlaps(path, source) || Inside(source, Backups) || Inside(source, Work) ||
                Path.GetRelativePath(Parent, source).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !Legacy(source, selected).Eligible)
                throw new IOException("无法确认独立的历史原件。");
        }
        var entries = storage.Inventory(path);
        if ((path == Work || path == Backups) && entries.Count != 0) throw new IOException("目录已不为空。");
        return new(path, kind, entries.Sum(item => Math.Max(0, item.Size)), NativeImport.Fingerprint(entries), receipt);
    }

    public void Verify(CleanupItem item)
    {
        storage.Check();
        var importer = new NativeImport(selected, storage);
        if (item.Error != null || !selected.IsCurrent() || importer.Previous() != null || Inspect(item.Path) != item)
            throw new IOException("目录与预览不一致或仍有待确认批次，请重新检查：" + item.Path);
        storage.Check();
        if (item.Receipt != null && Path.GetExtension(item.Path) != ".partial")
            importer.KeepResult(item.Path, item.Receipt);
    }
}
