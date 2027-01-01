using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using static WeChatMerge.Discovery;

namespace WeChatMerge;

internal enum Outcome { Imported, Skipped }
internal record Receipt(Guid Id, string SourcePath, string Fingerprint, string? StableFingerprint = null, int Attempt = 1, string? AccountFolder = null)
{
    public string SourceAccount() => Path.GetFileName(Path.GetDirectoryName(SourcePath)) ?? "";
    public bool BelongsTo(LocalAccount account) => SourceAccount() == account.Id &&
        (AccountFolder == null || AccountFolder == account.Folder);
}
internal record BatchResult(Guid Id, int Attempt, Outcome Outcome);

internal sealed class NativeImport(LocalAccount selected, Storage storage)
{
    internal const string Stamp = ".wechat-import.json";
    private string CurrentRoot => selected.Root;
    private string Parent => Path.GetDirectoryName(CurrentRoot)!;
    private string ResultFolder => Path.Join(Parent, "WeChatImportResults");
    public string Target => Path.Join(Parent, "WeChat Files");

    public static bool Busy()
    {
        foreach (var name in new[] { "Weixin", "WeChat", "WeChatMerge" })
        {
            var processes = Process.GetProcessesByName(name);
            foreach (var process in processes) process.Dispose();
            if (processes.Length > 0) return true;
        }
        return false;
    }

    internal static string Fingerprint(List<Entry> inventory)
    {
        using var sha = SHA256.Create();
        using var stream = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
        JsonSerializer.Serialize(stream, inventory);
        stream.FlushFinalBlock();
        return Convert.ToHexString(sha.Hash!);
    }

    internal static Receipt ReadReceipt(string directory) => ReadMarker(Path.Join(directory, Stamp));

    private static Receipt ReadMarker(string stamp)
    {
        Storage.Safe(Path.GetDirectoryName(stamp)!);
        var info = new FileInfo(stamp);
        if (!info.Exists || info.Length > 65536 || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"无法确认批次标记：{stamp}，不会覆盖或移动。");
        var receipt = JsonSerializer.Deserialize<Receipt>(File.ReadAllText(stamp));
        if (receipt == null || receipt.Id == Guid.Empty || receipt.Attempt < 1 || string.IsNullOrWhiteSpace(receipt.SourcePath) ||
            receipt.Fingerprint?.Length != 64) throw new IOException("无法确认上批来源，已停止。");
        return receipt;
    }

    public Receipt? Previous()
    {
        if (!Path.Exists(Target)) return null;
        var receipt = ReadReceipt(Target);
        if (!receipt.BelongsTo(selected))
            throw new IOException($"仍有账号 {receipt.SourceAccount()} 的待确认批次，请切换到对应账号并先处理。");
        var account = Path.Join(Target, selected.Id);
        if (!Directory.Exists(account) || Directory.EnumerateFileSystemEntries(Target).Count() != 2)
            throw new IOException($"{Target} 有其他内容，不能切换。");
        Storage.Safe(account);
        return receipt;
    }

    internal void KeepResult(string path, Receipt receipt)
    {
        if (!Directory.Exists(ResultFolder)) Storage.NewFolder(ResultFolder);
        Storage.Safe(ResultFolder);
        var saved = Path.Join(ResultFolder, Path.GetFileName(path) + ".json");
        if (!Path.Exists(saved)) File.Copy(Path.Join(path, Stamp), saved, false);
        if (ReadMarker(saved) != receipt) throw new IOException("处理结果标记不一致，停止清理。");
    }

    private IEnumerable<(string Name, string Marker)> Markers()
    {
        foreach (var path in Directory.EnumerateDirectories(Parent, "WeChatImport-*"))
            yield return (Path.GetFileName(path), Path.Join(path, Stamp));
        if (!Directory.Exists(ResultFolder)) yield break;
        Storage.Safe(ResultFolder);
        foreach (var path in Directory.EnumerateFiles(ResultFolder, "WeChatImport-*.json"))
            yield return (Path.GetFileNameWithoutExtension(path), path);
    }

    public Dictionary<string, BatchResult> Results()
    {
        var results = new Dictionary<string, BatchResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, marker) in Markers())
        {
            var extension = Path.GetExtension(path);
            if (extension is not (".imported" or ".skipped")) continue;
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path)["WeChatImport-".Length..], "N", out var id)) continue;
            var receipt = ReadMarker(marker);
            if (receipt.Id != id) throw new IOException("结果目录与批次标记不一致，请检查：" + path);
            if (!receipt.BelongsTo(selected)) continue;
            var outcome = extension == ".imported" ? Outcome.Imported : Outcome.Skipped;
            var result = new BatchResult(id, receipt.Attempt, outcome);
            if (results.TryGetValue(receipt.SourcePath, out var last))
            {
                if (result == last || receipt.Attempt < last.Attempt) continue;
                if (receipt.Attempt == last.Attempt) throw new IOException($"同一来源的批次编号冲突：{receipt.SourcePath}");
            }
            results[receipt.SourcePath] = result;
        }
        return results;
    }

    private static bool RuntimeFile(Entry item, HashSet<string> databases) =>
        item.Size >= 0 && item.Name.StartsWith(@"Msg\", StringComparison.OrdinalIgnoreCase) &&
        (item.Name.EndsWith(".db-shm", StringComparison.OrdinalIgnoreCase) ||
         (item.Size == 0 && item.Name.EndsWith(".db-wal", StringComparison.OrdinalIgnoreCase))) &&
        databases.Contains(item.Name[..^4]);

    private static HashSet<string> Databases(List<Entry> entries) =>
        entries.Where(item => item.Size > 0 && item.Name.EndsWith(".db", StringComparison.OrdinalIgnoreCase))
            .Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private bool Matches(Receipt receipt, List<Entry> entries)
    {
        if (Fingerprint(entries) == receipt.Fingerprint) return true;
        var databases = Databases(entries);
        var stable = entries.Where(item => !RuntimeFile(item, databases)).ToList();
        if (receipt.StableFingerprint != null) return Fingerprint(stable) == receipt.StableFingerprint;

        var original = Local(receipt.SourcePath);
        if (!Legacy(original, selected).Eligible) return false;
        foreach (var item in storage.Inventory(original))
        {
            var baseline = item with { Name = Path.Join("Msg", item.Name) };
            if (!RuntimeFile(baseline, databases)) continue;
            var file = Path.Join(original, item.Name);
            Storage.Safe(file);
            stable.Add(baseline with { Hash = Storage.Digest(file) });
        }
        stable.Sort((left, right) => string.CompareOrdinal(left.Name, right.Name));
        return Fingerprint(stable) == receipt.Fingerprint;
    }

    internal string[] ReviewSkip(Receipt receipt, List<Entry> entries)
    {
        var original = Local(receipt.SourcePath);
        if (!receipt.BelongsTo(selected) || receipt.StableFingerprint == null || Inside(original, CurrentRoot) || Inside(original, Target) ||
            Inside(Target, original) || Inside(CurrentRoot, original) || !Legacy(original, selected).Eligible)
            throw new IOException("无法核对准备时的历史消息库，本批仍待确认。");

        var baseline = storage.Transfer(original, null, "只读核对原始消息库")
            .Select(item => item with { Name = Path.Join("Msg", item.Name) }).ToList();
        var originalDbs = Databases(baseline);
        baseline.RemoveAll(item => RuntimeFile(item, originalDbs));
        var databases = Databases(entries);
        var stable = entries.Where(item => !RuntimeFile(item, databases)).ToList();
        var outside = stable.Where(item => !item.Name.StartsWith(@"Msg\", StringComparison.OrdinalIgnoreCase));
        var reconstructed = outside.Concat(baseline).OrderBy(item => item.Name, StringComparer.Ordinal).ToList();
        if (Fingerprint(reconstructed) != receipt.StableFingerprint)
            throw new IOException("原始消息库或工作副本中的其他文件与准备时不一致。请保留原目录，本批仍待确认。");

        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (stable.Count != reconstructed.Count)
            throw new IOException("工作副本有文件增减，不能跳过。请检查 Msg 目录。");
        for (var index = 0; index < stable.Count; index++)
        {
            var before = reconstructed[index];
            var after = stable[index];
            if (after == before) continue;
            if (before.Name != after.Name || before.Size <= 0 || after.Size <= 0 ||
                (originalDbs.Contains(before.Name) && after.Size < before.Size))
                throw new IOException($"工作副本中的文件缺失、缩小或被替换，不能跳过：{before.Name}");
            changed.Add(before.Name);
        }
        var pairs = changed.Where(name => originalDbs.Contains(name) && changed.Contains(name + "-wal")).ToArray();
        if (pairs.Length == 0 || pairs.Length * 2 != changed.Count)
            throw new IOException("变化不限于成对的数据库和日志，不能跳过。请检查工作副本：" + string.Join("、", changed.Take(5)));
        return pairs;
    }

    public void Finish(Receipt receipt, Outcome outcome, Func<string[], bool>? confirmSkip = null)
    {
        storage.Check();
        if (!selected.IsCurrent() || Previous() != receipt) throw new IOException("账号或当前批次已变化，请重新扫描。");
        var suffix = outcome == Outcome.Imported ? "imported" : "skipped";
        var archived = Path.Join(Parent, $"WeChatImport-{receipt.Id:N}.{suffix}");
        Storage.EmptySlot(archived);
        var folder = Path.Join(Target, selected.Id);
        var entries = storage.Transfer(folder, null, "核对本批文件");
        if (!Matches(receipt, entries))
        {
            if (outcome != Outcome.Skipped || confirmSkip == null)
                throw new IOException("工作副本已变化，未记录结果。请核对微信中的消息，若确实未识别可选择跳过并复核原始消息库。");
            var changes = ReviewSkip(receipt, entries);
            storage.Check();
            if (!confirmSkip(changes)) throw new OperationCanceledException();
        }
        Storage.Match(entries.Select(item => item with { Hash = null }), storage.Inventory(folder), "本批复核");
        storage.Check();
        if (!selected.IsCurrent() || Previous() != receipt) throw new IOException("账号或当前批次已变化，请重新扫描。");
        Directory.Move(Target, archived);
    }

    public Receipt Submit(Source source, BatchResult? retry = null)
    {
        storage.Check();
        var path = Local(source.Path);
        if (!selected.IsCurrent() || !source.Eligible || Legacy(path, selected) != source) throw new IOException("账号、目录或来源已变化，请重新扫描。");
        var account = Path.GetDirectoryName(path)!;
        if (Inside(account, CurrentRoot) || Inside(account, Target) || Inside(Target, account) || Inside(CurrentRoot, account))
            throw new IOException("所选来源与微信目录重叠，无法导入。");
        if (Previous() != null) throw new IOException("请先标记上一份的微信识别结果。");
        if (Results().GetValueOrDefault(path) != retry)
            throw new IOException("处理记录已变化，请重新扫描并手动确认是否重复导入。");
        var attempt = retry == null ? 1 : checked(retry.Attempt + 1);

        var id = Guid.NewGuid();
        var pending = Path.Join(Parent, $"WeChatImport-{id:N}.partial");
        Storage.NewFolder(pending);
        var copied = storage.Transfer(account, Path.Join(pending, selected.Id), "整理并校验旧版数据", Path.GetFileName(path));
        if (!copied.Any(file => file.Name.Equals(@"Msg\Multi\MSG0.db", StringComparison.OrdinalIgnoreCase) && file.Size > 0))
            throw new IOException("导入副本缺少主分库。");
        var databases = Databases(copied);
        var stable = copied.Where(item => !RuntimeFile(item, databases)).ToList();
        var receipt = new Receipt(id, source.Path, Fingerprint(copied), Fingerprint(stable), attempt, selected.Folder);
        using (var stream = new FileStream(Path.Join(pending, Stamp), FileMode.CreateNew, FileAccess.Write))
        {
            JsonSerializer.Serialize(stream, receipt);
            stream.Flush(true);
        }
        Storage.Safe(pending);
        storage.Check();
        if (!selected.IsCurrent()) throw new IOException("目标账号已变化，未提交工作副本。请重新识别。");
        Storage.EmptySlot(Target);
        Directory.Move(pending, Target);
        return receipt;
    }
}
