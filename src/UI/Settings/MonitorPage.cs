using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text.Json;
using System.Windows.Forms;
using LiteMonitor.src.Core;
using LiteMonitor.src.UI.Controls;
using LiteMonitor.src.Core.Actions;

namespace LiteMonitor.src.UI.SettingsPage
{
    public class MonitorPage : SettingsPageBase
    {
        private Panel _container;
        private bool _isLoaded = false;
        private bool _isTaskbarTab = false;
        private string _lastDataSignature = ""; // ★★★ 性能优化：数据指纹

        // ★★★ 下面这批控件字段在构造函数里由 InitHeader() 创建（构造函数 56 行调用），
        //   编译器看不到「构造函数 → InitHeader() → 赋值」这条赋值链，所以在构造函数出口
        //   统一报 CS8618（未初始化非空字段）。
        //   ★ 运行时它们在构造函数返回前一定已经赋值（InitHeader 是构造函数里同步调用的），
        //     这里用 `= null!` 只是占位声明，不改变任何运行期行为。
        //   ★ 与 src/UI/Settings/SystemHardwarPage.cs 里 _cbGpuCount 的既有写法一致。
        private Panel _tabPanel = null!;
        private Panel _headerPanel = null!;

        private Button _btnTabMain = null!;
        private Button _btnTabBar = null!;
        private LiteCheck _chkLinkHorizontal = null!;
        private LiteCheck _chkOnlyVisible = null!;

        // ★ W3：用户是否**真的**改过「跟随任务栏」。
        //   加载时的程序化同步不算改动 —— 那个复选框在主标签页上根本不可见，
        //   它一直停留在构造时的 false；若把它当成用户的选择提交，
        //   用户原本的 true 会被静默改成 false。
        private bool _linkHorizontalEdited = false;
        
        private Label _lblCol1 = null!;
        private Label _lblCol2 = null!;
        private Label _lblColUnit = null!;
        private Label _lblCol3 = null!;
        private Label _lblCol4 = null!;

        // ★ 待编辑的监控项列表：在 OnShow 里从配置反序列化得到（成功走 200 行，
        //   解析失败走 214 行的空列表兜底），在 OnShow 之前确实是 null。
        //   ★ 这里不能用 `= new List<...>()` 初始化：ReloadList / SaveMonitorList 等处
        //     靠 `if (_workingList == null) return;` 判断「列表还没加载」，
        //     提前初始化会让这些守卫失效、改变运行期行为。
        //   ★ 所以只做「声明占位」：非空类型 + `= null!`，让编译器停止报 CS8618，
        //     而读取点仍按原有 null 守卫处理（运行时语义完全不变）。
        private List<MonitorItemConfig> _workingList = null!;

        public MonitorPage()
        {
            this.BackColor = UIColors.MainBg;
            this.Dock = DockStyle.Fill;
            this.Padding = new Padding(0);

            _container = new BufferedPanel
            {
                Dock = DockStyle.Fill,
                AutoScroll = true,
                Padding = UIUtils.S(new Padding(20, 5, 20, 0))
            };
            this.Controls.Add(_container);

            InitHeader();
            this.Controls.SetChildIndex(_container, 0); 
        }

        private void InitHeader()
        {
            _tabPanel = new Panel 
            { 
                Dock = DockStyle.Top, Height = UIUtils.S(42), BackColor = UIColors.MainBg,
                Padding = UIUtils.S(new Padding(20, 0, 20, 0))
            };
            _tabPanel.Paint += (s, e) => {
                using (var p = new Pen(UIColors.Border))
                    e.Graphics.DrawLine(p, 0, _tabPanel.Height - 1, _tabPanel.Width, _tabPanel.Height - 1);
            };

            _btnTabMain = CreateTabButton(LanguageManager.T("Menu.MainForm"), true);
            _btnTabBar = CreateTabButton(LanguageManager.T("Menu.Taskbar") + " / " + LanguageManager.T("Menu.Horizontal"), false);

            _btnTabMain.Click += (s, e) => SwitchTab(false);
            _btnTabBar.Click += (s, e) => SwitchTab(true);

            _btnTabMain.Location = new Point(UIUtils.S(20), UIUtils.S(8));
            // [Fix] 动态跟随：防止 HighDPI 下 AutoSize 尚未计算完成导致重叠
            _btnTabMain.SizeChanged += (s, e) => {
                 _btnTabBar.Location = new Point(_btnTabMain.Right + UIUtils.S(10), UIUtils.S(8));
            };
            // 初始也设置一次 (虽然此时 Width 可能不准，但有了 SizeChanged 兜底)
            _btnTabBar.Location = new Point(_btnTabMain.Right + UIUtils.S(10), UIUtils.S(8));

            _chkLinkHorizontal = new LiteCheck(false, LanguageManager.T("Menu.HorizontalFollowsTaskbar")) 
            {
                AutoSize = true, Visible = false, ForeColor = UIColors.TextSub, Font = UIFonts.Bold(9F)
            };
            
            // Immediate binding to avoid conflict with MainPanelPage
            // ★ W3：抑制作用域内的变化是**程序化同步**，不是用户改动 ——
            //   不能回写、也不能记成"用户改过"。
            _chkLinkHorizontal.CheckedChanged += (s, e) => {
                if (IsWriteBackSuppressed) return;
                _linkHorizontalEdited = true;
                _hasUserEdits = true;
                _dirtySinceLastCollect = true;
                if (Config != null) Config.HorizontalFollowsTaskbar = _chkLinkHorizontal.Checked;
            };
            
            _chkOnlyVisible = new LiteCheck(false, LanguageManager.T("Menu.OnlyShowEnabled")) 
            {
                AutoSize = true, Visible = false, ForeColor = UIColors.TextSub, Font = UIFonts.Bold(9F)
            };
            
            _chkOnlyVisible.CheckedChanged += (s, e) => 
            {
                SaveToWorkingList(isFilteredOverride: !_chkOnlyVisible.Checked);
                ReloadList();
            };
            
            _tabPanel.Resize += (s, e) => LayoutTabCheckboxes();

            _tabPanel.Controls.AddRange(new Control[] { _btnTabMain, _btnTabBar, _chkLinkHorizontal, _chkOnlyVisible });

            _headerPanel = new Panel
            {
                Dock = DockStyle.Top, Height = UIUtils.S(34), BackColor = UIColors.MainBg, 
                Padding = UIUtils.S(new Padding(20, 0, 20, 0))
            };

            _lblCol1 = CreateHeaderLabel(); _lblCol2 = CreateHeaderLabel();
            _lblColUnit = CreateHeaderLabel(); 
            _lblCol3 = CreateHeaderLabel(); _lblCol4 = CreateHeaderLabel();
            _headerPanel.Controls.AddRange(new Control[] { _lblCol1, _lblCol2, _lblColUnit, _lblCol3, _lblCol4 });

            this.Controls.Add(_headerPanel);
            this.Controls.Add(_tabPanel);
        }

        private Label CreateHeaderLabel() => new Label { AutoSize = true, ForeColor = UIColors.TextSub, Font = UIFonts.Bold(8F), Visible = true };
        
        private Button CreateTabButton(string text, bool active)
        {
            // [Fix] Scale Padding for High DPI
            var btn = new Button { Text = text, AutoSize = true, FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand, Font = UIFonts.Bold(9F), Padding = UIUtils.S(new Padding(5, 0, 5, 0)) };
            btn.FlatAppearance.BorderSize = 0;
            UpdateBtnStyle(btn, active);
            return btn;
        }

        private void UpdateBtnStyle(Button btn, bool active)
        {
            btn.BackColor = active ? UIColors.Primary : Color.Transparent;
            btn.ForeColor = active ? Color.White : UIColors.TextSub;
        }

        internal void ShowTaskbarMetrics() => SwitchTab(true);

        private void SwitchTab(bool toTaskbarMode)
        {
            if (_isTaskbarTab == toTaskbarMode && _isLoaded) return;
            
            if (_isLoaded) SaveToWorkingList(); 

            _isTaskbarTab = toTaskbarMode;

            UpdateBtnStyle(_btnTabMain, !_isTaskbarTab);
            UpdateBtnStyle(_btnTabBar, _isTaskbarTab);
            
            _chkLinkHorizontal.Visible = _isTaskbarTab;
            _chkOnlyVisible.Visible = _isTaskbarTab;
            
            // ★ W3：无论当前在哪个标签页，都要把复选框同步成配置里的值。
            //   它在主标签页上不可见，若不同步，它会一直停留在构造时的 false，
            //   保存时被当成用户的值提交 ⇒ 用户的 true 被静默改成 false。
            SyncLinkHorizontalFromConfig();

            LayoutTabCheckboxes();
            
            // 切换 Tab 时必须刷新，因为显示模式变了
            ReloadList();
        }

        private void LayoutTabCheckboxes()
        {
            var linkPos = new Point(_tabPanel.Width - _chkLinkHorizontal.Width - UIUtils.S(20), UIUtils.S(10));
            if (_chkLinkHorizontal.Location != linkPos) _chkLinkHorizontal.Location = linkPos;
            var visPos = new Point(_chkLinkHorizontal.Left - _chkOnlyVisible.Width - UIUtils.S(20), UIUtils.S(10));
            if (_chkOnlyVisible.Location != visPos) _chkOnlyVisible.Location = visPos;
        }

        // ★★★ 性能优化核心：按需加载 ★★★
        public override void OnShow()
        {
            base.OnShow();
            if (Config == null) return;
            _initialAliases ??= new Dictionary<string, string>(Config.GroupAliases);

            // Sync Checkbox if in taskbar tab (in case it was changed in MainPanelPage)
            // ★ W3：同步不限于任务栏标签页 —— 主标签页上这个复选框是不可见的，
            //   不同步就会带着构造时的 false 进入保存流程。
            SyncLinkHorizontalFromConfig();

            // 1. 计算数据指纹 (Data Signature)
            // 只要 Config.MonitorItems 的内容（Keys的组合）没变，我们就不需要重新加载
            string currentSig = GenerateSignature();

            // 2. 脏检查：如果已加载且指纹未变，直接返回！(0ms 耗时)
            if (_isLoaded && currentSig == _lastDataSignature) 
            {
                return; 
            }

            // 3. 数据变了（例如在插件页添加了新项），执行全量加载
            try
            {
                var json = JsonSerializer.Serialize(Config.MonitorItems);
                _workingList = JsonSerializer.Deserialize<List<MonitorItemConfig>>(json) ?? new List<MonitorItemConfig>();

                var liveMap = Config.MonitorItems.ToDictionary(x => x.Key, x => x);
                foreach (var item in _workingList)
                {
                    if (liveMap.TryGetValue(item.Key, out var liveItem))
                    {
                        item.DynamicLabel = liveItem.DynamicLabel;
                        item.DynamicTaskbarLabel = liveItem.DynamicTaskbarLabel;
                    }
                }
            }
            catch
            {
                _workingList = new List<MonitorItemConfig>();
            }

            _lastDataSignature = currentSig;
            ReloadList();
            
            _isLoaded = true;
        }

        private string GenerateSignature()
        {
            if (Config?.MonitorItems == null) return "null";
            
            // [Fix] Include DynamicLabel in signature to detect label updates (Plugin Sync)
            var sb = new System.Text.StringBuilder();
            sb.Append(Config.MonitorItems.Count);
            
            foreach (var item in Config.MonitorItems)
            {
                sb.Append('|');
                sb.Append(item.Key);
                // 动态属性
                sb.Append(':');
                sb.Append(item.DynamicLabel ?? ""); 
                sb.Append(':');
                sb.Append(item.DynamicTaskbarLabel ?? "");
                
                // ★★★ 新增：必须包含用户可编辑的属性，否则修改后切回 Tab 不会刷新 ★★★
                sb.Append(':');
                sb.Append(item.UserLabel ?? "");      // 名称
                sb.Append(':');
                sb.Append(item.TaskbarLabel ?? "");   // 简称
                sb.Append(':');
                sb.Append(item.UnitPanel ?? "null");  // 主面板单位 (null表示默认)
                sb.Append(':');
                sb.Append(item.UnitTaskbar ?? "null");// 任务栏单位
                sb.Append(':');
                sb.Append(item.VisibleInPanel ? "1" : "0"); // 可见性也建议加上
                sb.Append(':');
                sb.Append(item.VisibleInTaskbar ? "1" : "0");

            }
            return sb.ToString();
        }

        private void ReloadList()
        {
            if (_container == null || _container.IsDisposed) return;
            
            _container.SuspendLayout();
            
            try 
            {
                UpdateLanguageCacheFromWorkingList();

                // 清理旧控件
                for (int i = _container.Controls.Count - 1; i >= 0; i--)
                {
                    var control = _container.Controls[i];
                    if (control is GroupBlock block)
                    {
                        block.Header.MoveUp -= GroupHeader_MoveUp; block.Header.MoveDown -= GroupHeader_MoveDown;
                        foreach (var row in block.RowsPanel.Controls.OfType<MonitorItemRow>()) { row.MoveUp -= Row_MoveUp; row.MoveDown -= Row_MoveDown; }
                    }
                    else if (control is MonitorItemRow row)
                    {
                        row.MoveUp -= Row_MoveUp; row.MoveDown -= Row_MoveDown;
                    }
                    _container.Controls.RemoveAt(i);
                    control.Dispose();
                }

                UpdateHeaderLayout();

                var controlsToAdd = new List<Control>();
                var spacer = new Panel { Dock = DockStyle.Top, Height = UIUtils.S(30), BackColor = Color.Transparent };
                controlsToAdd.Add(spacer);

                if (_isTaskbarTab)
                {
                    // [Fix] Taskbar sort fallback to Global SortIndex if TaskbarSortIndex is 0 (or equal)
                    var items = _workingList
                        .OrderBy(x => x.TaskbarSortIndex)
                        .ThenBy(x => x.SortIndex)
                        .ToList();

                    if (_chkOnlyVisible.Checked)
                        items = items.Where(x => x.VisibleInTaskbar).ToList();

                    for (int i = items.Count - 1; i >= 0; i--)
                    {
                        var row = new MonitorItemRow(items[i], true);
                        KeepRowBaseline(row);
                        row.MoveUp += Row_MoveUp; row.MoveDown += Row_MoveDown;
                        controlsToAdd.Add(row);
                    }
                }
                else
                {
                    var items = _workingList.OrderBy(x => x.SortIndex).ToList();
                    var groups = items.GroupBy(x => x.UIGroup);
                    
                    foreach (var g in groups.Reverse())
                    {
                        var block = CreateGroupBlock(g.Key, g.ToList());
                        controlsToAdd.Add(block);
                    }
                }
                
                _container.Controls.AddRange(controlsToAdd.ToArray());

            // 底部提示文案
            var bottomLabel = new Label 
            { 
                Text = LanguageManager.T("Menu.MonitorItemTip"), 
                AutoSize = true, 
                ForeColor = UIColors.TextSub, 
                Font = UIFonts.Regular(8.5F),
                Dock = DockStyle.Bottom,
                Padding = new Padding(0, 25, 20, 10)
            };
            _container.Controls.Add(bottomLabel);
            }
            finally
            {
                _container.ResumeLayout();
            }

            _isLoaded = true;
        }

        private void UpdateLanguageCacheFromWorkingList()
        {
            if (_workingList == null) return;

            var entries = new List<KeyValuePair<string, string>>(_workingList.Count * 2 + (Config.GroupAliases?.Count ?? 0));
            if (Config.GroupAliases != null)
            {
                foreach (var kv in Config.GroupAliases)
                    entries.Add(new KeyValuePair<string, string>(UIUtils.Intern("Groups." + kv.Key), kv.Value));
            }
            
            foreach (var item in _workingList)
            {
                string resolvedLabel = MetricLabelResolver.ResolveLabel(item);
                if (!string.IsNullOrEmpty(resolvedLabel))
                    entries.Add(new KeyValuePair<string, string>(UIUtils.Intern("Items." + item.Key), resolvedLabel));

                string resolvedShort = MetricLabelResolver.ResolveShortLabel(item);
                if (!string.IsNullOrEmpty(resolvedShort))
                    entries.Add(new KeyValuePair<string, string>(UIUtils.Intern("Short." + item.Key), resolvedShort));
            }

            LanguageManager.ReplaceOverrides(entries);
        }

        private void SyncUIToWorkingList()
        {
            foreach (Control c in _container.Controls)
            {
                if (c is MonitorItemRow row) row.SyncToConfig();
                else if (c is GroupBlock block)
                {
                    foreach (Control rc in block.RowsPanel.Controls)
                        if (rc is MonitorItemRow r) r.SyncToConfig();
                }
            }
        }

        private void UpdateHeaderLayout()
        {
            int y = UIUtils.S(10); 
            int offset = UIUtils.S(20); 

            _lblCol1.Text = LanguageManager.T("Menu.MonitorItem");
            _lblCol1.Location = new Point(MonitorLayout.X_COL1 + offset, y);

            if (_isTaskbarTab) _lblCol2.Text = LanguageManager.T("Menu.short"); 
            else _lblCol2.Text = LanguageManager.T("Menu.name");  
            _lblCol2.Location = new Point(MonitorLayout.X_COL2 + offset, y);

            _lblColUnit.Text = LanguageManager.T("Menu.Unit");
            _lblColUnit.Location = new Point(MonitorLayout.X_COL_UNIT + offset, y);

            _lblCol3.Text = LanguageManager.T("Menu.showHide"); 
            _lblCol3.Location = new Point(MonitorLayout.X_COL3 + offset, y);

            _lblCol4.Text = LanguageManager.T("Menu.sort");
            _lblCol4.Location = new Point(MonitorLayout.X_COL4 + offset, y);
        }

        private GroupBlock CreateGroupBlock(string groupKey, List<MonitorItemConfig> items)
        {
            string alias = Config.GroupAliases.ContainsKey(groupKey) ? Config.GroupAliases[groupKey] : "";
            var header = new MonitorGroupHeader(groupKey, alias);
            var rowsPanel = new Panel { Dock = DockStyle.Top, AutoSize = true, BackColor = Color.White };
            var block = new GroupBlock(header, rowsPanel);

            header.MoveUp += GroupHeader_MoveUp;
            header.MoveDown += GroupHeader_MoveDown;
            header.ToggleGroup += (s, checkState) => 
            {
                _hasUserEdits = true;
                _dirtySinceLastCollect = true;
                using var redrawScope = LiteMonitor.UI.Helpers.DwmWindowChromeHelper.SuspendDrawing(rowsPanel);
                foreach(MonitorItemRow row in rowsPanel.Controls) row.SetPanelChecked(checkState);
            };
            header.Tag = block;

            var rows = new List<Control>();
            for (int i = items.Count - 1; i >= 0; i--)
            {
                var row = new MonitorItemRow(items[i], false);
                KeepRowBaseline(row);
                row.MoveUp += Row_MoveUp; row.MoveDown += Row_MoveDown;
                rows.Add(row);
            }
            rowsPanel.Controls.AddRange(rows.ToArray());
            
            return block;
        }

        // ★ 这四个处理器订阅的是自定义事件（MonitorGroupHeader.MoveUp / MonitorItemRow.MoveUp 等），
        //   事件委托的 sender 形参在 .NET 里本来就可以是 null（EventHandler 的约定）。
        //   改成 `object? sender` 与 .NET 事件签名一致：既能匹配委托类型消除 CS8622，
        //   也不会因为「非空形参」而新增 CS8604（sender 不往下传）。
        //   ★ 处理器内部依旧用模式匹配收窄（`sender is Control r`），null 时自然不做事，
        //     运行期行为不变。
        private void GroupHeader_MoveUp(object? sender, EventArgs e) { if (sender is MonitorGroupHeader h && h.Tag is GroupBlock b) MoveControl(b, -1); }
        private void GroupHeader_MoveDown(object? sender, EventArgs e) { if (sender is MonitorGroupHeader h && h.Tag is GroupBlock b) MoveControl(b, 1); }
        private void Row_MoveUp(object? sender, EventArgs e) { if (sender is Control r) MoveControl(r, -1); }
        private void Row_MoveDown(object? sender, EventArgs e) { if (sender is Control r) MoveControl(r, 1); }
        
        private void MoveControl(Control c, int dir)
        {
            var p = c.Parent as ScrollableControl; if (p == null) return;
            
            // [Fix] 防止 WinForms 自动滚动跳动
            p.SuspendLayout();
            var scroll = p.AutoScrollPosition;
            
            int idx = p.Controls.GetChildIndex(c); 
            int newIdx = idx - dir; 
            if (newIdx >= 0 && newIdx < p.Controls.Count)
            {
                p.Controls.SetChildIndex(c, newIdx);
                _hasUserEdits = true;
                _dirtySinceLastCollect = true;
            }

            p.AutoScrollPosition = new Point(Math.Abs(scroll.X), Math.Abs(scroll.Y));
            p.ResumeLayout(false);
            p.PerformLayout();
        }

        private void SaveToWorkingList(bool? isFilteredOverride = null)
        {
            if (_workingList == null) return;

            SyncUIToWorkingList();

            if (_isTaskbarTab)
            {
                bool isFiltered = isFilteredOverride ?? _chkOnlyVisible.Checked;

                if (isFiltered)
                {
                    var uiRows = _container.Controls.Cast<Control>().Reverse().OfType<MonitorItemRow>().ToList();
                    var newVisibleList = uiRows.Select(r => r.Config).ToList();
                    
                    var fullList = _workingList.OrderBy(x => x.TaskbarSortIndex).ToList();
                    var oldVisibleList = fullList.Where(x => newVisibleList.Contains(x)).ToList();

                    var lcs = GetLCS(oldVisibleList, newVisibleList);
                    var anchors = new HashSet<MonitorItemConfig>(lcs);

                    var backbone = new List<MonitorItemConfig>();
                    foreach (var item in fullList)
                    {
                        if (!newVisibleList.Contains(item) || anchors.Contains(item))
                        {
                            backbone.Add(item);
                        }
                    }

                    int insertCursor = 0;
                    foreach (var item in newVisibleList)
                    {
                        if (anchors.Contains(item))
                        {
                            int idx = backbone.IndexOf(item);
                            if (idx >= 0) insertCursor = idx + 1;
                        }
                        else
                        {
                            if (insertCursor > backbone.Count) insertCursor = backbone.Count;
                            backbone.Insert(insertCursor, item);
                            insertCursor++;
                        }
                    }

                    for (int i = 0; i < backbone.Count; i++) backbone[i].TaskbarSortIndex = i;
                }
                else
                {
                    var uiRows = _container.Controls.Cast<Control>().Reverse().OfType<MonitorItemRow>().ToList();
                    for(int i=0; i<uiRows.Count; i++) uiRows[i].Config.TaskbarSortIndex = i;
                }
            }
            else
            {
                int idx = 0;
                var blocks = _container.Controls.Cast<Control>().Reverse().OfType<GroupBlock>();
                foreach (var block in blocks)
                {
                    // ★★★ [按卡拆组] 判定基准是「输入框初值」, 不是「当前默认标题」 ★★★
                    //   Task 3.3 把初值改成了显卡简称之后, 如果这里还拿「当前默认标题」比,
                    //   用户什么都没改就会把当时的简称写进 GroupAliases 并永久固化
                    //   (标题从此不再跟随显卡简称变化)。
                    string input = block.Header.InputAlias.Inner.Text.Trim();
                    string initial = block.Header.InputInitial;
                    if (!_initialGroupText.TryGetValue(block.Header.GroupKey, out var firstText))
                        _initialGroupText[block.Header.GroupKey] = firstText = initial;
                    initial = firstText;

                    if (string.Equals(input, initial, StringComparison.Ordinal))
                    {
                        if (_initialAliases != null && _initialAliases.TryGetValue(block.Header.GroupKey, out var originalAlias)) Config.GroupAliases[block.Header.GroupKey] = originalAlias;
                        else Config.GroupAliases.Remove(block.Header.GroupKey);
                        // 用户没动过 -> GroupAliases 保持原样 (既有的别名不删, 也没有的不加)
                    }
                    else if (!string.IsNullOrEmpty(input))
                    {
                        // 用户改过 -> 保存新别名
                        Config.GroupAliases[block.Header.GroupKey] = input;
                    }
                    else
                    {
                        // 用户清空了 -> 回到分组默认标题
                        Config.GroupAliases.Remove(block.Header.GroupKey);
                    }

                    foreach (MonitorItemRow row in block.RowsPanel.Controls.Cast<Control>().Reverse())
                        row.Config.SortIndex = idx++;
                }
            }
        }

        /// <summary>
        /// 把「跟随任务栏」复选框同步成配置里的值。
        /// <para>★ 同步期间必须**抑制回写**：否则这次程序化赋值会触发
        ///   <c>CheckedChanged</c>，被当成"用户改了"并写回配置 ——
        ///   而主标签页上这个复选框是不可见的，用户根本不知道自己动过它。</para>
        /// <para>★ 用户已经改过它时**不覆盖**：这时控件上的值才是用户的选择。</para>
        /// </summary>
        private void SyncLinkHorizontalFromConfig()
        {
            if (Config == null) return;
            if (_linkHorizontalEdited) return;

            using (BeginSuppressWriteBack())
            {
                _chkLinkHorizontal.Checked = Config.HorizontalFollowsTaskbar;
            }
        }

        internal void ResetEditTrackingAfterCommit()
        {
            _hasUserEdits = false;
            _dirtySinceLastCollect = false;
            _linkHorizontalEdited = false;
            _initialAliases = Config != null ? new Dictionary<string, string>(Config.GroupAliases) : null;
            _initialGroupText.Clear();
            _rowBaselines.Clear();
            _lastDataSignature = "";
        }

        public override void Save()
        {
            CommitMonitorEdits();
            _dirtySinceLastCollect = false;
        }

        private bool _hasUserEdits;
        private bool _dirtySinceLastCollect;
        private readonly Dictionary<string, (string Name, string Stored, string Short, string StoredShort)> _rowBaselines = new();
        private void KeepRowBaseline(MonitorItemRow row)
        {
            if (!_rowBaselines.TryGetValue(row.Config.Key, out var baseline)) _rowBaselines[row.Config.Key] = baseline = row.EditBaseline;
            row.SetEditBaseline(baseline);
        }
        private Dictionary<string, string>? _initialAliases;
        private readonly Dictionary<string, string> _initialGroupText = new();
        internal void NoteUserEdit(Control control)
        {
            if (control == _chkLinkHorizontal)
            {
                _hasUserEdits = true;
                _dirtySinceLastCollect = true;
                return;
            }
            for (Control? parent = control; parent != null && parent != this; parent = parent.Parent)
                if (parent is MonitorItemRow or MonitorGroupHeader)
                {
                    _hasUserEdits = true;
                    _dirtySinceLastCollect = true;
                    break;
                }
        }

        public override void CollectDraftEdits()
        {
            if (_hasUserEdits && _dirtySinceLastCollect)
            {
                CommitMonitorEdits();
                _dirtySinceLastCollect = false;
            }
        }

        private void CommitMonitorEdits()
        {
            if (!_isLoaded || Config == null || _workingList == null) return;
            
            SaveToWorkingList();
            
            // ★ W3：只有在用户**真的**改过时才提交复选框的值。
            //   没改过时提交控件值 = 把那个不可见、停留在 false 的复选框写进配置，
            //   用户的 true 被静默改成 false。
            bool linkHorizontal = _linkHorizontalEdited
                ? _chkLinkHorizontal.Checked
                : Config.HorizontalFollowsTaskbar;

            // Delegate logic to SettingsOperations
            SettingsChanger.UpdateMonitorList(Config, _workingList, linkHorizontal);
        }

        private List<MonitorItemConfig> GetLCS(List<MonitorItemConfig> list1, List<MonitorItemConfig> list2)
        {
            if (list1.Count == list2.Count && list1.SequenceEqual(list2))
                return new List<MonitorItemConfig>(list1);

            int n = list1.Count; int m = list2.Count;
            if (n == 0 || m == 0) return new List<MonitorItemConfig>();

            int[,] dp = new int[n + 1, m + 1];
            for (int i = 1; i <= n; i++) {
                for (int j = 1; j <= m; j++) {
                    if (list1[i - 1] == list2[j - 1]) dp[i, j] = dp[i - 1, j - 1] + 1;
                    else dp[i, j] = Math.Max(dp[i - 1, j], dp[i, j - 1]);
                }
            }
            var lcs = new List<MonitorItemConfig>();
            int x = n, y = m;
            while (x > 0 && y > 0) {
                if (list1[x - 1] == list2[y - 1]) { lcs.Add(list1[x - 1]); x--; y--; }
                else if (dp[x - 1, y] > dp[x, y - 1]) x--; else y--;
            }
            lcs.Reverse();
            return lcs;
        }

        private class GroupBlock : Panel
        {
            public MonitorGroupHeader Header { get; }
            public Panel RowsPanel { get; }
            public GroupBlock(MonitorGroupHeader header, Panel rowsPanel)
            {
                Header = header; RowsPanel = rowsPanel;
                Dock = DockStyle.Top; AutoSize = true;
                Padding = UIUtils.S(new Padding(0, 0, 0, 20));
                var card = new LiteCard { Dock = DockStyle.Top };
                card.Controls.Add(rowsPanel); card.Controls.Add(header);
                Controls.Add(card);
            }
        }
    }
}
