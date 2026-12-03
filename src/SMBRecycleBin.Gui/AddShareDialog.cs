using System.Threading;

namespace SMBRecycleBin.Gui;

/// <summary>
/// 自定义添加共享对话框 — TableLayoutPanel 固定行高 + 扁平风格
/// </summary>
public sealed partial class AddShareDialog : Form
{
    private TextBox _pathBox = null!;
    private TextBox _nameBox = null!;
    private Label _shadowLabel = null!;
    private Label _recycleLabel = null!;

    public string ShareRoot => _pathBox.Text.Trim();
    public string ShareName => _nameBox.Text.Trim();

    public AddShareDialog()
    {
        // 与主窗口一致的配色
        var cPrimary = Color.FromArgb(74, 144, 217);
        var cText = Color.FromArgb(44, 62, 80);
        var cTextMuted = Color.FromArgb(127, 140, 141);
        var cBorder = Color.FromArgb(225, 229, 235);
        var cSurface = Color.White;
        var cBg = Color.FromArgb(247, 248, 252);

        Text = "添加共享目录";
        ClientSize = new Size(640, 365);
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        Font = new Font("Microsoft YaHei UI", 9F);
        BackColor = cBg;

        var btnFont = new Font("Microsoft YaHei UI", 10F);

        // 根据文字精确测量按钮宽度 — 杜绝任何截断
        Size BtnSize(string text, int extraWidth = 0, int height = 36)
        {
            var sz = TextRenderer.MeasureText(text, btnFont);
            return new Size(sz.Width + 24 + extraWidth, height);
        }

        void FlatBtn(Button btn, Color bg, Color fg, Color? hoverBg = null)
        {
            btn.FlatStyle = FlatStyle.Flat;
            btn.BackColor = bg;
            btn.ForeColor = fg;
            btn.FlatAppearance.BorderSize = 0;
            btn.FlatAppearance.MouseOverBackColor = hoverBg ?? ControlPaint.Light(bg, 0.2f);
            btn.FlatAppearance.MouseDownBackColor = ControlPaint.Dark(btn.FlatAppearance.MouseOverBackColor, 0.1f);
            btn.UseVisualStyleBackColor = false;
            btn.Cursor = Cursors.Hand;
            btn.Font = btnFont;
        }

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            BackColor = cBg
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120F));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 0F));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 48F));   // 路径标签
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 36F));   // 路径输入
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 12F));   // 间距
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 48F));   // 名称标签
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 36F));   // 名称输入
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 12F));   // 间距
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 26F));   // 预览标题
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 24F));   // 阴影路径
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 24F));   // 回收站路径
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 8F));    // 间距
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 48F));   // 按钮栏

        // Row 0: 路径标签
        var pathLabel = new Label { Text = "共享目录路径 (该目录应已通过 SMB 共享):", AutoSize = true, Padding = new Padding(16, 14, 0, 0), ForeColor = cText, Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold) };
        root.Controls.Add(pathLabel, 0, 0);
        root.SetColumnSpan(pathLabel, 3);

        // Row 1: 路径输入 + 浏览按钮
        _pathBox = new TextBox { Dock = DockStyle.Fill, Margin = new Padding(16, 0, 8, 0), Font = new Font("Microsoft YaHei UI", 10F) };
        root.Controls.Add(_pathBox, 0, 1);

        var browseBtn = new Button { Text = "浏览...", Size = BtnSize("浏览...", extraWidth: 8), Margin = new Padding(0, 0, 16, 0), Dock = DockStyle.Fill };
        browseBtn.Click += (_, _) =>
        {
            try
            {
                string? result = null;
                var done = new ManualResetEventSlim();
                var t = new Thread(() =>
                {
                    try
                    {
                        using var dlg = new FolderBrowserDialog { Description = "选择 SMB 共享目录", ShowNewFolderButton = false, InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop) };
                        if (dlg.ShowDialog() == DialogResult.OK && !string.IsNullOrEmpty(dlg.SelectedPath)) result = dlg.SelectedPath;
                    }
                    catch { }
                    finally { done.Set(); }
                });
                t.SetApartmentState(ApartmentState.STA); t.Start();
                if (done.Wait(TimeSpan.FromMinutes(2)) && result != null) _pathBox.Text = result;
                else if (!done.IsSet) MessageBox.Show("文件夹选择时间过长，已被取消。请手动输入或粘贴路径。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex) { MessageBox.Show($"浏览失败: {ex.Message}\n\n请手动输入路径。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        FlatBtn(browseBtn, cSurface, cPrimary, Color.FromArgb(235, 244, 255));
        root.Controls.Add(browseBtn, 1, 1);

        // Row 3: 名称标签
        var nameLabel = new Label { Text = "共享名称:", AutoSize = true, Padding = new Padding(16, 14, 0, 0), ForeColor = cText, Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold) };
        root.Controls.Add(nameLabel, 0, 3);
        root.SetColumnSpan(nameLabel, 3);

        // Row 4: 名称输入
        _nameBox = new TextBox { Dock = DockStyle.Fill, Margin = new Padding(16, 0, 16, 0), Font = new Font("Microsoft YaHei UI", 10F) };
        _nameBox.TextChanged += (_, _) => { if (string.IsNullOrWhiteSpace(_pathBox.Text)) return; UpdatePreview(); };
        root.Controls.Add(_nameBox, 0, 4);
        root.SetColumnSpan(_nameBox, 3);

        // Row 6: 预览标题
        var previewLabel = new Label { Text = "自动生成的子目录:", AutoSize = true, Padding = new Padding(16, 4, 0, 0), ForeColor = cTextMuted, Font = new Font("Microsoft YaHei UI", 9F) };
        root.Controls.Add(previewLabel, 0, 6);
        root.SetColumnSpan(previewLabel, 3);

        // Row 7-8: 阴影/回收站路径
        _shadowLabel = new Label { AutoSize = true, Padding = new Padding(24, 0, 0, 0), ForeColor = cTextMuted, Font = new Font("Consolas", 9F) };
        root.Controls.Add(_shadowLabel, 0, 7);
        root.SetColumnSpan(_shadowLabel, 3);

        _recycleLabel = new Label { AutoSize = true, Padding = new Padding(24, 0, 0, 0), ForeColor = cTextMuted, Font = new Font("Consolas", 9F) };
        root.Controls.Add(_recycleLabel, 0, 8);
        root.SetColumnSpan(_recycleLabel, 3);

        _pathBox.TextChanged += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_pathBox.Text)) { _shadowLabel.Text = ""; _recycleLabel.Text = ""; _nameBox.Text = ""; return; }
            if (string.IsNullOrWhiteSpace(_nameBox.Text))
            {
                var autoName = Path.GetFileName(_pathBox.Text.Trim().TrimEnd(Path.DirectorySeparatorChar));
                if (!string.IsNullOrEmpty(autoName)) _nameBox.Text = autoName + "共享";
            }
            UpdatePreview();
        };

        // Row 10: 按钮栏 (白底 + 上边框)
        var btnPanel = new Panel { Dock = DockStyle.Fill, BackColor = cSurface };
        var btnBorder = new Panel { Dock = DockStyle.Top, Height = 1, BackColor = cBorder };
        btnPanel.Controls.Add(btnBorder);

        var cancelBtn = new Button { Text = "取消", Size = BtnSize("取消") };
        cancelBtn.Location = new Point(btnPanel.Width - 230, 6);
        cancelBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        cancelBtn.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        FlatBtn(cancelBtn, cSurface, cText, Color.FromArgb(235, 240, 245));

        var okBtn = new Button { Text = "确定", Size = BtnSize("确定") };
        okBtn.Location = new Point(btnPanel.Width - 110, 6);
        okBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        okBtn.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_pathBox.Text)) { MessageBox.Show("请输入共享目录路径。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            if (!Directory.Exists(_pathBox.Text.Trim()))
            {
                if (MessageBox.Show($"目录不存在:\n{_pathBox.Text.Trim()}\n\n是否仍然添加？(服务启动后会跳过不存在的目录)", "目录不存在", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            }
            DialogResult = DialogResult.OK; Close();
        };
        FlatBtn(okBtn, cPrimary, Color.White);

        btnPanel.Controls.Add(okBtn);
        btnPanel.Controls.Add(cancelBtn);
        root.Controls.Add(btnPanel, 0, 10);
        root.SetColumnSpan(btnPanel, 3);

        Controls.Add(root);
        AcceptButton = okBtn;
        CancelButton = cancelBtn;
    }

    private void UpdatePreview()
    {
        var shareRoot = _pathBox.Text.Trim();
        var rootDrive = Path.GetPathRoot(shareRoot);
        if (string.IsNullOrEmpty(rootDrive)) { _shadowLabel.Text = "(路径格式不正确)"; _recycleLabel.Text = ""; return; }
        var dirName = string.IsNullOrWhiteSpace(_nameBox.Text) ? Path.GetFileName(shareRoot.TrimEnd(Path.DirectorySeparatorChar)) : _nameBox.Text.Replace("共享", "");
        if (string.IsNullOrEmpty(dirName)) dirName = "共享";
        _shadowLabel.Text = $"ShadowIndex:  {Path.Combine(rootDrive, "ShadowIndex", dirName)}";
        _recycleLabel.Text = $"RecycleBin:    {Path.Combine(rootDrive, "RecycleBin", dirName)}";
    }
}
