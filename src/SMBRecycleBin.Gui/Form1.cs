using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

// 配置模型与 Service 共用同一份定义:
// 原来 GUI 内部有一份独立的 GuiShareConfig, 两边字段靠人工同步。
// Service 侧新增字段后, GUI 一保存就会把那个字段静默抹掉 —— 这类问题排查极费时。
using GuiShareConfig = SMBRecycleBin.Service.Models.ShareConfig;

namespace SMBRecycleBin.Gui;

public partial class Form1 : Form
{
    // --- 内部模型 ---

    // 配置文件的结构与读写迁移统一在 ConfigStore 里(v2.50),
    // 原来这里有一份 AppConfig, 保存时会把整个 appsettings.json 覆盖成只剩 Shares。

    private sealed class SyncStatus
    {
        [JsonPropertyName("phase")]
        public string Phase { get; set; } = "idle";
        [JsonPropertyName("shareName")]
        public string ShareName { get; set; } = "";
        [JsonPropertyName("current")]
        public int Current { get; set; }
        [JsonPropertyName("total")]
        public int Total { get; set; }
        [JsonPropertyName("percent")]
        public double Percent { get; set; }
        [JsonPropertyName("elapsed")]
        public string Elapsed { get; set; } = "";
        [JsonPropertyName("errors")]
        public int Errors { get; set; }
    }

    // --- 状态 ---
    private List<GuiShareConfig> _shares = [];
    private GuiShareConfig? _selectedShare;

    // 主题色 (提成字段, 因为服务控制按钮需要在运行时按状态切换配色)
    private static readonly Color ColorPrimary = Color.FromArgb(74, 144, 217);
    private static readonly Color ColorSuccess = Color.FromArgb(46, 184, 92);
    private static readonly Color ColorWarning = Color.FromArgb(243, 156, 18);
    private static readonly Color ColorDanger = Color.FromArgb(231, 76, 60);
    private static readonly Color DisabledButtonBg = Color.FromArgb(203, 210, 217);
    private static readonly Color DisabledButtonFg = Color.FromArgb(246, 248, 250);

    // 状态标签配色: 三者的亮度刻意靠拢, 否则亮色状态("已启用"的绿)会显得比灰色("未安装")
    // 字号更大, 视觉上像两套字体。
    private static readonly Color StateNeutral = Color.FromArgb(110, 118, 128);   // 未安装/未知
    private static readonly Color StateSuccess = Color.FromArgb(39, 174, 96);     // 运行中/已启用
    private static readonly Color StateWarning = Color.FromArgb(230, 126, 34);    // 已停止/未启用
    private static readonly Color StatePending = Color.FromArgb(211, 84, 0);      // 切换中

    // 新建共享时的默认排除项。
    // 注意: Service 侧 ShareConfig 的默认值是空数组(服务不知道业务偏好),
    // GUI 负责给出实用默认值, 否则临时文件/缩略图库也会被建链, 白白撑大影子目录。
    private static readonly string[] DefaultExcludePatterns =
        ["~$*", "*.tmp", "*.temp", "Thumbs.db", "desktop.ini", "*.lock"];

    private static readonly string[] DefaultExcludeDirectories =
        ["$RECYCLE.BIN", "System Volume Information", ".ShadowIndex"];

    private bool _isSyncing;

    // --- SQLite 索引 ---
    private RecycleIndex _index = null!;
    private Dictionary<int, RecycleItem> _rowCache = [];
    private int _totalCount;
    private long _totalSize;

    // --- 搜索关键词(仅在 Enter/刷新时提交, 避免输入中途导致行数据与计数不一致) ---
    private string? _committedSearch;

    // --- UI 控件 ---
    private Panel _leftPanel = null!;
    private Panel _rightPanel = null!;
    private ListBox _shareListBox = null!;
    private DataGridView _grid = null!;
    private Label _statusLabel = null!;
    private Label _serviceLabel = null!;
    private Button _startSvcBtn = null!;
    private Button _stopSvcBtn = null!;
    private Button _installSvcBtn = null!;
    private Button _uninstallSvcBtn = null!;
    private Button _longPathBtn = null!;
    private Label _longPathLabel = null!;
    private Button _logDirBtn = null!;

    /// <summary>服务处于 PENDING 时的自动重试次数(避免卡死在"正在启动")</summary>
    private int _pendingRetries;

    // --- 日期筛选 ---
    private ComboBox _dateCombo = null!;
    private DateTime? _filterFrom = DateTime.Today;
    private DateTime? _filterTo = DateTime.Today;

    // --- 搜索 ---
    private TextBox _searchBox = null!;

    // --- 同步进度 ---
    private Panel _progressPanel = null!;
    private ProgressBar _progressBar = null!;
    private Label _progressLabel = null!;
    private System.Windows.Forms.Timer _progressTimer = null!;
    private bool _hideScheduled;

    private static string SyncStatusPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SMBRecycleBin", "sync_status.json");

    private static string ConfigPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SMBRecycleBin", "appsettings.json");

    private static string IndexDbPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SMBRecycleBin", "recycle_index.db");

    private static string LogDirPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SMBRecycleBin", "logs");

    // 命名事件: 与服务端约定的热加载信号
    private const string ReloadEventName = @"Local\SMBRecycleBin_ConfigReload";

    public Form1()
    {
        // 版本号从程序集读(csproj 的 InformationalVersion), 不再和 Service 各写一遍
        Text = $"SMB 共享回收站管理器 v{SMBRecycleBin.Service.ServiceRunner.Version}";
        Size = new Size(1520, 760);
        MinimumSize = new Size(1400, 600);
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Microsoft YaHei UI", 9F);

        // 应用图标 — 代码绘制（无外部资源）
        try { Icon = GenerateAppIcon(); }
        catch { /* 忽略 */ }

        // SQLite 索引(缓存层, 文件系统才是真相源)
        _index = new RecycleIndex(IndexDbPath);
        FormClosed += (_, _) => _index.Dispose();

        InitializeUI();
        LoadConfig();
        CheckServiceStatus();
        CheckLongPathStatus();

        // 同步进度轮询 (每秒检查一次)
        _progressTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _progressTimer.Tick += OnSyncProgressTick;
        _progressTimer.Start();

        // 非管理员启动时友好提示
        if (!IsAdministrator())
        {
            _serviceLabel.Text = "服务: 请以管理员身份运行";
            _serviceLabel.ForeColor = StateWarning;
            var tip = new Label
            {
                Text = "💡 以管理员运行可安装/启停服务。关闭后右键 GUI 图标 → 以管理员身份运行。",
                Left = 10, Top = 0, Width = 550,
                ForeColor = Color.DimGray, Font = new Font("Microsoft YaHei UI", 9F),
                Dock = DockStyle.Fill
            };
            var tipPanel = new Panel { Dock = DockStyle.Bottom, Height = 28, Padding = new Padding(10) };
            tipPanel.Controls.Add(tip);
            Controls.Add(tipPanel);
        }
    }

    #region === UI 构建 ===

    private void InitializeUI()
    {
        // ===== 扁平配色 =====
        var cBg = Color.FromArgb(247, 248, 252);         // 浅灰蓝背景
        var cSurface = Color.White;                       // 面板白底
        var cPrimary = ColorPrimary;                      // 主按钮蓝
        var cSuccess = ColorSuccess;                      // 运行/安装 绿色
        var cWarning = ColorWarning;                      // 停止 橙色
        var cDanger = ColorDanger;                        // 删除/卸载 红色
        var cText = Color.FromArgb(44, 62, 80);           // 深灰蓝文字
        var cTextMuted = Color.FromArgb(127, 140, 141);   // 次要文字
        var cBorder = Color.FromArgb(225, 229, 235);      // 边框
        var cHeaderBg = Color.FromArgb(52, 73, 94);       // 表头深蓝灰

        BackColor = cBg;

        // 按钮字体（所有按钮统一）
        var btnFont = new Font("Microsoft YaHei UI", 10F, FontStyle.Regular);
        var btnFontBold = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold);

        // 关键: 根据文字实际测量所需宽度,加上 padding 后设置按钮 Width
        // 杜绝任何 DPI/字体度量差异导致的截断
        Size BtnSize(string text, Font font, int extraWidth = 0, int height = 36)
        {
            var sz = TextRenderer.MeasureText(text, font);
            // 中文每个字 12-14px 视觉宽度 @ 10pt, 实测再多给些余量
            int w = sz.Width + 24 + extraWidth;  // 24 = 按钮内边距 (左+右 各 12)
            return new Size(w, height);
        }

        // 统一扁平按钮样式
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

        // === 顶部: 服务控制栏 ===
        var topPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 60,
            ColumnCount = 13,
            RowCount = 1,
            Padding = new Padding(16, 12, 16, 12),
            BackColor = cSurface
        };
        for (int i = 0; i < 13; i++) topPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var svcTitle = new Label
        {
            Text = "后台服务:", AutoSize = true,
            Font = new Font("Microsoft YaHei UI", 11F, FontStyle.Bold),
            ForeColor = cText, TextAlign = ContentAlignment.MiddleLeft,
            Margin = new Padding(0, 0, 16, 0)
        };

        _installSvcBtn = new Button { Text = "安装服务", Size = BtnSize("安装服务", btnFont), Margin = new Padding(0, 0, 8, 0), AutoSize = false };
        _installSvcBtn.Click += (_, _) => InstallService(); _installSvcBtn.Visible = false;
        FlatBtn(_installSvcBtn, cSuccess, Color.White);

        _uninstallSvcBtn = new Button { Text = "卸载服务", Size = BtnSize("卸载服务", btnFont), Margin = new Padding(0, 0, 8, 0), AutoSize = false };
        _uninstallSvcBtn.Click += (_, _) => UninstallService(); _uninstallSvcBtn.Visible = false;
        FlatBtn(_uninstallSvcBtn, cDanger, Color.White);

        // 宽度按最长的文案("已启动")算, 避免运行中切换文字时被截断
        _startSvcBtn = new Button { Text = "启动", Size = BtnSize("已启动", btnFont), Margin = new Padding(0, 0, 8, 0), AutoSize = false };
        _startSvcBtn.Click += (_, _) => StartService(); _startSvcBtn.Enabled = false;
        FlatBtn(_startSvcBtn, cPrimary, Color.White);

        _stopSvcBtn = new Button { Text = "停止", Size = BtnSize("停止", btnFont), Margin = new Padding(0, 0, 8, 0), AutoSize = false };
        _stopSvcBtn.Click += (_, _) => StopService(); _stopSvcBtn.Enabled = false;
        FlatBtn(_stopSvcBtn, cWarning, Color.White);

        var divider = new Label { Text = "", AutoSize = false, Width = 1, Height = 36, BackColor = cBorder, Margin = new Padding(6, 0, 14, 0) };

        _serviceLabel = new Label { Text = "服务: 检测中...", AutoSize = true, ForeColor = cTextMuted, Font = new Font("Microsoft YaHei UI", 10F), TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(0, 0, 12, 0) };

        var checkBtn = new Button { Text = "刷新状态", Size = BtnSize("刷新状态", btnFont), Margin = new Padding(0, 0, 0, 0), AutoSize = false };
        checkBtn.Click += (_, _) => CheckServiceStatus();
        FlatBtn(checkBtn, cSurface, cPrimary, Color.FromArgb(235, 244, 255));

        var divider2 = new Label { Text = "", AutoSize = false, Width = 1, Height = 36, BackColor = cBorder, Margin = new Padding(12, 0, 14, 0) };

        _longPathLabel = new Label { Text = "长路径: 检测中...", AutoSize = true, ForeColor = cTextMuted, Font = new Font("Microsoft YaHei UI", 10F), TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(0, 0, 8, 0) };

        _longPathBtn = new Button { Text = "一键启用", Size = BtnSize("一键启用", btnFont), Margin = new Padding(0, 0, 0, 0), AutoSize = false };
        _longPathBtn.Click += (_, _) => ToggleLongPath();
        FlatBtn(_longPathBtn, cSuccess, Color.White);

        var divider3 = new Label { Text = "", AutoSize = false, Width = 1, Height = 36, BackColor = cBorder, Margin = new Padding(12, 0, 14, 0) };

        _logDirBtn = new Button { Text = "日志目录", Size = BtnSize("日志目录", btnFont), Margin = new Padding(0, 0, 0, 0), AutoSize = false };
        _logDirBtn.Click += (_, _) => OpenLogFolder();
        FlatBtn(_logDirBtn, cSurface, cText, cBg);

        topPanel.Controls.Add(svcTitle, 0, 0);
        topPanel.Controls.Add(_installSvcBtn, 1, 0);
        topPanel.Controls.Add(_uninstallSvcBtn, 2, 0);
        topPanel.Controls.Add(_startSvcBtn, 3, 0);
        topPanel.Controls.Add(_stopSvcBtn, 4, 0);
        topPanel.Controls.Add(divider, 5, 0);
        topPanel.Controls.Add(_serviceLabel, 6, 0);
        topPanel.Controls.Add(checkBtn, 7, 0);
        topPanel.Controls.Add(divider2, 8, 0);
        topPanel.Controls.Add(_longPathLabel, 9, 0);
        topPanel.Controls.Add(_longPathBtn, 10, 0);
        topPanel.Controls.Add(divider3, 11, 0);
        topPanel.Controls.Add(_logDirBtn, 12, 0);

        // 顶部栏内的标签统一垂直居中。
        // TableLayoutPanel 里 Label 默认 Anchor=Top|Left, AutoSize 后文字贴着单元格顶部,
        // 而 36px 高的按钮是文字垂直居中 —— 两者的文字中心差 7~8px, 看上去就是"上下不齐"。
        foreach (Control c in topPanel.Controls)
        {
            if (c is Label)
                c.Anchor = AnchorStyles.Left;
        }

        var topBorder = new Panel { Dock = DockStyle.Top, Height = 1, BackColor = cBorder };

        // === 左侧面板（绝对定位，简单可靠）===
        _leftPanel = new Panel { Dock = DockStyle.Left, Width = 420, BackColor = cSurface };

        var leftTitle = new Label { Text = "共享目录", Left = 12, Top = 10, Width = 390, Height = 30, Font = new Font("Microsoft YaHei UI", 11F, FontStyle.Bold), ForeColor = cText };

        _shareListBox = new ListBox
        {
            Left = 8,
            Top = leftTitle.Bottom + 4,
            Width = 400,
            Height = 480,
            BorderStyle = BorderStyle.FixedSingle,
            ForeColor = cText,
            Font = new Font("Microsoft YaHei UI", 9.5F)
        };
        _shareListBox.SelectedIndexChanged += OnShareSelected;

        var addBtn = new Button { Text = "+ 添加共享", Location = new Point(8, _shareListBox.Bottom + 8), Size = BtnSize("+ 添加共享", btnFontBold), AutoSize = false };
        addBtn.Click += OnAddShare;
        FlatBtn(addBtn, cPrimary, Color.White);
        addBtn.Font = btnFontBold;

        var removeBtn = new Button { Text = "- 删除共享", Location = new Point(addBtn.Right + 8, _shareListBox.Bottom + 8), Size = BtnSize("- 删除共享", btnFont), AutoSize = false };
        removeBtn.Click += OnRemoveShare;
        FlatBtn(removeBtn, cSurface, cDanger, Color.FromArgb(253, 235, 235));

        _leftPanel.Controls.AddRange(new Control[] { leftTitle, _shareListBox, addBtn, removeBtn });

        // 左侧右边框
        var leftBorder = new Panel { Dock = DockStyle.Left, Width = 1, BackColor = cBorder };

        // === 右侧内容 ===
        _rightPanel = new Panel { Dock = DockStyle.Fill, BackColor = cBg };

        // === 工具栏（带框容器，内部控件自然宽度） ===
        var toolbarBox = new Panel { Dock = DockStyle.Top, Height = 52, BackColor = Color.FromArgb(248, 249, 250), Padding = new Padding(12, 8, 12, 8) };
        var rightToolbar = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, BackColor = Color.Transparent, WrapContents = true };

        // 统一高度
        const int btnH = 36;

        var refreshBtn = new Button { Text = "刷新", Size = BtnSize("刷新", btnFont, 0, btnH), AutoSize = false, Margin = new Padding(0, 0, 8, 0) };
        refreshBtn.Click += (_, _) => RefreshCurrent();
        FlatBtn(refreshBtn, cPrimary, Color.White);

        var restoreBtn = new Button { Text = "恢复选中", Size = BtnSize("恢复选中", btnFont, 0, btnH), AutoSize = false, Margin = new Padding(0, 0, 8, 0) };
        restoreBtn.Click += (_, _) => RestoreSelected();
        FlatBtn(restoreBtn, cSurface, cText, cBg);

        var restoreAllBtn = new Button { Text = "全部恢复", Size = BtnSize("全部恢复", btnFont, 0, btnH), AutoSize = false, Margin = new Padding(0, 0, 8, 0) };
        restoreAllBtn.Click += (_, _) => RestoreAll();
        FlatBtn(restoreAllBtn, cSurface, cText, cBg);

        var emptyBtn = new Button { Text = "清空回收站", Size = BtnSize("清空回收站", btnFont, 0, btnH), AutoSize = false, Margin = new Padding(0, 0, 8, 0) };
        emptyBtn.Click += (_, _) => EmptyBin();
        FlatBtn(emptyBtn, cSurface, cDanger, Color.FromArgb(253, 235, 235));

        var openFolderBtn = new Button { Text = "打开目录", Size = BtnSize("打开目录", btnFont, 0, btnH), AutoSize = false, Margin = new Padding(0, 0, 0, 0) };
        openFolderBtn.Click += (_, _) => OpenRecycleFolder();
        FlatBtn(openFolderBtn, cSurface, cText, cBg);

        // 分隔线
        var sep1 = new Label { Text = "", Size = new Size(1, btnH), BackColor = cBorder, Margin = new Padding(10, 0, 10, 0) };

        // 日期筛选 — 自然宽度，文字不截断
        var dateLabel = new Label { Text = "日期:", AutoSize = true, ForeColor = cText, Font = btnFont, Margin = new Padding(0, 0, 4, 0), TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(0, 7, 0, 0) };
        _dateCombo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Font = btnFont,
            Width = 100,
            Height = btnH,
            Margin = new Padding(0, 0, 0, 0),
            FlatStyle = FlatStyle.Flat
        };
        _dateCombo.Items.AddRange(new object[] { "今天", "昨天", "最近3天", "最近7天", "全部" });
        _dateCombo.SelectedIndex = 0;
        _dateCombo.SelectedIndexChanged += OnDateFilterChanged;

        // 分隔线
        var sep2 = new Label { Text = "", Size = new Size(1, btnH), BackColor = cBorder, Margin = new Padding(10, 0, 10, 0) };

        // 搜索框 — 自然宽度标签
        var searchLabel = new Label { Text = "搜索:", AutoSize = true, ForeColor = cText, Font = btnFont, Margin = new Padding(0, 0, 4, 0), TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(0, 7, 0, 0) };
        _searchBox = new TextBox
        {
            Width = 150,
            Height = btnH,
            Font = btnFont,
            Margin = new Padding(0, 0, 0, 0),
            BorderStyle = BorderStyle.FixedSingle
        };
        _searchBox.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) InvalidateAndReload(); };

        // 所有控件加入工具栏
        rightToolbar.Controls.AddRange(new Control[] {
            refreshBtn, restoreBtn, restoreAllBtn, emptyBtn, openFolderBtn,
            sep1, dateLabel, _dateCombo,
            sep2, searchLabel, _searchBox
        });
        toolbarBox.Controls.Add(rightToolbar);

        // DataGridView — 扁平表头 + 交替行 + 虚拟模式(无限行数)
        _grid = new DataGridView
        {
            Dock = DockStyle.Fill,
            ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
            // 禁用行高/列宽手动调整,防止选文件时误触拖动分隔线导致行/列忽大忽小
            AllowUserToResizeRows = false, AllowUserToResizeColumns = false,
            AllowUserToOrderColumns = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            VirtualMode = true,
            MultiSelect = true, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            BackgroundColor = cBg, BorderStyle = BorderStyle.None, RowHeadersVisible = false,
            ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle { BackColor = cHeaderBg, ForeColor = Color.White, Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold), Alignment = DataGridViewContentAlignment.MiddleLeft, Padding = new Padding(10, 0, 10, 0) },
            DefaultCellStyle = new DataGridViewCellStyle { BackColor = cSurface, ForeColor = cText, Font = new Font("Microsoft YaHei UI", 10F), SelectionBackColor = Color.FromArgb(220, 235, 250), SelectionForeColor = cText, Padding = new Padding(10, 4, 10, 4) },
            AlternatingRowsDefaultCellStyle = new DataGridViewCellStyle { BackColor = Color.FromArgb(248, 249, 252), ForeColor = cText, SelectionBackColor = Color.FromArgb(220, 235, 250), SelectionForeColor = cText },
            GridColor = cBorder, ColumnHeadersHeight = 40, RowTemplate = new DataGridViewRow { Height = 36 },
            EnableHeadersVisualStyles = false, CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
            Margin = new Padding(16, 0, 16, 0)
        };
        _grid.Columns.AddRange(new DataGridViewColumn[] {
            new DataGridViewTextBoxColumn { Name = "OriginalName", HeaderText = "  文件名", FillWeight = 25 },
            new DataGridViewTextBoxColumn { Name = "OriginalPath", HeaderText = "  原始路径", FillWeight = 35 },
            new DataGridViewTextBoxColumn { Name = "DeleteTime", HeaderText = "  删除时间", FillWeight = 20 },
            new DataGridViewTextBoxColumn { Name = "FileSize", HeaderText = "  大小", FillWeight = 10, DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleRight } },
            new DataGridViewTextBoxColumn { Name = "RecyclePath", HeaderText = "回收路径", FillWeight = 10, Visible = false }
        });

        // 右键菜单
        var ctxMenu = new ContextMenuStrip();
        ctxMenu.Items.Add("↩ 恢复选中", null, (_, _) => RestoreSelected());
        ctxMenu.Items.Add("↩ 全部恢复", null, (_, _) => RestoreAll());
        ctxMenu.Items.Add(new ToolStripSeparator());
        ctxMenu.Items.Add("🗑 清空回收站", null, (_, _) => EmptyBin());
        ctxMenu.Items.Add(new ToolStripSeparator());
        ctxMenu.Items.Add("📂 打开回收站目录", null, (_, _) => OpenRecycleFolder());
        _grid.ContextMenuStrip = ctxMenu;

        _grid.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0) RestoreRow(e.RowIndex); };
        _grid.KeyDown += (_, e) => { if (e.KeyCode == Keys.Delete) RestoreSelected(); };
        _grid.CellValueNeeded += OnCellValueNeeded;

        _rightPanel.Controls.Add(_grid);
        _rightPanel.Controls.Add(toolbarBox);

        // === 同步进度条 ===
        _progressPanel = new Panel { Dock = DockStyle.Bottom, Height = 28, BackColor = cBg, Visible = false, Padding = new Padding(16, 4, 16, 4) };
        _progressBar = new ProgressBar { Dock = DockStyle.Fill, Style = ProgressBarStyle.Continuous, Minimum = 0, Maximum = 1000, Height = 18 };
        _progressLabel = new Label { Text = "", AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight, ForeColor = cText, Font = new Font("Microsoft YaHei UI", 8F), Padding = new Padding(0, 0, 8, 0) };

        // 进度条和标签层叠: 进度条在底, 标签在上 (透明背景)
        _progressPanel.Controls.Add(_progressLabel);
        _progressPanel.Controls.Add(_progressBar);
        _progressBar.BringToFront();
        _progressLabel.BringToFront();
        _progressLabel.BackColor = Color.Transparent;

        // === 底部状态栏 ===
        var statusPanel = new Panel { Dock = DockStyle.Bottom, Height = 34, BackColor = cHeaderBg };
        _statusLabel = new Label { Text = "就绪 — 请先选择左侧的共享目录", AutoSize = true, Padding = new Padding(16, 7, 0, 0), ForeColor = Color.FromArgb(189, 195, 199), Font = new Font("Microsoft YaHei UI", 9F) };
        statusPanel.Controls.Add(_statusLabel);

        // 组装
        Controls.Add(_rightPanel);
        Controls.Add(leftBorder);
        Controls.Add(_leftPanel);
        Controls.Add(topPanel);
        Controls.Add(topBorder);
        Controls.Add(_progressPanel);
        Controls.Add(statusPanel);
    }

    #endregion

    #region === 配置读写 ===

    private void LoadConfig()
    {
        try
        {
            if (!File.Exists(ConfigPath))
                ConfigStore.Save(ConfigPath, []);

            // 【v2.50】迁移带版本标记, 只执行一次。
            // 原来是无条件 if (RetentionDays == 30) → 0, 每次启动都跑, 用户设的 30 天留不住。
            var (loaded, migrated) = ConfigStore.Load(ConfigPath);

            if (migrated)
                UpdateStatus("已自动迁移配置: 保留期/文件大小限制改为 0=永久/无限 (此迁移只执行一次)");

            if (loaded.Count == 0)
            {
                _shareListBox.Items.Clear();
                _shares.Clear();
                UpdateStatus("暂无共享目录，请点击「+ 添加共享」");
                return;
            }

            _shares = loaded.Where(s => s.Enabled).ToList();
            _shareListBox.Items.Clear();
            foreach (var s in _shares)
                _shareListBox.Items.Add($"{s.Name}  ({s.ShareRoot})");

            if (_shareListBox.Items.Count > 0)
            {
                // 设 SelectedIndex 会触发 OnShareSelected → SyncAndLoad,
                // 原来在这之后又显式 _selectedShare = _shares[0]; SyncAndLoad();
                // → 启动时白扫一遍索引(大回收站要几十秒)
                _shareListBox.SelectedIndex = 0;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"加载配置失败: {ex.Message}", "配置错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void SaveConfig()
    {
        // 只替换 Shares / ConfigVersion, Monitor 等其它节原样保留
        ConfigStore.Save(ConfigPath, _shares);
    }

    private static void CreateDefaultConfig()
    {
        ConfigStore.Save(ConfigPath, []);
    }

    /// <summary>
    /// 触发命名事件,通知服务端热加载配置
    /// </summary>
    private static void SignalServiceReload()
    {
        try
        {
            using var evt = new EventWaitHandle(false, EventResetMode.AutoReset, ReloadEventName);
            evt.Set();
        }
        catch
        {
            // 非管理员可能无法创建全局事件,忽略即可(用户可手动重启服务)
        }
    }

    #endregion

    #region === 共享管理 ===

    private void OnShareSelected(object? sender, EventArgs e)
    {
        if (_shareListBox.SelectedIndex < 0 || _shareListBox.SelectedIndex >= _shares.Count)
            return;
        _selectedShare = _shares[_shareListBox.SelectedIndex];
        SyncAndLoad();
    }

    private void OnAddShare(object? sender, EventArgs e)
    {
        using var dialog = new AddShareDialog();
        if (dialog.ShowDialog() != DialogResult.OK)
            return;

        var shareRoot = dialog.ShareRoot;
        var shareNameBase = dialog.ShareName.Replace("共享", "");
        if (string.IsNullOrEmpty(shareNameBase)) shareNameBase = Path.GetFileName(shareRoot.TrimEnd(Path.DirectorySeparatorChar));
        if (string.IsNullOrEmpty(shareNameBase)) shareNameBase = "共享";

        var rootDrive = Path.GetPathRoot(shareRoot);
        if (string.IsNullOrEmpty(rootDrive))
        {
            MessageBox.Show("无法确定分区根目录", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        var shareName = shareNameBase + "共享";
        var shadowRoot = Path.Combine(rootDrive, "ShadowIndex", shareNameBase);
        var recycleRoot = Path.Combine(rootDrive, "RecycleBin", shareNameBase);

        // 避免重复同名
        if (_shares.Any(s => s.ShareRoot.Equals(shareRoot, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show($"该目录已在监控列表中:\n{shareRoot}", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        // 自动创建目录
        try
        {
            if (!Directory.Exists(shadowRoot))
                Directory.CreateDirectory(shadowRoot);
            if (!Directory.Exists(recycleRoot))
                Directory.CreateDirectory(recycleRoot);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"创建回收站/影子目录失败:\n{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        var share = new GuiShareConfig
        {
            Name = shareName,
            ShareRoot = shareRoot,
            ShadowRoot = shadowRoot,
            RecycleRoot = recycleRoot,
            ExcludePatterns = DefaultExcludePatterns,
            ExcludeDirectories = DefaultExcludeDirectories,
            Enabled = true
        };

        _shares.Add(share);
        _shareListBox.Items.Add($"{share.Name}  ({share.ShareRoot})");
        SaveConfig();

        _shareListBox.SelectedIndex = _shareListBox.Items.Count - 1;
        UpdateStatus($"已添加共享: {share.Name} → {share.ShareRoot}");
        MessageBox.Show($"共享已添加!\n\n{share.Name}\n监控目录: {share.ShareRoot}\n回收站: {share.RecycleRoot}\n影子目录: {share.ShadowRoot}\n\n服务将自动开始监控(无需重启)。",
            "添加成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void OnRemoveShare(object? sender, EventArgs e)
    {
        if (_shareListBox.SelectedIndex < 0 || _shareListBox.SelectedIndex >= _shares.Count)
        {
            MessageBox.Show("请先在左侧选择要删除的共享。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var share = _shares[_shareListBox.SelectedIndex];
        var result = MessageBox.Show(
            $"确定要停止监控此共享吗?\n\n{share.Name}\n{share.ShareRoot}\n\n(不会删除实际文件和回收站内容)",
            "确认删除", MessageBoxButtons.YesNo, MessageBoxIcon.Question);

        if (result != DialogResult.Yes) return;

        _shares.RemoveAt(_shareListBox.SelectedIndex);
        _shareListBox.Items.RemoveAt(_shareListBox.SelectedIndex);
        SaveConfig();

        if (_shares.Count > 0 && _shareListBox.Items.Count > 0)
            _shareListBox.SelectedIndex = 0;
        else
        {
            _grid.RowCount = 0;
            _rowCache.Clear();
            _selectedShare = null;
        }

        UpdateStatus($"已移除: {share.Name}(回收站/影子目录不受影响)");
    }

    #endregion

    #region === 回收站操作 ===

    private void SyncAndLoad()
    {
        if (_selectedShare == null) return;

        // 索引过程里调了 Application.DoEvents(), 消息泵仍在跑: 用户此刻点左侧另一个共享
        // 就会再次进入本方法, 同一个 SqliteConnection 被嵌套使用(未定义行为)。
        // 用门闩挡住重入, 保证同一时刻只有一个同步在跑。
        if (_isSyncing) return;
        _isSyncing = true;
        try
        {
            SyncAndLoadCore();
        }
        finally
        {
            _isSyncing = false;
        }
    }

    private void SyncAndLoadCore()
    {
        if (_selectedShare == null) return;

        var share = _selectedShare;

        // 同步: 对比磁盘与数据库, 增量更新（大共享时最慢的步骤, 带实时进度）
        _rowCache.Clear();
        var offline = !Directory.Exists(share.RecycleRoot);
        int inserted, deleted;
        if (!offline)
        {
            UpdateStatus($"[{share.Name}] 正在扫描回收站文件列表...");
            Application.DoEvents();

            (inserted, deleted) = _index.SyncFiles(share.RecycleRoot, share.ShareRoot, share.Name,
                onProgress: (current, total) =>
                {
                    if (current % Math.Max(1, total / 20) == 0 || current == total) // ~5% 步进更新 UI
                    {
                        UpdateStatus($"[{share.Name}] 正在索引: {current}/{total} 个文件 ({current * 100 / total}%)");
                        Application.DoEvents();
                    }
                });
        }
        else
        {
            inserted = deleted = 0;
        }

        // 提交当前搜索词(此后 CellValueNeeded / 恢复 / 清空 全部使用此快照, 保持一致)
        _committedSearch = string.IsNullOrWhiteSpace(_searchBox.Text) ? null : _searchBox.Text.Trim();
        var search = _committedSearch;

        // 查询符合条件的总数与总大小(一次查询, 不再各扫一遍)
        var stats = _index.GetStats(share.Name, _filterFrom, _filterTo, search);
        _totalCount = (int)stats.Count;
        _totalSize = stats.TotalSize;

        // 设虚拟行数
        _grid.RowCount = _totalCount;
        if (_totalCount > 0 && _grid.Rows.Count > 0)
            _grid.CurrentCell = _grid.Rows[0].Cells[0];

        // 状态栏
        if (offline)
        {
            UpdateStatus($"[{share.Name}] ⚠ 回收站目录离线: {share.RecycleRoot} — 显示上次索引, {_totalCount} 个文件 (目录恢复后自动重新同步)");
            return;
        }

        var syncInfo = "";
        if (inserted > 0 || deleted > 0)
            syncInfo = $" (新增{inserted}, 移除{deleted})";
        var searchInfo = search != null ? $" 搜索:\"{search}\"" : "";
        var msg = $"[{share.Name}] {_totalCount} 个文件 ({GetFilterDescription()}{searchInfo}), {FormatSize(_totalSize)}{syncInfo}";
        UpdateStatus(msg);
    }

    private void OnCellValueNeeded(object? sender, DataGridViewCellValueEventArgs e)
    {
        if (_selectedShare == null) return;

        if (!_rowCache.TryGetValue(e.RowIndex, out var item))
        {
            item = _index.GetRow(_selectedShare.Name, e.RowIndex, _filterFrom, _filterTo, _committedSearch);
            if (item == null) return;

            // 缓存控制在 200 条 — 比屏幕可见范围大几倍, 滚动流畅
            if (_rowCache.Count > 200)
            {
                // 简单清理: 保留当前行 ±50 范围内的
                var toRemove = _rowCache.Keys
                    .Where(k => Math.Abs(k - e.RowIndex) > 50)
                    .ToList();
                foreach (var k in toRemove) _rowCache.Remove(k);
            }
            _rowCache[e.RowIndex] = item;
        }

        e.Value = e.ColumnIndex switch
        {
            0 => item.OriginalName,
            // 显示完整原始绝对路径(共享根 + 相对路径), 根目录文件不再与文件名列雷同
            1 => _selectedShare.ShareRoot.TrimEnd('\\') + "\\" + item.OriginalRelativePath.Replace('/', '\\'),
            2 => item.DeleteTime,
            3 => item.FileSizeDisplay,
            4 => item.RecyclePath,
            _ => ""
        };
    }

    private void InvalidateAndReload()
    {
        _rowCache.Clear();
        SyncAndLoad();
    }

    private static string FormatSize(long bytes)
    {
        if (bytes == 0) return "0 B";
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024 * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }

    private void OnDateFilterChanged(object? sender, EventArgs e)
    {
        switch (_dateCombo.SelectedIndex)
        {
            case 0: _filterFrom = _filterTo = DateTime.Today; break;          // 今天
            case 1: _filterFrom = _filterTo = DateTime.Today.AddDays(-1); break; // 昨天
            case 2: _filterFrom = DateTime.Today.AddDays(-2); _filterTo = DateTime.Today; break; // 最近3天
            case 3: _filterFrom = DateTime.Today.AddDays(-6); _filterTo = DateTime.Today; break; // 最近7天
            case 4: _filterFrom = _filterTo = null; break;                    // 全部
            default: _filterFrom = _filterTo = DateTime.Today; break;
        }
        RefreshCurrent();
    }

    private string GetFilterDescription()
    {
        if (!_filterFrom.HasValue) return "全部";
        if (_filterFrom.Value == _filterTo) return _filterFrom.Value.ToString("yyyy-MM-dd");
        return $"{_filterFrom:yyyy-MM-dd} ~ {_filterTo:yyyy-MM-dd}";
    }

    private void RefreshCurrent()
    {
        InvalidateAndReload();
    }

    private void RestoreSelected()
    {
        var rows = _grid.SelectedRows;
        if (rows.Count == 0)
        {
            MessageBox.Show("请先用 Ctrl+点击 选择要恢复的文件。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (_selectedShare == null) return;

        var restored = 0;
        var errors = new List<string>();
        foreach (DataGridViewRow row in rows)
        {
            var recyclePath = row.Cells["RecyclePath"].Value?.ToString();
            if (string.IsNullOrEmpty(recyclePath)) continue;

            var item = RecycleItem.Parse(recyclePath, _selectedShare.RecycleRoot, _selectedShare.ShareRoot, _selectedShare.Name);
            if (item == null) continue;

            if (RestoreFile(item, _selectedShare, errors))
                restored++;
        }

        if (restored > 0 || errors.Count > 0)
        {
            var msg = $"已恢复 {restored} 个文件。";
            if (errors.Count > 0)
                msg += $"\n\n{errors.Count} 个失败:\n" + string.Join("\n", errors.Take(10))
                     + (errors.Count > 10 ? "\n..." : "");
            MessageBox.Show(msg, restored > 0 ? "恢复完成" : "恢复失败",
                MessageBoxButtons.OK, restored > 0 ? MessageBoxIcon.Information : MessageBoxIcon.Error);
            RefreshCurrent();
        }
    }

    private void RestoreRow(int rowIndex)
    {
        if (rowIndex < 0 || rowIndex >= _totalCount) return;
        if (_selectedShare == null) return;

        // 从缓存取 (CellValueNeeded 已填充)
        if (!_rowCache.TryGetValue(rowIndex, out var item))
        {
            item = _index.GetRow(_selectedShare.Name, rowIndex, _filterFrom, _filterTo, _committedSearch);
        }
        if (item == null) return;

        if (RestoreFile(item, _selectedShare))
        {
            MessageBox.Show($"已恢复: {item.OriginalName}", "恢复成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
            RefreshCurrent();
        }
    }

    /// <summary>
    /// 把回收站文件恢复到原路径。errorSink 非 null 时不逐条弹框, 由调用方汇总报告
    /// (批量恢复时逐条弹窗会把界面卡死)。
    /// </summary>
    private bool RestoreFile(RecycleItem item, GuiShareConfig share, List<string>? errorSink = null)
    {
        try
        {
            var relative = item.OriginalRelativePath.Replace('/', '\\');
            var targetPath = Path.Combine(share.ShareRoot, relative);
            var targetDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(targetDir) && !Directory.Exists(targetDir))
                Directory.CreateDirectory(targetDir);

            if (File.Exists(targetPath))
            {
                var name = Path.GetFileNameWithoutExtension(targetPath);
                var ext = Path.GetExtension(targetPath);
                var dir = Path.GetDirectoryName(targetPath) ?? ".";
                targetPath = Path.Combine(dir, $"{name}_已恢复_{DateTime.Now:yyyyMMdd_HHmmss}{ext}");
            }

            File.Move(item.RecyclePath, targetPath);
            return true;
        }
        catch (Exception ex)
        {
            if (errorSink != null)
            {
                errorSink.Add($"{item.OriginalName}: {ex.Message}");
                return false;
            }

            MessageBox.Show($"恢复失败: {ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
    }

    private void RestoreAll()
    {
        if (_totalCount == 0) return;
        if (_selectedShare == null) return;

        var result = MessageBox.Show($"确定要恢复当前视图中全部 {_totalCount} 个文件吗?\n\n(仅恢复当前日期筛选+搜索条件匹配的文件)", "确认",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (result != DialogResult.Yes) return;

        var restored = 0;
        var errors = new List<string>();
        var paths = _index.GetAllPaths(_selectedShare.Name, _filterFrom, _filterTo, _committedSearch);
        foreach (var recyclePath in paths)
        {
            // 必须走 RecycleItem.Parse 剥掉文件名里的删除时间戳。
            // 原实现直接用回收站内的相对路径还原, 恢复出来是 report.20261021_174227.docx ——
            // 批量救数据时文件名全被污染, 引用关系和快捷方式全断。
            var item = RecycleItem.Parse(recyclePath, _selectedShare.RecycleRoot,
                _selectedShare.ShareRoot, _selectedShare.Name);
            if (item == null)
            {
                errors.Add($"{Path.GetFileName(recyclePath)}: 文件名格式无法解析");
                continue;
            }

            if (RestoreFile(item, _selectedShare, errors))
                restored++;
        }

        var msg = $"已恢复 {restored}/{paths.Count} 个文件。";
        if (errors.Count > 0)
            msg += $"\n\n失败 {errors.Count} 个:\n" + string.Join("\n", errors.Take(10))
                 + (errors.Count > 10 ? "\n..." : "");

        MessageBox.Show(msg, "完成", MessageBoxButtons.OK,
            errors.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
        RefreshCurrent();
    }

    private void EmptyBin()
    {
        if (_totalCount == 0) return;
        if (_selectedShare == null) return;

        var result = MessageBox.Show(
            $"确定要清空当前视图中全部 {_totalCount} 个文件吗?\n\n" +
            "文件将移至 Windows 回收站, 可在回收站右键 → 清空回收站 永久删除。\n" +
            "(仅清空当前日期筛选+搜索条件匹配的文件)",
            "清空回收站", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);

        if (result != DialogResult.Yes) return;

        var paths = _index.GetAllPaths(_selectedShare.Name, _filterFrom, _filterTo, _committedSearch);
        var moved = 0;
        var errors = new List<string>();
        foreach (var recyclePath in paths)
        {
            try
            {
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                    recyclePath,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                moved++;
            }
            catch (Exception ex)
            {
                // 绝不降级成 File.Delete 永久删除。
                // 对话框明确承诺"可在回收站右键清空", 静默永久删除会让这句承诺变成谎言,
                // 而且文件被占用/权限不足时正好是最需要保留的场合。
                errors.Add($"{Path.GetFileName(recyclePath)}: {ex.Message}");
            }
        }

        var msg = $"已将 {moved}/{paths.Count} 个文件移至 Windows 回收站。";
        if (errors.Count > 0)
        {
            msg += $"\n\n以下 {errors.Count} 个文件未能移入回收站, 已保留在原处:\n"
                 + string.Join("\n", errors.Take(10))
                 + (errors.Count > 10 ? "\n..." : "");
        }

        MessageBox.Show(msg, errors.Count > 0 ? "部分完成" : "清空完成",
            MessageBoxButtons.OK, errors.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
        RefreshCurrent();
    }

    private void OpenRecycleFolder()
    {
        if (_selectedShare != null && Directory.Exists(_selectedShare.RecycleRoot))
            Process.Start("explorer.exe", _selectedShare.RecycleRoot);
        else if (_selectedShare != null)
            MessageBox.Show($"目录不存在: {_selectedShare.RecycleRoot}", "提示",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>
    /// 打开服务日志目录(%ProgramData%\SMBRecycleBin\logs)。
    /// 顺带在状态栏报一下日志总量, 免得日志悄悄涨到上百 MB 才被注意到。
    /// </summary>
    private void OpenLogFolder()
    {
        var dir = LogDirPath;

        if (!Directory.Exists(dir))
        {
            MessageBox.Show(
                $"日志目录尚未创建:\n{dir}\n\n服务还没有运行过，或日志已被手工清理。",
                "日志目录", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        try
        {
            long total = 0;
            var fileCount = 0;
            foreach (var file in Directory.EnumerateFiles(dir, "*.log"))
            {
                try
                {
                    total += new FileInfo(file).Length;
                    fileCount++;
                }
                catch { /* 单个文件读不到不影响统计 */ }
            }

            UpdateStatus($"日志目录: {dir} — {fileCount} 个文件, 共 {FormatSize(total)}");
            Process.Start("explorer.exe", dir);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"打开日志目录失败:\n{ex.Message}", "错误",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    #endregion

    #region === 服务控制 ===

    private enum ServiceUiState { NotInstalled, Running, Stopped, Pending, Unknown }

    private void CheckServiceStatus()
    {
        try
        {
            var (output, _, code) = RunSc("query", "SMBRecycleBin");

            if (code != 0)
            {
                ShowServiceState(ServiceUiState.NotInstalled);
                return;
            }

            if (output.Contains("RUNNING"))
                ShowServiceState(ServiceUiState.Running);
            else if (output.Contains("STOPPED"))
                ShowServiceState(ServiceUiState.Stopped);
            else if (output.Contains("PENDING"))
                ShowServiceState(ServiceUiState.Pending);
            else
                ShowServiceState(ServiceUiState.Unknown);
        }
        catch
        {
            ShowServiceState(ServiceUiState.Unknown);
        }
    }

    /// <summary>
    /// 按服务状态刷新顶部按钮。
    /// 关键点: FlatStyle.Flat + UseVisualStyleBackColor=false 的按钮, WinForms 不会自动
    /// 把禁用态刷灰——只让文字略淡, 背景色完全不变。于是服务已经在跑时, "启动"按钮
    /// 仍然是鲜艳的蓝色, 用户会以为还能点、也看不出服务到底起没起。
    /// 这里显式切换配色(含 hover 色, 否则鼠标一移上去又变亮)。
    /// </summary>
    private void ShowServiceState(ServiceUiState state)
    {
        var showControls = state is ServiceUiState.Running or ServiceUiState.Stopped or ServiceUiState.Pending;
        _startSvcBtn.Visible = showControls;
        _stopSvcBtn.Visible = showControls;
        _installSvcBtn.Visible = state == ServiceUiState.NotInstalled;
        _uninstallSvcBtn.Visible = state == ServiceUiState.Stopped;

        switch (state)
        {
            case ServiceUiState.Running:
                _pendingRetries = 0;
                _serviceLabel.Text = "服务: 运行中";
                _serviceLabel.ForeColor = StateSuccess;
                _startSvcBtn.Text = "已启动";
                ApplyButtonState(_startSvcBtn, ColorPrimary, Color.White, active: false);
                _stopSvcBtn.Text = "停止";
                ApplyButtonState(_stopSvcBtn, ColorWarning, Color.White, active: true);
                break;

            case ServiceUiState.Stopped:
                _pendingRetries = 0;
                _serviceLabel.Text = "服务: 已停止";
                _serviceLabel.ForeColor = StateWarning;
                _startSvcBtn.Text = "启动";
                ApplyButtonState(_startSvcBtn, ColorPrimary, Color.White, active: true);
                _stopSvcBtn.Text = "停止";
                ApplyButtonState(_stopSvcBtn, ColorWarning, Color.White, active: false);
                break;

            case ServiceUiState.Pending:
                _serviceLabel.Text = "服务: 正在启动/停止...";
                _serviceLabel.ForeColor = StatePending;
                _startSvcBtn.Text = "启动";
                ApplyButtonState(_startSvcBtn, ColorPrimary, Color.White, active: false);
                _stopSvcBtn.Text = "停止";
                ApplyButtonState(_stopSvcBtn, ColorWarning, Color.White, active: false);

                // 服务状态切换有延迟, 自动复查几次(最多 5 次), 不让界面停在"正在启动"
                if (_pendingRetries++ < 5)
                {
                    var retryTimer = new System.Windows.Forms.Timer { Interval = 1200 };
                    retryTimer.Tick += (_, _) =>
                    {
                        retryTimer.Stop();
                        retryTimer.Dispose();
                        CheckServiceStatus();
                    };
                    retryTimer.Start();
                }
                break;

            default:
                _pendingRetries = 0;
                _serviceLabel.Text = state == ServiceUiState.NotInstalled ? "服务: 未安装" : "服务: 状态未知";
                _serviceLabel.ForeColor = StateNeutral;
                break;
        }
    }

    /// <summary>按钮可用态配色切换(同步 Enabled)</summary>
    private static void ApplyButtonState(Button btn, Color activeBg, Color activeFg, bool active)
    {
        if (active)
        {
            btn.BackColor = activeBg;
            btn.ForeColor = activeFg;
            btn.FlatAppearance.MouseOverBackColor = ControlPaint.Light(activeBg, 0.2f);
            btn.FlatAppearance.MouseDownBackColor =
                ControlPaint.Dark(ControlPaint.Light(activeBg, 0.2f), 0.1f);
            btn.Cursor = Cursors.Hand;
        }
        else
        {
            btn.BackColor = DisabledButtonBg;
            btn.ForeColor = DisabledButtonFg;
            btn.FlatAppearance.MouseOverBackColor = DisabledButtonBg;
            btn.FlatAppearance.MouseDownBackColor = DisabledButtonBg;
            btn.Cursor = Cursors.Default;
        }

        btn.Enabled = active;
    }

    private void InstallService()
    {
        if (!IsAdministrator())
        {
            MessageBox.Show("安装服务需要管理员权限。\n\n请关闭程序，右键 → 以管理员身份运行。",
                "需要管理员权限", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var exePath = Environment.ProcessPath
            ?? Path.Combine(AppContext.BaseDirectory, "SMBRecycleBin.Gui.exe");
        if (!File.Exists(exePath))
        {
            MessageBox.Show($"找不到程序:\n{exePath}",
                "文件缺失", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        try
        {
            var inner = $"\\\"{exePath}\\\" --service";
            var (out1, err1, code1) = RunSc("create", $"SMBRecycleBin binPath= \"{inner}\" start= auto");
            if (code1 != 0)
            {
                MessageBox.Show($"创建服务失败:\n{out1}\n{err1}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            var (out2, err2, code2) = RunSc("description", "SMBRecycleBin \"SMB 共享回收站监控服务\"");
            if (code2 != 0)
            {
                MessageBox.Show($"设置描述失败:\n{out2}\n{err2}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            var (out3, err3, code3) = RunSc("failure", "SMBRecycleBin reset= 86400 actions= restart/60000/restart/60000/restart/60000");
            if (code3 != 0)
            {
                MessageBox.Show($"设置故障恢复失败:\n{out3}\n{err3}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            Thread.Sleep(1000);
            var (out4, err4, code4) = RunSc("start", "SMBRecycleBin");
            if (code4 != 0)
            {
                MessageBox.Show($"启动服务失败:\n{out4}\n{err4}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            Thread.Sleep(2000);

            CheckServiceStatus();
            UpdateStatus("服务安装成功并已启动!");
            MessageBox.Show("服务已安装并启动!\n\n现在可以关闭本窗口，后台服务会持续运行。",
                "安装成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"安装服务失败:\n{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void StartService()
    {
        try
        {
            var (output, error, code) = RunSc("start", "SMBRecycleBin");
            if (code != 0)
            {
                MessageBox.Show($"启动服务失败:\n{output}\n{error}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            Thread.Sleep(2000);
            CheckServiceStatus();
            UpdateStatus("服务已启动");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"启动服务失败:\n{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void StopService()
    {
        var result = MessageBox.Show("确定要停止后台监控服务吗?\n\n停止后文件删除将不再被回收!",
            "确认停止", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
        if (result != DialogResult.Yes) return;

        try
        {
            var (output, error, code) = RunSc("stop", "SMBRecycleBin");
            if (code != 0)
            {
                MessageBox.Show($"停止服务失败:\n{output}\n{error}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            Thread.Sleep(2000);
            CheckServiceStatus();
            UpdateStatus("服务已停止 — 文件删除不再被回收!");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"停止服务失败:\n{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void UninstallService()
    {
        var result = MessageBox.Show(
            "确定要卸载服务吗?\n\n不会删除程序文件、配置和回收站数据。\n仅移除 Windows 服务注册。",
            "确认卸载", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
        if (result != DialogResult.Yes) return;

        try
        {
            RunSc("stop", "SMBRecycleBin"); // ignore error if already stopped
            Thread.Sleep(1000);
            var (output, error, code) = RunSc("delete", "SMBRecycleBin");
            if (code != 0)
            {
                MessageBox.Show($"卸载服务失败:\n{output}\n{error}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            Thread.Sleep(1000);
            CheckServiceStatus();
            UpdateStatus("服务已卸载");
            MessageBox.Show("服务已卸载。\n\n程序文件和回收站数据均保留,可随时重新安装。",
                "卸载完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"卸载服务失败:\n{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static (string output, string error, int exitCode) RunSc(string action, string args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "sc.exe",
            Arguments = $"{action} {args}",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var process = Process.Start(psi)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit(5000);
        return (output, error, process.ExitCode);
    }

    #endregion

    #region === 辅助 ===

    private void UpdateStatus(string text) => _statusLabel.Text = text;

    private static bool IsAdministrator()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    #region === 长路径支持 ===

    private const string LongPathKey = @"SYSTEM\CurrentControlSet\Control\FileSystem";
    private const string LongPathValue = "LongPathsEnabled";

    private void CheckLongPathStatus()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(LongPathKey);
            var val = key?.GetValue(LongPathValue);
            var enabled = val is int i && i == 1;

            _longPathLabel.Text = enabled ? "长路径: 已启用" : "长路径: 未启用";
            _longPathLabel.ForeColor = enabled ? StateSuccess : StateWarning;

            _longPathBtn.Text = enabled ? "已启用" : "一键启用";
            _longPathBtn.Enabled = true; // 不禁用，避免 FlatStyle 下文字截断
            if (enabled)
            {
                _longPathBtn.BackColor = StateSuccess;
                _longPathBtn.ForeColor = Color.White;
            }
            else if (!IsAdministrator())
            {
                _longPathBtn.Enabled = false;
            }
        }
        catch
        {
            _longPathLabel.Text = "长路径: 检测失败";
        }
    }

    private void ToggleLongPath()
    {
        if (!IsAdministrator())
        {
            MessageBox.Show("修改系统设置需要管理员权限。\n\n请关闭程序，右键 → 以管理员身份运行。",
                "需要管理员权限", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(LongPathKey, writable: true);
            if (key == null)
            {
                MessageBox.Show("无法访问注册表项。", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            var current = key.GetValue(LongPathValue);
            var isEnabled = current is int i && i == 1;

            if (isEnabled)
            {
                MessageBox.Show(
                    "长路径支持已在注册表中启用（值为1）。\n\n" +
                    "如果组策略仍显示「未配置」，这是正常的——\n" +
                    "我们直接修改了注册表，而非通过组策略模板。\n" +
                    "两种方式效果相同，重启后即可生效。",
                    "已启用", MessageBoxButtons.OK, MessageBoxIcon.Information);
                CheckLongPathStatus();
                return;
            }

            key.SetValue(LongPathValue, 1, Microsoft.Win32.RegistryValueKind.DWord);
            _longPathLabel.Text = "长路径: 已启用 (需重启)";
            _longPathLabel.ForeColor = StateSuccess;
            _longPathBtn.Text = "已启用";
            _longPathBtn.BackColor = StateSuccess;
            _longPathBtn.ForeColor = Color.White;

            MessageBox.Show(
                "长路径支持已在注册表中启用！\n\n" +
                "说明：本功能通过修改系统注册表直接生效。\n" +
                "组策略(gpedit.msc)可能仍显示「未配置」，这是正常现象——\n" +
                "组策略只反映「是否通过策略模板设置」，不影响实际功能。\n\n" +
                "重启计算机后生效。",
                "设置成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"开启失败:\n{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    #endregion

    #region === 同步进度 ===

    private void OnSyncProgressTick(object? sender, EventArgs e)
    {
        try
        {
            if (!File.Exists(SyncStatusPath))
            {
                if (_progressPanel.Visible)
                    _progressPanel.Visible = false;
                return;
            }

            var json = File.ReadAllText(SyncStatusPath);
            var status = JsonSerializer.Deserialize<SyncStatus>(json);
            if (status == null)
            {
                _progressPanel.Visible = false;
                return;
            }

            if (status.Phase == "done" || status.Phase == "idle")
            {
                // 同步完成, 延迟 3 秒后隐藏 (让用户看到 100%)
                // 用标志位保证只调度一次: 原实现每秒都会新建一个延迟任务, 3 秒内叠 3 个
                if (_progressPanel.Visible && !_hideScheduled)
                {
                    _hideScheduled = true;
                    var hideTimer = new System.Windows.Forms.Timer { Interval = 3000 };
                    hideTimer.Tick += (_, _) =>
                    {
                        hideTimer.Stop();
                        hideTimer.Dispose();
                        _hideScheduled = false;
                        if (!IsDisposed) _progressPanel.Visible = false;
                    };
                    hideTimer.Start();
                }
                return;
            }

            _hideScheduled = false;
            _progressPanel.Visible = true;
            _progressBar.Value = (int)(status.Percent * 10); // Maximum=1000, percent=0-100
            _progressBar.Value = Math.Min(_progressBar.Value, _progressBar.Maximum);

            if (status.Phase == "scanning")
                _progressLabel.Text = $"正在扫描文件列表...";
            else if (status.Phase == "syncing")
                _progressLabel.Text = status.Total > 0
                    ? $"正在创建硬链接: {status.Current:N0} / {status.Total:N0} ({status.Percent:F1}%)  {status.Elapsed}"
                    : $"正在创建硬链接: {status.Current:N0}  {status.Elapsed}";
        }
        catch
        {
            // 读取失败忽略, 下次轮询再试
        }
    }

    #endregion

    #endregion

    /// <summary>代码绘制应用图标（无外部资源，运行时生成多尺寸ICO）</summary>
    private static Icon GenerateAppIcon()
    {
        // 生成 256x256 主图，Windows 会自动选取合适尺寸
        const int size = 256;
        using var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;

        // 背景：蓝色圆角矩形
        var bgRect = new Rectangle(0, 0, size, size);
        using var bgBrush = new System.Drawing.Drawing2D.LinearGradientBrush(
            bgRect, Color.FromArgb(74, 144, 217), Color.FromArgb(107, 179, 240), 45f);
        int r = (int)(size * 0.18);
        using var bgPath = RoundedRect(bgRect, r);
        g.FillPath(bgBrush, bgPath);

        // 回收箭头符号 — 白色三段箭头

        float cx = size / 2f, cy = size / 2f;
        float arrowLen = size * 0.28f;
        // 三个箭头: 指向左上、右上、下 (构成三角形回收标志)
        // 箭头1: 从右侧顺时针弯向左侧顶部
        // 箭头2: 从左侧弯向底部
        // 箭头3: 从右侧底部弯向右侧顶部

        // 简化: 三条直线箭头排列成三角形
        float dx = arrowLen * 0.866f; // cos(30°)
        float dy = arrowLen * 0.5f;    // sin(30°)

        // 箭头1: 顶部 → 右上 (顺时针)
        using var pen1 = new Pen(Color.White, size * 0.05f);
        pen1.EndCap = System.Drawing.Drawing2D.LineCap.ArrowAnchor;
        g.DrawLine(pen1, cx - dx * 0.4f, cy - dy * 1.1f, cx + dx, cy - dy * 1.1f);

        // 箭头2: 右下 → 左下
        g.DrawLine(pen1, cx + dx * 0.9f, cy + dy * 0.3f, cx - dx * 0.9f, cy + dy * 1.1f);

        // 箭头3: 左下 → 顶部 (循环回去)
        g.DrawLine(pen1, cx - dx * 1.1f, cy + dy * 0.2f, cx - dx * 0.4f, cy - dy * 0.9f);

        // 垃圾桶主体: 白色梯形 (顶部)，在箭头下方
        using var binBrush = new SolidBrush(Color.FromArgb(240, 255, 255, 255));
        float binTop = cy + dy * 0.6f;
        float binBottom = size * 0.88f;
        float binLeft = cx - size * 0.15f;
        float binRight = cx + size * 0.15f;
        var binPoints = new PointF[]
        {
            new(binLeft, binTop),
            new(binRight, binTop),
            new(binRight + size * 0.02f, binBottom),
            new(binLeft - size * 0.02f, binBottom)
        };
        g.FillPolygon(binBrush, binPoints);

        // 垃圾桶盖子: 白色圆角矩形
        float lidTop = binTop - size * 0.06f;
        float lidLeft = binLeft - size * 0.03f;
        float lidRight = binRight + size * 0.03f;
        float lidH = size * 0.07f;
        var lidRect = new RectangleF(lidLeft, lidTop, lidRight - lidLeft, lidH);
        using var lidPath = RoundedRectF(lidRect, size * 0.01f);
        g.FillPath(binBrush, lidPath);

        // 垃圾桶竖条纹
        using var linePen = new Pen(Color.FromArgb(80, 255, 255, 255), size * 0.015f);
        float stripeSpacing = (binRight - binLeft) / 4f;
        for (int i = 1; i < 4; i++)
        {
            float sx = binLeft + stripeSpacing * i;
            g.DrawLine(linePen, sx, binTop + size * 0.03f, sx, binBottom - size * 0.02f);
        }

        // 转为 Icon
        IntPtr hIcon = bmp.GetHicon();
        var icon = (Icon)Icon.FromHandle(hIcon).Clone();
        DestroyIcon(hIcon);
        return icon;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    private static GraphicsPath RoundedRect(Rectangle rect, int radius)
    {
        var path = new GraphicsPath();
        int d = radius * 2;
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static GraphicsPath RoundedRectF(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        float d = radius * 2;
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
