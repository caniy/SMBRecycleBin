// 复现 SMBRecycleBin 的网格配置: VirtualMode + 隐藏列(Visible=false)
// 验证隐藏列是否会触发 CellValueNeeded, 从而判断 row.Cells["RecyclePath"].Value 是否有值
//
// 对应代码: Form1.OnCellValueNeeded / RestoreSelected

using System.Text;

static class Program
{
    static readonly StringBuilder Log = new();
    static readonly HashSet<int> RequestedColumns = new();

    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();

        var form = new Form { Width = 900, Height = 400, Text = "虚拟模式隐藏列测试" };
        var grid = new DataGridView
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            AllowUserToAddRows = false,
            VirtualMode = true,
            MultiSelect = true,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            RowHeadersVisible = false
        };
        grid.Columns.AddRange(
            new DataGridViewTextBoxColumn { Name = "OriginalName", HeaderText = "文件名", FillWeight = 25 },
            new DataGridViewTextBoxColumn { Name = "OriginalPath", HeaderText = "原始路径", FillWeight = 35 },
            new DataGridViewTextBoxColumn { Name = "DeleteTime", HeaderText = "删除时间", FillWeight = 20 },
            new DataGridViewTextBoxColumn { Name = "FileSize", HeaderText = "大小", FillWeight = 10 },
            new DataGridViewTextBoxColumn { Name = "RecyclePath", HeaderText = "回收路径", FillWeight = 10, Visible = false }
        );

        grid.CellValueNeeded += (s, e) =>
        {
            lock (RequestedColumns) RequestedColumns.Add(e.ColumnIndex);
            e.Value = $"col{e.ColumnIndex}-row{e.RowIndex}";
        };

        form.Controls.Add(grid);

        var timer = new System.Windows.Forms.Timer { Interval = 1500 };
        timer.Tick += (s, e) =>
        {
            timer.Stop();
            grid.RowCount = 20;
            Application.DoEvents();
            // 强制走一遍绘制流程
            grid.Refresh();
            Application.DoEvents();
            form.Invalidate(true);
            Application.DoEvents();

            // 选中第 3 行(模拟用户 Ctrl+点击)
            grid.ClearSelection();
            grid.Rows[2].Selected = true;
            Application.DoEvents();

            Log.AppendLine("列清单(索引/名称/可见):");
            foreach (DataGridViewColumn c in grid.Columns)
                Log.AppendLine($"  {c.Index}  {c.Name,-15} Visible={c.Visible}");

            Log.AppendLine();
            Log.AppendLine($"CellValueNeeded 被请求过的列索引: [{string.Join(",", RequestedColumns.OrderBy(x => x))}]");
            Log.AppendLine();

            // 关键: 检查隐藏列单元格的 Value
            var cell = grid.Rows[2].Cells["RecyclePath"];
            var val = cell.Value;
            Log.AppendLine($"Rows[2].Cells[\"RecyclePath\"].Value = {(val == null ? "<NULL>" : $"\"{val}\"")}");
            Log.AppendLine();
            Log.AppendLine(val == null
                ? ">>> 结论: 隐藏列不会触发 CellValueNeeded, 其 Value 为 null"
                : ">>> 结论: 隐藏列有值");

            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "result.txt"), Log.ToString(), Encoding.UTF8);
            form.Close();
        };
        timer.Start();

        Application.Run(form);
    }
}
