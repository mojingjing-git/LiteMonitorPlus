using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq; 
using System.Windows.Forms;
using System.Threading.Tasks;
using LiteMonitor.src.Core;
using LiteMonitor.src.UI.Controls;

namespace LiteMonitor.src.UI.SettingsPage
{
    public class TaskbarPage : SettingsPageBase
    {
        internal Action? ChooseMetrics { get; set; }

        private Panel _container;
        private List<Control> _customColorInputs = new List<Control>();
        private List<Control> _customLayoutInputs = new List<Control>();
        // ★ _styleCombo / _cbFont 在构造函数里经 InitializeUI() → CreateGeneralGroup() /
        //   CreateLayoutGroup() 同步创建，编译器看不到这条赋值链，于是在构造函数出口
        //   （23 行）报 CS8618。`= null!` 只是声明占位，运行时构造函数返回前它们已赋值，
        //   运行期行为不变。
        private Control _styleCombo = null!;

        // 类型名称修正为 LiteComboBox
        private LiteComboBox _cbFont = null!;
        private Task<List<string>> _taskFonts;

        public TaskbarPage()
        {
            this.BackColor = UIColors.MainBg;
            this.Dock = DockStyle.Fill;
            this.Padding = new Padding(0);
            _container = new BufferedPanel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(20) }; 
            this.Controls.Add(_container);

            // 1. 启动后台任务 (字体扫描)
            _taskFonts = Task.Run(() => {
                try {
                    return FontFamily.Families.Select(f => f.Name).ToList();
                } catch {
                    return new List<string> { Settings.DEFAULT_TB_FONT };
                }
            });

            // 2. 立即构建 UI (此时 Config 为 null，必须安全访问)
            InitializeUI();
        }

        private void InitializeUI()
        {
            CreateGeneralGroup(); 
            CreateLayoutGroup();
            CreateColorGroup();   
        }

        public override void OnShow()
        {
            base.OnShow();
            if (Config == null) return;
            
            // 3. 异步填充字体
            PopulateFonts();
        }

        private async void PopulateFonts()
        {
            if (_cbFont == null || _cbFont.Inner.Items.Count > 5) return; 

            var fonts = await _taskFonts;

            // ★ 页面可能在 await 期间被释放（设置窗体关闭 ⇒ DisposeCachedPages 释放全部页面）。
            //   此时继续操作控件没有意义；而且 async void 的未捕获异常会经
            //   SynchronizationContext 重新抛出 ⇒ 直接崩进程。
            if (IsDisposed) return;

            // ★★★ 锁定布局 ★★★
            this.SuspendLayout();
            try
            {
                string current = Config.TaskbarFontFamily ?? Settings.DEFAULT_TB_FONT;
                if (!fonts.Contains(current)) fonts.Insert(0, current);

                _cbFont.Inner.BeginUpdate();
                _cbFont.Inner.Items.Clear();
                // 优化：使用 AddRange (如果你的 Inner 是标准 ComboBox)
                _cbFont.Inner.Items.AddRange(fonts.ToArray());

                if (fonts.Contains(current)) _cbFont.Inner.SelectedItem = current;
                else if (_cbFont.Inner.Items.Count > 0) _cbFont.Inner.SelectedIndex = 0;
                _cbFont.Inner.EndUpdate();
            }
            catch (Exception ex)
            {
                // ★ 字体加载失败不该让设置页崩掉。
                //   async void 的未捕获异常会经 SynchronizationContext 重新抛出 ⇒ 直接崩进程，
                //   所以这里必须兜住（与 SystemHardwarPage.PopulateAsyncData 同一口径）。
                Debug.WriteLine("字体列表加载失败: " + ex.Message);
            }
            finally
            {
                // ★ 页面可能已释放 —— 此时不要碰控件。
                if (!IsDisposed)
                {
                    this.ResumeLayout(true);
                    // 强制刷新一次布局，解决异步加载字体导致底部留白未被正确计算的问题
                    _container.PerformLayout();
                }
            }
        }

        public override void Save()
        {
            base.Save();
            if(Config != null) TaskbarRenderer.ReloadStyle(Config);
        }

        private void CreateGeneralGroup()
        {
            var group = new LiteSettingsGroup(LanguageManager.T("Menu.TaskbarSettings"));
            group.AddLink(LanguageManager.T("Menu.MonitorItemDisplay"),
                LanguageManager.T("Menu.ChooseTaskbarMetrics"), () => ChooseMetrics?.Invoke());

            // ★★★ 修复：增加 Config? 判空和默认值 ★★★
            var chkShow = group.AddToggle(this, "Menu.TaskbarShow", 
                () => Config?.ShowTaskbar ?? true, 
                v => { if(Config!=null) Config.ShowTaskbar = v; });
            chkShow.CheckedChanged += (s, e) => { if(Config!=null) EnsureSafeVisibility(null, null, chkShow); };

            // Style Combo
            var combo = group.AddComboIndex(this, "Menu.TaskbarStyle",
                new[] { LanguageManager.T("Menu.TaskbarStyleBold"), LanguageManager.T("Menu.TaskbarStyleRegular") },
                // UI: 0=Bold, 1=Regular | Config: 1=Bold, 0=Regular
                () => (Config?.TaskbarPresetStyle ?? 1) == 1 ? 0 : 1,
                idx => { if (Config != null) Config.TaskbarPresetStyle = (idx == 0) ? 1 : 0; }
            );
            _styleCombo = combo; 
            _styleCombo.Enabled = !(Config?.TaskbarCustomLayout ?? false);

            // V3 DirectComposition 任务栏视觉风格
            group.AddComboPair(this, LanguageManager.T("Menu.TaskbarVisualStyle"),
                new object[]
                {
                    new { Label = LanguageManager.T("Menu.TaskbarVisualStyleClean"), Value = "Clean" },
                    new { Label = LanguageManager.T("Menu.TaskbarVisualStyleGlassPill"), Value = "GlassPill" },
                    new { Label = LanguageManager.T("Menu.TaskbarVisualStyleMiniSparkline"), Value = "MiniSparkline" }
                },
                () => string.IsNullOrWhiteSpace(Config?.TaskbarVisualStyle) ? "Clean" : Config!.TaskbarVisualStyle,
                v => { if (Config != null) Config.TaskbarVisualStyle = string.IsNullOrWhiteSpace(v) ? "Clean" : v; });
            group.AddHint(LanguageManager.T("Menu.TaskbarVisualStyleHint"));

            group.AddToggle(this, "Menu.TaskbarSingleLine", () => Config?.TaskbarSingleLine ?? false, v => { if(Config!=null) Config.TaskbarSingleLine = v; });
            group.AddToggle(this, "Menu.TaskbarHoverShowAll", () => Config?.TaskbarHoverShowAll ?? false, v => { if (Config != null) Config.TaskbarHoverShowAll = v; });
            group.AddToggle(this, "Menu.ClickThrough", () => Config?.TaskbarClickThrough ?? false, v => { if(Config!=null) Config.TaskbarClickThrough = v; });
           
            // Monitor Selection
            var screens = Screen.AllScreens;
            var screenNames = screens.Select((s, i) => $"{i + 1}: {s.DeviceName.Replace(@"\\.\DISPLAY", "Display ")}{(s.Primary ? " [Main]" : "")}").ToList();
            screenNames.Insert(0, LanguageManager.T("Menu.Auto"));
            
            group.AddComboIndex(this, "Menu.TaskbarMonitor", screenNames.ToArray(), 
                () => {
                    if (string.IsNullOrEmpty(Config?.TaskbarMonitorDevice)) return 0;
                    var idx = Array.FindIndex(screens, s => s.DeviceName == Config.TaskbarMonitorDevice);
                    return idx >= 0 ? idx + 1 : 0;
                },
                idx => {
                    if (Config == null) return;
                    if (idx == 0) Config.TaskbarMonitorDevice = ""; 
                    else Config.TaskbarMonitorDevice = screens[idx - 1].DeviceName;
                }
            );

            // Double Click Action
            string[] actions = { 
                LanguageManager.T("Menu.ActionToggleVisible"),
                LanguageManager.T("Menu.ActionTaskMgr"), 
                LanguageManager.T("Menu.ActionSettings"),
                LanguageManager.T("Menu.ActionTrafficHistory"),
                LanguageManager.T("Menu.CleanMemory"),
                LanguageManager.T("Menu.OpenWeb")
            };
            group.AddComboIndex(this, "Menu.DoubleClickAction", actions,
                () => Config?.TaskbarDoubleClickAction ?? 0,
                idx => { if(Config!=null) Config.TaskbarDoubleClickAction = idx; }
            );

            group.AddComboIndex(this, "Menu.TaskbarAlign",
                new[] { LanguageManager.T("Menu.TaskbarAlignRight"), LanguageManager.T("Menu.TaskbarAlignLeft") },
                () => (Config?.TaskbarAlignLeft ?? false) ? 1 : 0,
                idx => { if(Config!=null) Config.TaskbarAlignLeft = (idx == 1); }
            );

            group.AddInt(this, "Menu.TaskbarOffset", "px", 
                () => Config?.TaskbarManualOffset ?? 0, 
                v => { if(Config!=null) Config.TaskbarManualOffset = v; });

            group.AddHint(LanguageManager.T("Menu.TaskbarAlignTip"));
            AddGroupToPage(group);
        }

        private void CreateLayoutGroup()
        {
            var group = new LiteSettingsGroup(LanguageManager.T("Menu.TaskbarCustomLayout")); 
            _customLayoutInputs.Clear();

            var chk = group.AddToggle(this, "Menu.TaskbarCustomLayout", 
                () => Config?.TaskbarCustomLayout ?? false, 
                v => { if(Config!=null) Config.TaskbarCustomLayout = v; });
            chk.CheckedChanged += (s, e) => {
                foreach(var c in _customLayoutInputs) c.Enabled = chk.Checked;
                if (_styleCombo != null) 
                {
                    _styleCombo.Enabled = !chk.Checked;
                }
            };

            void AddL(Control ctrl) {
                _customLayoutInputs.Add(ctrl);
                ctrl.Enabled = Config?.TaskbarCustomLayout ?? false;
            }

            // ★★★ 字体 ComboBox (LiteComboBox) ★★★
            var initialFonts = new List<string> { Settings.DEFAULT_TB_FONT };
            _cbFont = (LiteComboBox)group.AddCombo(this, "Menu.TaskbarFont", initialFonts, 
                () => Config?.TaskbarFontFamily ?? Settings.DEFAULT_TB_FONT, 
                v => { if(Config!=null && Config.TaskbarCustomLayout) Config.TaskbarFontFamily = v; }
            );
            AddL(_cbFont);

            group.AddHint(LanguageManager.T("Menu.TaskbarCustomLayoutTip"));

            AddL(group.AddDouble(this, "Menu.TaskbarFontSize", "pt", 
                () => Config?.TaskbarFontSize ?? Settings.DEFAULT_TB_SIZE_REGULAR, 
                v => { if(Config!=null && Config.TaskbarCustomLayout) Config.TaskbarFontSize = (float)v; }));
            
            AddL(group.AddToggle(this, "Menu.TaskbarFontBold", 
                () => Config?.TaskbarFontBold ?? false, 
                v => { if (Config != null && Config.TaskbarCustomLayout) Config.TaskbarFontBold = v; }));


            AddL(group.AddInt(this, "Menu.TaskbarItemSpacing", "px", 
                () => Config?.TaskbarItemSpacing ?? Settings.DEFAULT_TB_GAP, 
                v => { if(Config!=null && Config.TaskbarCustomLayout) Config.TaskbarItemSpacing = v; }));
            
            AddL(group.AddInt(this, "Menu.TaskbarInnerSpacing", "px", 
                () => Config?.TaskbarInnerSpacing ?? Settings.DEFAULT_TB_INNER_REGULAR, 
                v => { if(Config!=null && Config.TaskbarCustomLayout) Config.TaskbarInnerSpacing = v; }));
            
            AddL(group.AddInt(this, "Menu.TaskbarVerticalPadding", "px", 
                () => Config?.TaskbarVerticalPadding ?? Settings.DEFAULT_TB_VOFF, 
                v => { if(Config!=null && Config.TaskbarCustomLayout) Config.TaskbarVerticalPadding = v; }));

            AddGroupToPage(group);
        }

        private void CreateColorGroup()
        {
            var group = new LiteSettingsGroup(LanguageManager.T("Menu.TaskbarCustomColors"));
            _customColorInputs.Clear();

            var chkColor = group.AddToggle(this, "Menu.TaskbarCustomColors", 
                () => Config?.TaskbarCustomStyle ?? false, 
                v => { if(Config!=null) Config.TaskbarCustomStyle = v; });
            
            chkColor.CheckedChanged += (s, e) => {
                foreach(var c in _customColorInputs) c.Enabled = chkColor.Checked;
            };

            // Color Picker Tool
            var tbResult = new LiteUnderlineInput("#000000", "", "", 65, null, HorizontalAlignment.Center);
            tbResult.Padding = UIUtils.S(new Padding(0, 5, 0, 1)); 
            tbResult.Inner.ReadOnly = true; 
            var btnPick = new LiteSortBtn(LanguageManager.T("Menu.ScreenColorPickerShort")); 
            btnPick.Location = new Point(UIUtils.S(70), UIUtils.S(1));
            btnPick.Click += (s, e) => {
                // ★ Screen.PrimaryScreen 在「无显示器 / 显示器热插拔 / 远程会话」下**真的可能为 null**
                //   （WinForms 文档明确说明），原来这里直接解引用会在取色窗口弹出瞬间抛
                //   NullReferenceException，被全局异常处理吞掉、用户只看到「点了没反应」。
                //   ★ 先取到局部变量再判空：顺带避免了原来连续两次读 Screen.PrimaryScreen
                //     可能拿到两块不同屏幕的竞态。
                //   ★ 这里用空值早退是安全的：这是按钮点击事件（不是自绘回调），
                //     没有 e.Handled 之类必须保证的语义，取色窗打不开时本次点击本就没有后续动作。
                var screen = Screen.PrimaryScreen;
                if (screen == null)
                {
                    MessageBox.Show(
                        string.Format(LanguageManager.T("Menu.PreferenceUnavailable"), LanguageManager.T("Menu.ScreenColorPicker")),
                        "LiteMonitor++",
                        MessageBoxButtons.OK);
                    return;
                }
                using (Form f = new Form { FormBorderStyle = FormBorderStyle.None, WindowState = FormWindowState.Maximized, TopMost = true, Cursor = Cursors.Cross })
                {
                    Bitmap bmp = new Bitmap(screen.Bounds.Width, screen.Bounds.Height);
                    using (Graphics g = Graphics.FromImage(bmp)) g.CopyFromScreen(0, 0, 0, 0, bmp.Size);
                    f.BackgroundImage = bmp;
                    f.MouseClick += (ms, me) => {
                        Color c = bmp.GetPixel(me.X, me.Y);
                        string hex = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
                        tbResult.Inner.Text = hex;
                        f.Close();
                        if (MessageBox.Show(string.Format("{0} {1}?", LanguageManager.T("Menu.ScreenColorPickerTip"), hex), "LiteMonitor++", MessageBoxButtons.YesNo) == DialogResult.Yes)
                        {
                            if (Config != null) Config.TaskbarColorBg = hex;
                            foreach (var control in _customColorInputs)
                                if (control is LiteColorInput ci && ci.Input.Inner.Tag?.ToString() == "Menu.BackgroundColor") { ci.HexValue = hex; break; }
                        }
                    };
                    f.ShowDialog();
                }
            };
            Panel toolCtrl = new Panel { Size = new Size(UIUtils.S(96), UIUtils.S(26)) };
            toolCtrl.Controls.Add(tbResult); toolCtrl.Controls.Add(btnPick);
            group.AddItem(new LiteSettingsItem(LanguageManager.T("Menu.ScreenColorPicker"), toolCtrl));
            group.AddHint(LanguageManager.T("Menu.TaskbarCustomTip"));

            void AddC(string key, Func<string> get, Action<string> set)
            {
                var c = group.AddColor(this, key, get, set);
                c.Input.Inner.Tag = key; 
                c.Enabled = Config?.TaskbarCustomStyle ?? false;
                _customColorInputs.Add(c);
            }

            AddC("Menu.BackgroundColor", () => Config?.TaskbarColorBg ?? "#000000", v => { if(Config!=null) Config.TaskbarColorBg = v; });
            AddC("Menu.LabelColor", () => Config?.TaskbarColorLabel ?? "#FFFFFF", v => { if(Config!=null) Config.TaskbarColorLabel = v; });
            AddC("Menu.ValueSafeColor", () => Config?.TaskbarColorSafe ?? "#00FF00", v => { if(Config!=null) Config.TaskbarColorSafe = v; });
            AddC("Menu.ValueWarnColor", () => Config?.TaskbarColorWarn ?? "#FFFF00", v => { if(Config!=null) Config.TaskbarColorWarn = v; });
            AddC("Menu.ValueCritColor", () => Config?.TaskbarColorCrit ?? "#FF0000", v => { if(Config!=null) Config.TaskbarColorCrit = v; });

            AddGroupToPage(group);
        }

        private void AddGroupToPage(LiteSettingsGroup group)
        {
            var wrapper = new Panel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 0, 0, 20) };
            wrapper.Controls.Add(group);
            _container.Controls.Add(wrapper);
            _container.Controls.SetChildIndex(wrapper, 0);
        }
    }
}
