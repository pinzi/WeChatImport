namespace WeChatMerge;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var instance = new Mutex(true, @"Local\WeChatImport.SingleInstance", out var first);
        if (!first) { MessageBox.Show("微信导入助手已经打开。"); return; }
        ApplicationConfiguration.Initialize();
        Application.Run(new ImportWindow());
    }
}

internal sealed class ImportWindow : Form
{
    private readonly TextBox current = PathBox();
    private readonly ComboBox accounts = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList, Anchor = AnchorStyles.Left | AnchorStyles.Right, DropDownWidth = 700
    };
    private LocalAccount? SelectedAccount => accounts.SelectedItem as LocalAccount;
    private bool bindingAccounts;
    private readonly TextBox history = PathBox();
    private readonly Button detect = ButtonFor("重新识别");
    private readonly Button choose = ButtonFor("选择目录");
    private readonly Button start = ButtonFor("开始", true);
    private readonly Button cancel = ButtonFor("取消");
    private readonly Button scanAgain = ButtonFor("重新扫描");
    private readonly Button cleanup = ButtonFor("清理临时目录和备份");
    private readonly Label status = Line("正在识别微信存储位置…");
    private readonly Label summary = Line("选择历史目录后自动扫描所有子目录。");
    private readonly ListView list = new()
    {
        Dock = DockStyle.Fill, View = View.Details, CheckBoxes = true, MultiSelect = false,
        FullRowSelect = true, HideSelection = false, HeaderStyle = ColumnHeaderStyle.Nonclickable,
        ShowItemToolTips = true, BorderStyle = BorderStyle.FixedSingle
    };
    private readonly Label pendingLabel = Line("");
    private readonly Button success = ButtonFor("已导入");
    private readonly Button skip = ButtonFor("未识别，跳过", true);
    private readonly Dictionary<string, BatchResult> results = new(StringComparer.OrdinalIgnoreCase);
    private Receipt? pending;
    private bool conflict;
    private CancellationTokenSource? running;
    private bool scanned;
    private bool manual;
    private bool loading;

    private static TextBox PathBox() => new() { ReadOnly = true, BackColor = Color.White, Anchor = AnchorStyles.Left | AnchorStyles.Right };
    private static Label Line(string text) => new() { Text = text, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
    private static Button ButtonFor(string title, bool primary = false)
    {
        var button = new Button { Text = title, Dock = DockStyle.Fill, Cursor = Cursors.Hand, FlatStyle = FlatStyle.Flat,
            BackColor = primary ? Color.Teal : Color.FromArgb(232, 239, 241), ForeColor = primary ? Color.White : Color.FromArgb(25, 54, 65) };
        button.FlatAppearance.BorderSize = 0;
        if (primary) button.EnabledChanged += (_, _) => button.BackColor = button.Enabled ? Color.Teal : Color.Gainsboro;
        return button;
    }

    public ImportWindow()
    {
        Text = "微信导入助手 2.4";
        Font = new Font("Microsoft YaHei UI", 10);
        BackColor = Color.White;
        ForeColor = Color.FromArgb(27, 49, 63);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(935, 740);
        MinimumSize = new Size(780, 550);
        StartPosition = FormStartPosition.CenterScreen;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Padding = new Padding(22, 14, 22, 16) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 102));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 130));
        void Row(int height, params Control[] controls)
        {
            var index = layout.RowCount++;
            layout.RowStyles.Add(height == 0 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.Absolute, height));
            for (var column = 0; column < controls.Length; column++) layout.Controls.Add(controls[column], column, index);
            if (controls.Length == 1) layout.SetColumnSpan(controls[0], 3);
        }
        var title = Line("导入历史聊天记录");
        title.Font = new Font(Font.FontFamily, 16, FontStyle.Bold);
        Row(48, title);
        Row(44, Line("当前微信"), current, detect);
        Row(44, Line("导入账号"), accounts, Line("  本地账号标识"));
        Row(44, Line("历史目录"), history, choose);
        Row(42, summary);
        list.Columns.Add("历史来源", 305);
        list.Columns.Add("格式", 126);
        list.Columns.Add("分库", 60);
        list.Columns.Add("处理方式 / 跳过原因", 353);
        Row(0, list);
        var decisions = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Margin = Padding.Empty };
        decisions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        decisions.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110));
        decisions.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
        decisions.Controls.Add(pendingLabel, 0, 0);
        decisions.Controls.Add(success, 1, 0);
        decisions.Controls.Add(skip, 2, 0);
        Row(50, decisions);
        status.BackColor = Color.FromArgb(237, 247, 245);
        status.Padding = new Padding(10, 0, 8, 0);
        Row(60, status);
        var actions = new Panel { Dock = DockStyle.Fill };
        actions.Controls.AddRange([scanAgain, cancel]);
        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Margin = Padding.Empty };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 182));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.Controls.Add(cleanup, 0, 0);
        footer.Controls.Add(Line("   不备份现用记录，请在微信里核对结果。"), 1, 0);
        Row(48, actions, footer, start);
        Controls.Add(layout);
        Shown += async (_, _) => await Detect();
        detect.Click += async (_, _) => await Detect();
        accounts.SelectedIndexChanged += async (_, _) =>
        {
            if (bindingAccounts) return;
            ResetResults();
            status.Text = SelectedAccount is LocalAccount account
                ? $"已选择 {account.Id}。只允许导入该账号的历史记录，不会切换微信登录。"
                : "请选择导入账号。";
            if (SelectedAccount != null && history.TextLength > 0) await Scan();
        };
        choose.Click += async (_, _) => await SelectHistory();
        scanAgain.Click += async (_, _) => await Scan();
        cleanup.Click += async (_, _) => await Clean();
        start.Click += async (_, _) => { if (scanned) await Advance(null); else await Scan(); };
        success.Click += async (_, _) => await Advance(Outcome.Imported);
        skip.Click += async (_, _) => await Advance(Outcome.Skipped);
        cancel.Click += (_, _) => { running?.Cancel(); status.Text = "等待本次文件操作停止…"; };
        list.ItemCheck += (_, args) =>
        {
            var source = (Source)list.Items[args.Index].Tag!;
            if (!source.Eligible || IsPending(source)) args.NewValue = CheckState.Unchecked;
            if (!loading) BeginInvoke(UpdateButtons);
        };
        list.SelectedIndexChanged += (_, _) =>
        {
            if (running == null && list.SelectedItems.Count == 1)
                status.Text = list.SelectedItems[0].ToolTipText;
        };
        FormClosing += (_, args) =>
        {
            if (running == null) return;
            status.Text = "请先取消当前任务，等待任务停止后再关闭。";
            args.Cancel = true;
        };
    }

    private bool IsPending(Source source) => string.Equals(pending?.SourcePath, source.Path, StringComparison.OrdinalIgnoreCase);

    private void SetRow(ListViewItem item)
    {
        var source = (Source)item.Tag!;
        var text = source.Detail;
        var color = source.Eligible ? Color.FromArgb(0, 91, 77) : Color.SaddleBrown;
        if (IsPending(source))
        {
            text = "待你确认微信识别结果";
            color = Color.RoyalBlue;
        }
        else if (source.Eligible && results.TryGetValue(source.Path, out var result))
        {
            text = result.Outcome == Outcome.Imported ? "已导入（本人确认）" : "未识别 / 已跳过";
            text += " · 可勾选重试";
            color = Color.DimGray;
        }
        item.SubItems[3].Text = text;
        item.ToolTipText = source.Path + "\n" + text;
        item.ForeColor = color;
    }

    private void UpdateButtons()
    {
        bool idle = running == null;
        choose.Enabled = detect.Enabled = list.Enabled = idle;
        cancel.Visible = !idle;
        scanAgain.Visible = idle && scanned;
        accounts.Enabled = idle && accounts.Items.Count > 1;
        cleanup.Enabled = idle && SelectedAccount != null && pending == null && !conflict;
        var count = list.CheckedItems.Count;
        var waiting = pending != null && scanned && !conflict;
        success.Enabled = skip.Enabled = idle && waiting;
        pendingLabel.Text = waiting ? $"待确认：{pending!.SourcePath}" : "准备旧库后，请在这里标记微信识别结果。";
        start.Enabled = idle && !conflict && !waiting && SelectedAccount != null && history.TextLength > 0 && (!scanned || count > 0);
        var retry = count > 0 && list.CheckedItems[0].Tag is Source next && results.ContainsKey(next.Path);
        start.Text = !scanned ? "开始扫描" : waiting ? "待确认" : retry ? "重新导入" : "准备下一份";
        if (!scanned) summary.Text = current.TextLength > 0 && SelectedAccount == null ? "请先选择导入账号。账号列表不代表当前微信登录状态。" :
            history.TextLength == 0 ? "选择历史目录后自动扫描所有子目录。" :
            idle ? "请确认现用微信目录后开始扫描。" : "正在扫描历史目录…";
        else
        {
            var incompatible = list.Items.Cast<ListViewItem>().Count(row => !((Source)row.Tag!).Eligible);
            summary.Text = $"发现 {list.Items.Count} 项   ·   已选 {count} 项   ·   不支持 {incompatible} 项      按列表顺序逐份处理。点击行可查看详情。";
        }
    }

    private void ResetResults()
    {
        scanned = false;
        pending = null;
        results.Clear();
        conflict = false;
        list.Items.Clear();
        UpdateButtons();
    }

    private string? Browse(string title)
    {
        using var picker = new FolderBrowserDialog { Description = title, UseDescriptionForTitle = true, ShowNewFolderButton = false,
            InitialDirectory = history.TextLength > 0 ? history.Text : Path.GetDirectoryName(current.Text) ?? "" };
        return picker.ShowDialog(this) == DialogResult.OK ? Discovery.Local(picker.SelectedPath) : null;
    }

    private async Task Detect()
    {
        var prior = SelectedAccount;
        bindingAccounts = true;
        try
        {
            if (detect.Text == "手动指定")
            {
                var path = Browse("请选择现用的 xwechat_files 文件夹");
                if (path == null) return;
                current.Text = Discovery.Current(path);
                manual = true;
            }
            else
            {
                current.Text = Discovery.Detect();
                manual = false;
            }
            var found = Discovery.Accounts(current.Text);
            accounts.Items.Clear();
            if (found.Count > 1) accounts.Items.Add($"检测到 {found.Count} 个本地账号，请选择要导入的账号");
            accounts.Items.AddRange(found.ToArray());
            var match = found.Find(account => account.Root == prior?.Root && account.Folder == prior.Folder && account.Id == prior.Id);
            accounts.SelectedIndex = match == null ? 0 : accounts.Items.IndexOf(match);
            if (prior?.Folder != SelectedAccount?.Folder || prior?.Root != SelectedAccount?.Root || prior?.Id != SelectedAccount?.Id)
                ResetResults();
            detect.Text = "重新识别";
            status.Text = SelectedAccount == null ? "本机有多个账号。请按账号标识选择，助手不会切换微信登录。" :
                $"已识别本地账号 {SelectedAccount.Id}。请确认微信登录的是该账号。";
        }
        catch (Exception error)
        {
            current.Clear();
            accounts.Items.Clear();
            detect.Text = "手动指定";
            status.Text = "未能识别现用目录，请手动指定。" + error.Message;
        }
        finally { bindingAccounts = false; }
        if (SelectedAccount != null && history.TextLength > 0)
            await Scan();
        else
            ResetResults();
    }

    private async Task SelectHistory()
    {
        try
        {
            var selected = Browse("选择包含历史聊天记录的目录，可包含多层子目录");
            if (selected != null) await LoadHistory(selected);
        }
        catch (Exception error) { status.Text = error.Message; }
    }

    internal Task LoadHistory(string selected)
    {
        if (!history.Text.Equals(selected, StringComparison.OrdinalIgnoreCase)) ResetResults();
        history.Text = selected;
        if (SelectedAccount != null) return Scan();
        status.Text = "历史目录已选定，确认现用目录并选择导入账号后将自动扫描。";
        return Task.CompletedTask;
    }

    private async Task Run(Func<CancellationToken, Action<string>, Task> action)
    {
        if (running != null) return;
        running = new CancellationTokenSource();
        UpdateButtons();
        IProgress<string> progress = new Progress<string>(message => status.Text = message);
        try { await action(running.Token, progress.Report); }
        catch (OperationCanceledException) { status.Text = pending != null ? "已取消，本批仍待确认，未切换目录。" : "已取消。未完成的 .partial 目录不是导入结果。"; }
        catch (Exception error) { status.Text = "已停止：" + error.Message; MessageBox.Show(this, status.Text, Text); }
        finally
        {
            running.Dispose();
            running = null;
            UpdateButtons();
        }
    }

    private Task Clean()
    {
        if (SelectedAccount is not LocalAccount account) return Task.CompletedTask;
        var live = current.Text;
        var selected = history.Text;
        return Run(async (cancelToken, report) =>
        {
            var reader = new Cleanup(account, selected, new Storage(report, cancelToken, () => false));
            status.Text = "正在只读统计清理目录…";
            var items = await Task.Run(() => reader.Preview(report));
            cancelToken.ThrowIfCancellationRequested();
            if (items.Count == 0) { status.Text = "没有发现助手可清理的目录。"; return; }
            using var dialog = new CleanupDialog(items, account.Id);
            if (dialog.ShowDialog(this) != DialogResult.OK)
            {
                status.Text = "已取消清理，未更改任何目录。";
                return;
            }
            var storage = new Storage(report, cancelToken, NativeImport.Busy);
            var cleaner = new Cleanup(account, selected, storage);
            var completed = 0;
            foreach (var item in dialog.Selected)
            {
                try
                {
                    status.Text = $"复核并清理 {completed + 1}/{dialog.Selected.Length}：{item.Path}";
                    if (!Discovery.Detect().Equals(live, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("现用微信目录与自动识别结果不一致。");
                    await Task.Run(() => cleaner.Verify(item));
                    storage.Check();
                    Storage.Safe(item.Path);
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(item.Path,
                        Microsoft.VisualBasic.FileIO.UIOption.AllDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin,
                        Microsoft.VisualBasic.FileIO.UICancelOption.ThrowException);
                    if (Path.Exists(item.Path)) throw new IOException("目录未完全移除，请重新检查。");
                    completed++;
                }
                catch (OperationCanceledException)
                {
                    status.Text = $"已取消清理。完成 {completed}/{dialog.Selected.Length} 个目录，未继续处理其余目录。";
                    return;
                }
                catch (Exception error)
                {
                    throw new IOException($"已清理 {completed}/{dialog.Selected.Length} 个目录。停止于 {item.Path}\n{error.Message}", error);
                }
            }
            status.Text = $"已清理 {completed} 个目录，保留导入标记。移入回收站的文件仍占用空间。";
        });
    }

    private Task Scan()
    {
        if (SelectedAccount is not LocalAccount account) return Task.CompletedTask;
        var choices = new Dictionary<string, (bool Selected, BatchResult? Last)>(StringComparer.OrdinalIgnoreCase);
        foreach (ListViewItem row in list.Items)
        {
            var source = (Source)row.Tag!;
            if (source.Eligible && !IsPending(source))
                choices[source.Path] = (row.Checked, results.GetValueOrDefault(source.Path));
        }
        ResetResults();
        status.Text = "正在重新读取历史目录和处理结果…";
        var selected = history.Text;
        return Run(async (cancelToken, report) =>
        {
            var sources = await Task.Run(() => Discovery.Scan(selected, account, cancelToken, report));
            cancelToken.ThrowIfCancellationRequested();
            var previous = new NativeImport(account, new Storage(report, cancelToken, NativeImport.Busy));
            string? warning = null;
            try
            {
                pending = previous.Previous();
                foreach (var result in previous.Results()) results.Add(result.Key, result.Value);
            }
            catch (Exception error) { warning = error.Message; conflict = true; }
            list.BeginUpdate();
            loading = true;
            try
            {
                foreach (var source in sources)
                {
                    var relative = Path.GetRelativePath(selected, source.Path);
                    if (relative == "." || relative.StartsWith("..")) relative = source.Path;
                    var item = new ListViewItem(new[] { relative, source.Format, source.Count == 0 ? "—" : source.Count.ToString(), "" }) { Tag = source };
                    SetRow(item);
                    list.Items.Add(item);
                    var last = results.GetValueOrDefault(source.Path);
                    var selectedByUser = choices.TryGetValue(source.Path, out var prior) && prior.Last == last
                        ? prior.Selected : last == null && !source.Alternate;
                    item.Checked = source.Eligible && !IsPending(source) && selectedByUser;
                }
            }
            finally { loading = false; list.EndUpdate(); }
            scanned = true;
            status.Text = warning ?? (pending != null ? WaitingMessage :
                sources.Count == 0 ? "未识别到微信消息库。请重新选择包含账号目录的上级文件夹。" :
                "已导入、已跳过的旧库均可手动勾选重试。默认只勾选未处理的常规旧库。\n准备前请完全退出微信和旧版助手。");
        });
    }

    private const string WaitingMessage = "请在微信中核对历史和近期消息，完全退出微信后再标记。未识别可跳过；如提示覆盖或发现丢失请停止。\n标记后会准备下一份勾选的旧库。取消所有勾选可只标记本批。";

    private async Task Advance(Outcome? outcome)
    {
        if (SelectedAccount is not LocalAccount account) return;
        var previous = pending;
        if (running != null || conflict || !scanned || (previous != null) != outcome.HasValue) return;
        var item = list.CheckedItems.Cast<ListViewItem>().FirstOrDefault();
        var source = item?.Tag as Source;
        if (source == null && previous == null) return;
        var live = current.Text;
        var selectedManually = manual;
        await Run(async (cancelToken, report) =>
        {
            var storage = new Storage(report, cancelToken, NativeImport.Busy);
            storage.Check();
            if (!selectedManually && !Discovery.Detect().Equals(live, StringComparison.OrdinalIgnoreCase))
                throw new IOException("现用微信目录有变化，请重新识别。");
            var importer = new NativeImport(account, storage);
            if (importer.Previous() != previous) throw new IOException("当前批次变化，请重新扫描。");
            var label = outcome == Outcome.Imported ? "已导入" : "未识别，跳过";
            var message = previous == null ? "" : $"本批：{previous.SourcePath}\n标记为「{label}」，工作目录将改名保留，不会删除。\n\n";
            var retry = source == null ? null : results.GetValueOrDefault(source.Path);
            if (retry != null)
            {
                var last = retry.Outcome == Outcome.Imported ? "已导入" : "未识别 / 已跳过";
                message += $"重复导入：上次标记为「{last}」。将新建一份工作副本，保留原批次。微信可能产生重复消息。\n\n";
            }
            message += source == null ? "没有勾选下一份，只记录本次结果。确定吗？" :
                $"下一份：{source.Path}\n{source.Detail}\n\n仅准备这一份旧库，不备份现用记录。微信登录后可能自动导入，不能保证追加、去重或回退。\n\n确认来源属于本人账号 {account.Id} 并继续？";
            if (MessageBox.Show(this, $"导入账号：{account.Id}\n本地目录：{account.Folder}\n\n" + message, "确认操作", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            if (previous != null && outcome is Outcome choice)
            {
                bool ConfirmSkip(string[] databases) => Invoke(() =>
                {
                    var names = string.Join("\n", databases.Take(6));
                    var next = source == null ? "不会准备下一份。" : $"之后将准备：{source.Path}";
                    var warning = $"工作副本中有 {databases.Length} 个数据库和对应日志发生变化：\n{names}\n\n" +
                        "原始消息库与准备时一致，但无法判断微信是否已导入。若微信仍在加载或消息有缺失，请选“否”。\n\n" +
                        $"选“是”将改名保留整个工作副本，标记为未识别，不会撤销微信中的消息。{next}\n\n确认跳过本批？";
                    return MessageBox.Show(this, warning, "保留变化并跳过？", MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
                });
                await Task.Run(() => importer.Finish(previous, choice, ConfirmSkip));
                results[previous.SourcePath] = new BatchResult(previous.Id, previous.Attempt, choice);
                pending = null;
                foreach (ListViewItem row in list.Items) SetRow(row);
                status.Text = $"本批已标记「{label}」，工作目录已保留。没有其他勾选项。";
            }
            if (source == null || item == null) return;
            pending = await Task.Run(() => importer.Submit(source, retry));
            item.Checked = false;
            SetRow(item);
            item.EnsureVisible();
            status.Text = $"本批已就位，尚未确认导入。请登录 {account.Id} 检查。\n核对后退出微信，再点击“已导入”或“未识别，跳过”。";
        });
    }
}
