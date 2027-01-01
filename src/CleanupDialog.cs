namespace WeChatMerge;

internal sealed class CleanupDialog : Form
{
    private readonly ListView list = new()
    {
        Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, CheckBoxes = true, MultiSelect = false,
        ShowItemToolTips = true, HeaderStyle = ColumnHeaderStyle.Nonclickable, HideSelection = false
    };
    private readonly Label total = new() { AutoSize = true, Margin = new Padding(10, 12, 0, 0) };
    private readonly Button proceed = new() { Text = "核对清单", Width = 120, Height = 36, Enabled = false };
    private readonly Button select = new() { Text = "勾选副本和空目录", Width = 160, Height = 36 };
    private readonly CheckBox reviewed = new() { Text = "已核对清单及删除风险", AutoSize = true, Visible = false, Margin = new Padding(6, 10, 6, 0) };
    private readonly Button cancel = new() { Text = "取消", Width = 90, Height = 36, DialogResult = DialogResult.Cancel };
    private readonly TextBox detail = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, BorderStyle = BorderStyle.None };
    private readonly Label instructions = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
    public CleanupItem[] Selected { get; private set; } = [];

    public CleanupDialog(List<CleanupItem> items, string accountId)
    {
        Text = "清理临时目录和旧版备份 · " + accountId;
        Font = new Font("Microsoft YaHei UI", 10);
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(990, 620);
        MinimumSize = new Size(780, 480);
        CancelButton = cancel;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(16) };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 62));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 62));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false };
        actions.Controls.AddRange([cancel, proceed, select, reviewed, total]);
        layout.Controls.Add(instructions, 0, 0);
        layout.Controls.Add(list, 0, 1);
        layout.Controls.Add(detail, 0, 2);
        layout.Controls.Add(actions, 0, 3);
        Controls.Add(layout);
        list.Columns.Add("类型", 135);
        list.Columns.Add("大小", 112);
        list.Columns.Add("完整目录路径", 680);
        var pathWidth = items.Max(item => TextRenderer.MeasureText(item.Path, Font).Width) + 16;
        list.Resize += (_, _) => list.Columns[2].Width = Math.Max(pathWidth, list.ClientSize.Width - 250);
        instructions.Text = "只清理助手创建的目录，不清理现用微信和历史原件。已导入、已跳过的标记会保留。\n默认不选。旧版备份可能是唯一的恢复副本，需单独勾选。点击行查看来源或保护原因。";
        detail.Text = "请先核对微信中的消息和附件。清理前需完全退出微信。";
        list.ItemCheck += (_, args) =>
        {
            if (((CleanupItem)list.Items[args.Index].Tag!).Error != null) args.NewValue = CheckState.Unchecked;
            if (IsHandleCreated) BeginInvoke(UpdateTotal);
        };
        list.SelectedIndexChanged += (_, _) =>
        {
            if (list.SelectedItems.Count == 0) return;
            var item = (CleanupItem)list.SelectedItems[0].Tag!;
            detail.Text = item.Path + "\r\n" + (item.Error ?? (item.Backup ? "旧版备份：删除后可能无法恢复导入前的记录。" :
                item.Receipt == null ? "空目录" : "保留的历史原件：" + item.Receipt.SourcePath));
        };
        select.Click += (_, _) =>
        {
            foreach (ListViewItem row in list.Items)
                if (row.Tag is CleanupItem { Backup: false, Error: null }) row.Checked = true;
        };
        reviewed.CheckedChanged += (_, _) => UpdateTotal();
        proceed.Click += (_, _) =>
        {
            if (Selected.Length == 0)
            {
                Selected = Checked();
                if (Selected.Length == 0) return;
                list.CheckBoxes = false;
                ShowItems(Selected);
                select.Visible = false;
                reviewed.Visible = true;
                proceed.Text = "确认清理";
                Text = "确认即将清理的目录 · " + accountId;
                instructions.ForeColor = Color.Firebrick;
                instructions.Text = "以下是即将清理的全部目录及其内容。将请求 Windows 移入回收站，过大的目录可能被永久删除。\n" +
                    (Selected.Any(item => item.Backup) ? "包含旧版备份，删除后可能无法恢复导入前的数据！" : "不包含旧版备份。") +
                    "如有疑问请取消。";
                detail.Text = "只处理清单里的目录。取消不会更改任何文件。";
                UpdateTotal();
                cancel.Focus();
                return;
            }
            if (NativeImport.Busy())
            {
                MessageBox.Show(this, "请从托盘完全退出微信和旧版迁移助手，再点“确认清理”。", Text);
                return;
            }
            DialogResult = DialogResult.OK;
        };
        ShowItems(items);
        UpdateTotal();
    }

    private void ShowItems(IEnumerable<CleanupItem> items)
    {
        list.BeginUpdate();
        list.Items.Clear();
        foreach (var item in items)
            list.Items.Add(new ListViewItem([item.Kind, item.Error == null ? CleanupItem.Size(item.Bytes) : "不可选", item.Path])
            {
                Tag = item, ToolTipText = item.Error ?? item.Path,
                ForeColor = item.Error != null ? Color.Gray : item.Backup ? Color.Firebrick : Color.FromArgb(27, 49, 63)
            });
        list.EndUpdate();
    }

    private CleanupItem[] Checked() => list.CheckedItems.Cast<ListViewItem>().Select(row => (CleanupItem)row.Tag!).ToArray();

    private void UpdateTotal()
    {
        var chosen = Selected.Length == 0 ? Checked() : Selected;
        total.Text = $"共 {chosen.Length} 项 · {CleanupItem.Size(chosen.Sum(item => item.Bytes))}";
        proceed.Enabled = chosen.Length > 0 && (Selected.Length == 0 || reviewed.Checked);
    }
}
