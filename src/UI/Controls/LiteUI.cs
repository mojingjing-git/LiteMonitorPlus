using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.Windows.Forms;
using LiteMonitor.src.Core; // 确保引用了 UIUtils
using LiteMonitor.src.UI.SettingsPage;

namespace LiteMonitor.src.UI.Controls
{
    /// <summary>
    /// 设置控件的<b>统一取色表</b>。
    ///
    /// <para>★ F14b（issue #437 暗色半项）之前的样子：只有 12 个 <c>public static</c> 色值字段，
    ///   且写死了一套浅色（证据锚点：本文件当时的第 9-25 行，F00 基线核验未漂移）。
    ///   于是"暗色"没有任何落脚点：即使把页面背景改成深色，各处散落的
    ///   <c>Color.White</c> / <c>Color.Gray</c> / <c>Color.LightGray</c> 硬编码
    ///   会让结果停留在"页面变黑了、输入框还是白的"这种半吊子状态。</para>
    ///
    /// <para>★ 现在的做法：<see cref="LiteMonitor.src.UI.SettingsPage.SettingsThemePalette"/>
    ///   定义了浅色/深色两组<b>同名同义</b>的槽位（含禁用/选中/错误/提示/菜单/预览等边界状态），
    ///   由 <see cref="LiteMonitor.src.UI.SettingsPage.SettingsThemeManager.PushToUIColors(SettingsThemePalette)"/>
    ///   把当前那一组推送到本类的静态字段上。控件**一律从这里取色**，不许再写死某个 RGB ——
    ///   换深浅时只需要推一份新的调色板，不需要改任何一个控件。</para>
    ///
    /// <para>★ 字段依旧可变（不是属性），是为了给兼容层与既有绘制代码留最小改动面；
    ///   唯一合法的写入者是主题管理器。</para>
    /// </summary>
    public static class UIColors
    {
        public static Color MainBg = Color.FromArgb(243, 243, 243);
        public static Color SidebarBg = Color.FromArgb(240, 240, 240);
        public static Color CardBg = Color.White;
        public static Color Border = Color.FromArgb(220, 220, 220);
        public static Color Primary = Color.FromArgb(0, 120, 215);
        public static Color TextMain = Color.FromArgb(32, 32, 32);
        public static Color TextSub = Color.FromArgb(90, 90, 90);
        public static Color GroupHeader = Color.FromArgb(248, 249, 250); 
        
        public static Color NavSelected = Color.FromArgb(230, 230, 230); 
        public static Color NavHover = Color.FromArgb(235, 235, 235);

        public static Color TextWarn = Color.FromArgb(215, 145, 0); 
        public static Color TextCrit = Color.FromArgb(220, 50, 50); 

        // =====================================================================
        // ★ F14b 补齐的语义槽位（浅色取值沿用修复前的硬编码 ⇒ 现有体验不变，
        //   深色取值由 SettingsThemePalette.Dark 提供）
        // =====================================================================

        /// <summary>卡片/面板的次级面（表格内的滚动容器等）。此前各处硬编码 <c>Color.White</c>。</summary>
        public static Color SurfaceBg = Color.White;

        /// <summary>文本输入框底色。此前 <c>LiteUnderlineInput</c> 硬编码 <c>Color.White</c>。</summary>
        public static Color InputBg = Color.White;

        /// <summary>文本输入框文字色。此前由 <c>UIColors.TextSub</c> 顶替。</summary>
        public static Color InputText = Color.FromArgb(32, 32, 32);

        /// <summary>输入框下划线（未聚焦）。此前硬编码 <c>Color.LightGray</c>。</summary>
        public static Color InputLine = Color.LightGray;

        /// <summary>输入框下划线（聚焦）。此前硬编码 <c>UIColors.Primary</c>。</summary>
        public static Color InputLineFocused = Color.FromArgb(0, 120, 215);

        /// <summary>禁用文字 —— ★ 边界状态：要还能读清，但不能看着像可执行。</summary>
        public static Color TextDisabled = Color.FromArgb(150, 150, 150);

        /// <summary>行分隔线（比 <see cref="Border"/> 更淡）。此前硬编码 <c>Color.FromArgb(240,240,240)</c>。</summary>
        public static Color Separator = Color.FromArgb(240, 240, 240);

        /// <summary>说明行（<see cref="LiteHintRow"/> / <see cref="LiteNote"/>）文字。此前硬编码 <c>Color.Gray</c>。</summary>
        public static Color Hint = Color.Gray;

        /// <summary>下拉列表/菜单底色 —— ★ 边界状态。此前硬编码 <c>Color.White</c>。</summary>
        public static Color MenuBg = Color.White;

        /// <summary>下拉列表/菜单文字。</summary>
        public static Color MenuText = Color.FromArgb(32, 32, 32);

        /// <summary>下拉列表/菜单选中项底色 —— ★ 边界状态（系统默认的深蓝在深色主题下会糊成一片）。</summary>
        public static Color MenuSelectedBg = Color.FromArgb(0, 120, 215);

        /// <summary>下拉列表/菜单选中项文字 —— ★ 边界状态。</summary>
        public static Color MenuSelectedText = Color.White;

        /// <summary>主题预览画布底色 —— ★ 边界状态。</summary>
        public static Color PreviewBg = Color.FromArgb(249, 249, 249);

        /// <summary>告警横幅底色 —— ★ 边界状态（"配置无法保存"提示条）。</summary>
        public static Color BannerBg = Color.FromArgb(255, 248, 230);

        /// <summary>告警横幅文字（在 <see cref="BannerBg"/> 之上必须读得清）。</summary>
        public static Color BannerText = Color.FromArgb(215, 145, 0);

        /// <summary>强调色的悬停态（<see cref="LiteLink"/> 的 hover）。</summary>
        public static Color PrimaryHover = Color.FromArgb(0, 100, 190);

        /// <summary>
        /// 当前生效的整份调色板（可能为 null —— 主题管理器还没推送过）。
        /// <para>★ 需要从 paint 里读多个槽位的控件优先读它，避免逐字段漏读。</para>
        /// </summary>
        public static LiteMonitor.src.UI.SettingsPage.SettingsThemePalette? CurrentPalette;
    }

    public class LiteActionRow : Panel
    {
        public Label Label { get; private set; }
        public Control RightControl { get; private set; }

        public LiteActionRow(string title, Control rightControl)
        {
            this.Height = UIUtils.S(40);
            this.Margin = new Padding(0); // Full width item
            this.Padding = new Padding(0);

            Label = new Label { 
                Text = title, 
                AutoSize = true, 
                Font = UIFonts.Regular(9F), 
                ForeColor = UIColors.TextSub, // Slightly gray for descriptions/tips
                TextAlign = ContentAlignment.MiddleLeft 
            };

            RightControl = rightControl;
            
            this.Controls.Add(RightControl);
            this.Controls.Add(Label);

            this.Layout += (s, e) => {
                int mid = this.Height / 2;
                var labelPos = new Point(UIUtils.S(0), mid - Label.Height / 2); // Indent slightly
                if (Label.Location != labelPos) Label.Location = labelPos;
                
                // Position RightControl on the right
                if (RightControl.Dock != DockStyle.Fill && RightControl.Dock != DockStyle.Top && RightControl.Dock != DockStyle.Bottom)
                {
                    var rightPos = new Point(this.Width - RightControl.Width - UIUtils.S(5), mid - RightControl.Height / 2);
                    if (RightControl.Location != rightPos) RightControl.Location = rightPos;
                }
            };
        }
    }

    public class LiteThresholdRow : Panel
    {
        /// <summary>
        /// 阈值钳制回调：把用户输入的原始值钳制到**该指标类型**的合法范围。
        /// 返回 (钳制后的值, 提示文案)；文案为 null 时由本行用通用文案兜底。
        /// <para>★ 通用控件层**不猜**各类型的上下限（MB/s 的上限是场景相关的，
        ///   猜一个只会误伤用户的合法配置）—— 合理范围由页面（ThresholdPage）提供。</para>
        /// </summary>
        public delegate (double Value, string? Hint) ThresholdClamp(double raw);

        private const int RowHeightNormal = 40;
        private const int RowHeightWithHint = 62;

        /// <summary>行内提示（钳制 / 不变量被触发时显示）—— 改值必须让用户看见。</summary>
        private Label? _hintLabel;

        /// <summary>
        /// 告警值输入框。
        /// <para>★ 暴露出来是为了让防回退探针能对**真实的行**做端到端回归
        ///   （粘非法文本 → 离场 ⇒ 配置不能被静默改成 0），
        ///   而不是把绑定逻辑在探针里抄一份 —— 抄的那份会跟实现漂移。</para>
        /// </summary>
        public LiteNumberInput WarnInput { get; }

        /// <summary>严重值输入框（同 <see cref="WarnInput"/> 的理由）。</summary>
        public LiteNumberInput CritInput { get; }

        /// <summary>
        /// 当前行内提示的文本（没有提示时为 null）。
        /// <para>★ 供防回退探针与诊断使用 —— 「钳制必须看得见」这条需要能被机器验证，
        ///   而不是靠人眼看。</para>
        /// </summary>
        public string? HintText => (_hintLabel != null && _hintLabel.Visible) ? _hintLabel.Text : null;

        public LiteThresholdRow(SettingsPageBase page, string title, string unit, ValueRange range, ThresholdClamp? clamp = null)
        {
            this.Height = UIUtils.S(RowHeightNormal);
            this.Margin = new Padding(0);
            this.Padding = new Padding(0);

            // Title
            var lblTitle = new Label {
                Text = title, AutoSize = true, 
                Font = UIFonts.Regular(9F), ForeColor = UIColors.TextMain,
                TextAlign = ContentAlignment.MiddleLeft
            };
            this.Controls.Add(lblTitle);

            // Right Container
            var rightBox = new FlowLayoutPanel {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight, WrapContents = false, 
                BackColor = Color.Transparent, Padding = new Padding(0)
            };

            // Inputs
            var inputWarn = new LiteNumberInput(range.Warn.ToString(), unit, LanguageManager.T("Menu.ValueWarnColor"), 140, UIColors.TextWarn);
            inputWarn.Padding = UIUtils.S(new Padding(0, 5, 0, 1));
            
            var arrow = new Label { Text = ">", AutoSize = true, ForeColor = UIColors.InputLine, Font = UIFonts.Regular(9F), Margin = UIUtils.S(new Padding(5, 4, 5, 0)) };
            
            var inputCrit = new LiteNumberInput(range.Crit.ToString(), unit, LanguageManager.T("Menu.ValueCritColor"), 140, UIColors.TextCrit);
            inputCrit.Padding = UIUtils.S(new Padding(0, 5, 0, 1));

            WarnInput = inputWarn;
            CritInput = inputCrit;

            // Immediate Binding
            // ★ W3：与 SettingsUIBuilder 的 8 个 Add* 同一口径 ——
            //   ① 抑制作用域内（程序化改控件）不回写；
            //   ② 解析失败时**不写**（ValueDouble 解析失败返回 0，
            //      粘贴进来的非法文本会把用户的阈值静默改成 0）。
            // ★ 非法文本的**离场回填**由 LiteNumberInput 自己负责
            //   （回填成「最后一个合法值」，不是硬编码 "0"）——
            //   见 LiteNumberInput.TryParseStrict 上方的注释。
            // ★ 不变量：Crit >= Warn —— 这是**结构性**的：
            //   状态判定是 value >= crit → crit，否则 value >= warn → warn；
            //   一旦 Crit < Warn，warn 档就**不可达** ⇒ 用户配的那一档告警直接废掉。
            //   钳制方向：**刚被用户改的那个值保持不变**，另一个被调整
            //   （改 warn 时抬高 crit 以保住 warn 档；改 crit 时压低 warn 以保住两档都有意义）。
            // ★ 任何调整都必须**看得见**（行内提示），不能静默改值。
            void Commit(bool warnSide, double raw)
            {
                double value = raw;
                string? hint = null;

                if (clamp != null)
                {
                    var (clamped, clampHint) = clamp(raw);
                    if (clamped != raw)
                    {
                        value = clamped;
                        hint = clampHint ?? string.Format(
                            System.Globalization.CultureInfo.CurrentCulture,
                            LanguageManager.T("Menu.ThresholdClamped"), clamped);
                        SyncInput(warnSide ? inputWarn : inputCrit, value);
                    }
                }

                if (warnSide)
                {
                    range.Warn = value;
                    if (range.Crit < value)
                    {
                        range.Crit = value;
                        SyncInput(inputCrit, value);
                        hint = string.Format(
                            System.Globalization.CultureInfo.CurrentCulture,
                            LanguageManager.T("Menu.ThresholdCritRaised"), value);
                    }
                }
                else
                {
                    range.Crit = value;
                    if (range.Warn > value)
                    {
                        range.Warn = value;
                        SyncInput(inputWarn, value);
                        hint = string.Format(
                            System.Globalization.CultureInfo.CurrentCulture,
                            LanguageManager.T("Menu.ThresholdWarnLowered"), value);
                    }
                }

                SetHint(hint);
            }

            // 程序化同步另一个输入框：抑制回写，避免与上面的不变量逻辑互相触发。
            void SyncInput(LiteNumberInput input, double value)
            {
                string text = value.ToString(System.Globalization.CultureInfo.CurrentCulture);
                using (page.BeginSuppressWriteBack())
                {
                    if (!string.Equals(input.Inner.Text, text, StringComparison.Ordinal))
                        input.Inner.Text = text;
                }
            }

            inputWarn.Inner.TextChanged += (s, e) => {
                if (page.IsWriteBackSuppressed) return;
                if (!LiteNumberInput.TryParseStrict(inputWarn.Inner.Text, out double w)) return;
                Commit(true, w);
            };
            inputCrit.Inner.TextChanged += (s, e) => {
                if (page.IsWriteBackSuppressed) return;
                if (!LiteNumberInput.TryParseStrict(inputCrit.Inner.Text, out double c)) return;
                Commit(false, c);
            };

            page.RegisterRefresh(() => {
                // ★ 刷新时写入文本会触发 TextChanged —— 那是程序化改动，不能回写。
                using (page.BeginSuppressWriteBack())
                {
                    inputWarn.Inner.Text = range.Warn.ToString();
                    inputCrit.Inner.Text = range.Crit.ToString();
                }

                // ★ 载入时也保证不变量成立（旧配置里可能存着 Crit < Warn）——
                //   改了同样给行内提示，不静默改值。
                if (range.Crit < range.Warn)
                {
                    range.Crit = range.Warn;
                    using (page.BeginSuppressWriteBack())
                    {
                        inputCrit.Inner.Text = range.Crit.ToString();
                    }
                    SetHint(string.Format(
                        System.Globalization.CultureInfo.CurrentCulture,
                        LanguageManager.T("Menu.ThresholdCritRaised"), range.Crit));
                }
                else
                {
                    SetHint(null);
                }
            });

            rightBox.Controls.Add(inputWarn);
            rightBox.Controls.Add(arrow);
            rightBox.Controls.Add(inputCrit);
            this.Controls.Add(rightBox);

            // Layout
            this.Layout += (s, e) => {
                // ★ 有行内提示时，标题与输入框在上半区居中，提示独占下半区。
                int hintH = (_hintLabel != null && _hintLabel.Visible) ? _hintLabel.Height : 0;
                int areaH = this.Height - hintH;
                var titlePos = new Point(UIUtils.S(5), (areaH - lblTitle.Height) / 2);
                if (lblTitle.Location != titlePos) lblTitle.Location = titlePos;
                var boxPos = new Point(this.Width - rightBox.Width - UIUtils.S(5), (areaH - rightBox.Height) / 2);
                if (rightBox.Location != boxPos) rightBox.Location = boxPos;
            };
            
            // Separator Line
            this.Paint += (s, e) => {
                using(var p = new Pen(UIColors.Separator)) e.Graphics.DrawLine(p, 0, Height-1, Width, Height-1);
            };
        }

        /// <summary>
        /// 设置/清除行内提示。
        /// <para>★ 钳制与不变量调整**必须看得见** —— 静默改值是本轮一直在修的病
        ///   （配置被改了而用户不知道）。行高随提示的有无变化，提示不占位时不影响常态布局。</para>
        /// </summary>
        private void SetHint(string? text)
        {
            bool show = !string.IsNullOrEmpty(text);

            if (show)
            {
                if (_hintLabel == null)
                {
                    _hintLabel = new Label
                    {
                        Dock = DockStyle.Bottom,
                        Height = UIUtils.S(18),
                        ForeColor = UIColors.TextWarn,
                        Font = UIFonts.Regular(8F),
                        TextAlign = ContentAlignment.MiddleLeft,
                        Padding = UIUtils.S(new Padding(5, 0, 0, 0)),
                    };
                    this.Controls.Add(_hintLabel);
                }
                _hintLabel.Text = text!;
                _hintLabel.Visible = true;
            }
            else if (_hintLabel != null)
            {
                _hintLabel.Visible = false;
            }

            int targetHeight = UIUtils.S(show ? RowHeightWithHint : RowHeightNormal);
            if (this.Height != targetHeight) this.Height = targetHeight;
        }
    }

    public class LiteHintRow : Panel
    {
        public LiteHintRow(string text, int indent = 0)
        {
            this.Dock = DockStyle.Top;
            this.Margin = new Padding(0);
            this.Padding = UIUtils.S(new Padding(indent, 5, 5, 5));
            this.AutoSize = true;

            var lbl = new Label { 
                Text = text, 
                AutoSize = true, 
                MaximumSize = new Size(UIUtils.S(500), 0), // Limit width to trigger wrap? Actual width set in Layout
                Font = UIFonts.Regular(8F), 
                ForeColor = UIColors.Hint,
                Dock = DockStyle.Fill
            };
            this.Controls.Add(lbl);
            
            // Dynamic Height based on text
            this.Resize += (s, e) => {
                var maxSize = new Size(Math.Max(0, this.Width - this.Padding.Horizontal), 0);
                if (lbl.MaximumSize != maxSize) lbl.MaximumSize = maxSize;
            };
        }
    }

    /// <summary>
    /// 进程内共享的字体。
    ///
    /// ★ 为什么不每次 <c>new Font</c>：
    ///   <see cref="Control.Font"/> 是**借用**关系 —— <c>Control.Dispose()</c> 只把属性置空，
    ///   **不会**释放 Font 实例。于是每次 new 都是一个只靠终结器回收的 GDI 资源：
    ///   打开一次设置页就多出十几个字体对象（每个设置组一个标题字体、每个页面若干标签），
    ///   反复开关就持续累积 —— 这正是 A17「句柄/内存持续增长」要抓的。
    ///
    /// ★ 为什么不手动 Dispose 字体：
    ///   控件可能正在用它绘制；提前释放会画出错字或抛异常。
    ///
    /// ★ 正确做法：同类字体**进程内复用同一实例**（与 <c>MenuManager.GetBoldFont</c> 同一思路）。
    ///   实例只在进程存活期间存在，不随页面释放而减少 —— 但也**不再增长**。
    /// </summary>
    public static class UIFonts
    {
        private static readonly ConcurrentDictionary<(float Size, FontStyle Style), Font> _cache =
            new ConcurrentDictionary<(float, FontStyle), Font>();

        public static Font Regular(float size) => Get(size, FontStyle.Regular);

        public static Font Bold(float size) => Get(size, FontStyle.Bold);

        public static Font Underline(float size) => Get(size, FontStyle.Underline);

        private static Font Get(float size, FontStyle style)
        {
            return _cache.GetOrAdd(
                (size, style),
                key => new Font("Microsoft YaHei UI", key.Item1, key.Item2));
        }

        /// <summary>缓存中的字体实例总数（自检用：应远小于「打开设置页的次数 × 每页新建数」）。</summary>
        public static int CachedCount => _cache.Count;
    }

    // =======================================================================
    // 1. 容器组件
    // =======================================================================

    public class LiteSettingsGroup : Panel, IThemeRefreshable
    {
        private readonly Panel _inner;
        private readonly TableLayoutPanel _layout;
        private readonly Panel _header;
        private readonly Label _titleLabel;
        private Label? _summaryLabel;
        private Label? _chevronLabel;
        private readonly bool _collapsible;
        private int _colTracker = 0;

        public bool IsExpanded { get; private set; } = true;

        /// <summary>
        /// 深浅切换时重新取色（<see cref="IThemeRefreshable"/>）。
        /// <para>★ 为什么必须自己来：本控件是三层嵌套（边框 / 内容卡片 / 标题栏），
        ///   浅色下 <c>CardBg</c> 与 <c>SurfaceBg</c>、<c>InputBg</c> **同为白色**，
        ///   而 <c>GroupHeader</c> 又是极浅的灰 —— 单看 BackColor 的数值
        ///   无法区分"这层该按卡片取色"还是"这层该按输入框取色"。
        ///   由控件自己申明每一层的语义，切主题时才不会串。</para>
        /// </summary>
        public void ApplyTheme()
        {
            this.BackColor = UIColors.Border;      // 外层 = 1px 边框
            _inner.BackColor = UIColors.CardBg;
            _header.BackColor = UIColors.GroupHeader;
            _layout.BackColor = UIColors.CardBg;
            _titleLabel.ForeColor = UIColors.TextMain;
            if (_summaryLabel != null) _summaryLabel.ForeColor = UIColors.TextSub;
            if (_chevronLabel != null) _chevronLabel.ForeColor = UIColors.TextSub;

            foreach (Control c in _header.Controls)
            {
                if (c is Panel wrapper)
                {
                    wrapper.BackColor = UIColors.GroupHeader;
                }
            }

            this.Invalidate(true);
        }

        public LiteSettingsGroup(string title, bool collapsible = false, bool expanded = true, string? summary = null)
        {
            _collapsible = collapsible;

            this.AutoSize = true;
            this.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            this.Dock = DockStyle.Top;
            this.Padding = new Padding(1);
            this.BackColor = UIColors.Border;
            // ★★★ 修改：Margin 缩放
            this.Margin = new Padding(0, 0, 0, UIUtils.S(15));

            _inner = new Panel
            {
                Dock = DockStyle.Top,
                BackColor = UIColors.CardBg,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink
            };

            // ★★★ 修改：Height 缩放
            _header = new Panel
            {
                Dock = DockStyle.Top,
                Height = UIUtils.S(40),
                BackColor = UIColors.GroupHeader,
                Padding = new Padding(0, 0, UIUtils.S(10), 0)
            };

            _titleLabel = new Label
            {
                Text = title,
                Location = new Point(UIUtils.S(15), UIUtils.S(10)),
                AutoSize = true,
                Font = UIFonts.Bold(9F),
                ForeColor = UIColors.TextMain,
                BackColor = Color.Transparent
            };
            _header.Controls.Add(_titleLabel);

            if (collapsible)
            {
                _chevronLabel = new Label
                {
                    Text = expanded ? "▾" : "▸",
                    Dock = DockStyle.Right,
                    Width = UIUtils.S(26),
                    TextAlign = ContentAlignment.MiddleCenter,
                    Font = UIFonts.Regular(9F),
                    ForeColor = UIColors.TextSub,
                    BackColor = Color.Transparent,
                    Cursor = Cursors.Hand
                };
                _header.Controls.Add(_chevronLabel);
                _chevronLabel.SendToBack();
                _header.Cursor = Cursors.Hand;
                _titleLabel.Cursor = Cursors.Hand;

                EventHandler toggleHandler = (_, _) => SetExpanded(!IsExpanded);
                _header.Click += toggleHandler;
                _titleLabel.Click += toggleHandler;
                _chevronLabel.Click += toggleHandler;
            }

            if (collapsible || !string.IsNullOrEmpty(summary))
            {
                EnsureSummaryLabel(summary ?? "");
            }

            _header.Layout += (_, _) => LayoutHeaderChrome();
            _header.Resize += (_, _) => LayoutHeaderChrome();
            _header.Paint += (_, e) =>
            {
                if (!IsExpanded) return;
                using (var p = new Pen(UIColors.Border))
                    e.Graphics.DrawLine(p, 0, _header.Height - 1, _header.Width, _header.Height - 1);
            };

            _layout = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 1,
                // ★★★ 修改：Padding 缩放
                Padding = UIUtils.S(new Padding(25, 10, 25, 15)),
                BackColor = UIColors.CardBg
            };
            _layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            _layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));

            _inner.Controls.Add(_layout);
            _inner.Controls.Add(_header);
            this.Controls.Add(_inner);

            if (collapsible && !expanded)
            {
                SetExpanded(false);
            }
        }

        private void EnsureSummaryLabel(string text)
        {
            if (_summaryLabel != null)
            {
                _summaryLabel.Text = text;
                return;
            }

            _summaryLabel = new Label
            {
                Text = text,
                AutoSize = false,
                AutoEllipsis = true,
                Height = UIUtils.S(20),
                TextAlign = ContentAlignment.MiddleRight,
                Font = UIFonts.Regular(8.5F),
                ForeColor = UIColors.TextSub,
                BackColor = Color.Transparent,
                Cursor = _collapsible ? Cursors.Hand : Cursors.Default
            };
            if (_collapsible)
            {
                _summaryLabel.Click += (_, _) => SetExpanded(!IsExpanded);
            }
            _header.Controls.Add(_summaryLabel);
        }

        private void LayoutHeaderChrome()
        {
            var titlePos = new Point(UIUtils.S(15), Math.Max(0, (_header.Height - _titleLabel.Height) / 2));
            if (_titleLabel.Location != titlePos) _titleLabel.Location = titlePos;
            if (_summaryLabel == null) return;

            int leftBound = _titleLabel.Right + UIUtils.S(12);
            int rightBound = _header.Width - _header.Padding.Right;
            if (_chevronLabel != null && _chevronLabel.Visible)
            {
                rightBound = Math.Min(rightBound, _chevronLabel.Left - UIUtils.S(4));
            }
            foreach (Control c in _header.Controls)
            {
                if (c is Panel wrapper && wrapper.Visible)
                {
                    rightBound = Math.Min(rightBound, wrapper.Left - UIUtils.S(6));
                }
            }

            int width = Math.Max(0, rightBound - leftBound);
            var summaryPos = new Point(leftBound, Math.Max(0, (_header.Height - _summaryLabel.Height) / 2));
            if (_summaryLabel.Location != summaryPos) _summaryLabel.Location = summaryPos;
            if (_summaryLabel.Width != width) _summaryLabel.Width = width;
            bool shouldBeVisible = width > UIUtils.S(24) && !string.IsNullOrEmpty(_summaryLabel.Text);
            if (_summaryLabel.Visible != shouldBeVisible) _summaryLabel.Visible = shouldBeVisible;
        }

        public void SetHeaderSummary(string? summary)
        {
            string text = summary ?? string.Empty;
            if (_summaryLabel == null && string.IsNullOrEmpty(text)) return;
            EnsureSummaryLabel(text);
            LayoutHeaderChrome();
        }

        public void SetExpanded(bool expanded)
        {
            if (IsExpanded == expanded && _layout.Visible == expanded) return;

            Control? scrollContainer = this.Parent?.Parent ?? this.Parent;
            scrollContainer?.SuspendLayout();
            _inner.SuspendLayout();
            try
            {
                IsExpanded = expanded;
                _layout.Visible = expanded;
                if (_chevronLabel != null)
                {
                    _chevronLabel.Text = expanded ? "▾" : "▸";
                }
                _header.Invalidate(true);
            }
            finally
            {
                _inner.ResumeLayout(true);
                scrollContainer?.ResumeLayout(true);
            }
        }

        public void AddHeaderAction(Control action)
        {
            // 创建一个包装容器来控制垂直位置和边距
            var wrapper = new Panel
            {
                Dock = DockStyle.Right,
                Width = action.Width + UIUtils.S(10), // 额外间距
                Padding = new Padding(0),
                BackColor = UIColors.GroupHeader
            };

            // 手动垂直居中 (Gap on Left)
            action.Location = new Point(UIUtils.S(10), (_header.Height - action.Height) / 2);

            // ★★★ Fix: Draw Bottom Line in Wrapper when expanded ★★★
            wrapper.Paint += (s, e) => {
                 if (!IsExpanded) return;
                 using(var p = new Pen(UIColors.Border))
                     e.Graphics.DrawLine(p, 0, wrapper.Height - 1, wrapper.Width, wrapper.Height - 1);
            };

            wrapper.Controls.Add(action);
            _header.Controls.Add(wrapper);

            wrapper.BringToFront(); // 确保在最右侧操作区最左端
            if (_chevronLabel != null) _chevronLabel.SendToBack();
            LayoutHeaderChrome();
        }

        public void AddItem(Control item)
        {
            _layout.Controls.Add(item);
            item.Dock = DockStyle.Fill;
            // ★★★ 修改：Margin 缩放
            if (_colTracker == 0) { item.Margin = UIUtils.S(new Padding(0, 2, 30, 2)); _colTracker = 1; }
            else { item.Margin = UIUtils.S(new Padding(30, 2, 0, 2)); _colTracker = 0; }
        }

        public void AddFullItem(Control item)
        {
            _layout.Controls.Add(item);
            _layout.SetColumnSpan(item, 2);
            item.Dock = DockStyle.Fill;
            item.Margin = new Padding(0, 0, 0, 0); 
            _colTracker = 0; 
        }
    }

    public class LiteSettingsItem : Panel
    {
        public Label Label { get; private set; }

        public LiteSettingsItem(string text, Control ctrl)
        {
            // ★★★ 修改：Height/Margin 缩放
            this.Height = UIUtils.S(40);
            this.Margin = UIUtils.S(new Padding(0, 2, 40, 2)); 
            Label = new Label { 
                Text = text, AutoSize = true, 
                Font = UIFonts.Regular(9F), ForeColor = UIColors.TextMain,
                TextAlign = ContentAlignment.MiddleLeft 
            };
            // ★★★ 修改：Height 缩放
            if (ctrl is LiteCheck) ctrl.Height = UIUtils.S(22); 
            this.Controls.Add(Label);
            this.Controls.Add(ctrl);
            this.Layout += (s, e) => {
                int mid = this.Height / 2;
                var labelPos = new Point(0, mid - Label.Height / 2);
                if (Label.Location != labelPos) Label.Location = labelPos;
                var ctrlPos = new Point(this.Width - ctrl.Width, mid - ctrl.Height / 2);
                if (ctrl.Location != ctrlPos) ctrl.Location = ctrlPos;
            };
            this.Paint += (s, e) => {
                using(var p = new Pen(UIColors.Separator)) 
                    e.Graphics.DrawLine(p, 0, Height-1, Width, Height-1);
            };
        }
    }


    public class LiteCard : Panel
    {
        public LiteCard() { BackColor = UIColors.CardBg; AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink; Dock = DockStyle.Top; Padding = new Padding(1); }
        protected override void OnPaint(PaintEventArgs e) { base.OnPaint(e); using (var p = new Pen(UIColors.Border)) e.Graphics.DrawRectangle(p, 0, 0, Width - 1, Height - 1); }
    }

    // =======================================================================
    // 2. 交互组件
    // =======================================================================

    // ★★★ [优化版] 下划线输入框：支持前置标签 ★★★
    public class LiteUnderlineInput : Panel, IThemeRefreshable
    {
        public TextBox Inner;
        // ★ 可空：单位标签/前置标签**只在调用方传了非空文本时才会被创建**（见构造函数 642/658 行），
        //   为空时这两个字段运行期就是 null —— ApplyTheme / OnPaint 里本来就有 null 判断。
        //   所以这里如实声明为可空，而不是用 null! 掩盖。
        private Label? _lblUnit;   // 单位 (右侧)
        private Label? _lblLabel;  // 标签 (左侧)

        /// <summary>调用方显式指定的字色（如阈值输入框的告警色/危险色）；null 表示跟随主题。</summary>
        private Color? _explicitColor;

        private const int EM_SETCUEBANNER = 0x1501;
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto)]
        private static extern Int32 SendMessage(IntPtr hWnd, int msg, int wParam, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string lParam);

        public string Placeholder
        {
            set
            {
                if (Inner != null && !Inner.IsDisposed)
                {
                    SendMessage(Inner.Handle, EM_SETCUEBANNER, 0, value);
                }
            }
        }

        public LiteUnderlineInput(string text, string unit = "", string labelPrefix = "", int width = 160, Color? fontColor = null, HorizontalAlignment align = HorizontalAlignment.Left) 
        {
            // ★★★ 修改：Size/Padding 缩放
            this.Size = new Size(UIUtils.S(width), UIUtils.S(26)); 
            this.BackColor = Color.Transparent;
            this.Padding = UIUtils.S(new Padding(0, 2, 0, 3)); 
            this.Cursor = Cursors.IBeam;

            // ★ 记下调用方显式指定的字色：深浅切换时它优先于主题色（告警/危险色不该被主题覆盖）。
            _explicitColor = fontColor;

            // 1. 创建并添加输入框 (垫底)
            Inner = new TextBox {
                Text = text,
                BorderStyle = BorderStyle.None,
                Dock = DockStyle.Fill,
                BackColor = UIColors.InputBg,
                Font = UIFonts.Regular(9F),
                ForeColor = fontColor ?? UIColors.TextSub,
                TextAlign = align 
            };
            // this.Controls.Add(Inner); // Moved to end to ensure correct Dock order (Inner should be last Docked => Front of Z-Order)

            // 2. 添加单位 (Dock Right, 浮在右边)
            if (!string.IsNullOrEmpty(unit))
            {
                // ★ 先建局部量再写回字段：字段本身是可为空的，用局部量保证下面几行一定非空，
                //   免得依赖"字段刚被赋过值"这种会被方法调用重置的推断。
                var lblUnit = new Label {
                    Text = unit,
                    AutoSize = true, 
                    Dock = DockStyle.Right,
                    Font = UIFonts.Regular(8F), 
                    ForeColor = UIColors.Hint, 
                    TextAlign = ContentAlignment.BottomRight, 
                    Padding = new Padding(0, 0, 0, 4) 
                };
                _lblUnit = lblUnit;
                this.Controls.Add(lblUnit); 
                lblUnit.Click += (s, e) => Inner.Focus();
            }

            // 3. 添加前置标签 (Dock Left, 浮在左边)
            if (!string.IsNullOrEmpty(labelPrefix))
            {
                // ★ 同上：局部量 + 字段，字段可空、局部量保证非空。
                var lblLabel = new Label {
                    Text = labelPrefix, 
                    AutoSize = true, 
                    Dock = DockStyle.Left,
                    Font = UIFonts.Regular(9F), 
                    ForeColor = fontColor ?? UIColors.TextSub,
                    TextAlign = ContentAlignment.BottomLeft, 
                    Padding = new Padding(0, 0, 4, 3) 
                };
                _lblLabel = lblLabel;
                this.Controls.Add(lblLabel); 
                lblLabel.Click += (s, e) => Inner.Focus();
            }

            // Add Inner last so it is at the Front of Z-Order (Index 0),
            // which means it is docked LAST (filling remaining space).
            this.Controls.Add(Inner);

            // 事件转发
            Inner.Enter += (s, e) => this.Invalidate();
            Inner.Leave += (s, e) => this.Invalidate();
            this.Click += (s, e) => Inner.Focus();

            // ★★★ Fix: Ensure Inner is at the top of Z-Order so it docks LAST (filling remaining space)
            // ensuring it respects the space taken by previously docked controls (Unit/Label)
            Inner.BringToFront(); 
        }

        public void SetBg(Color c) { Inner.BackColor = c; }

        /// <summary>
        /// 深浅切换时重新取色（<see cref="IThemeRefreshable"/>）。
        /// <para>★ 为什么必须自己来：输入框由 <b>三个部分</b>组成（前置标签 / 单位 / 编辑框），
        ///   浅色下 <c>InputBg</c> 与 <c>CardBg</c>、<c>SurfaceBg</c> **都是白色** ——
        ///   只按色值重映射分不清"这是个可编辑的输入框"还是"这是张卡片"
        ///   （两者会落到同一个目标槽位）。由控件自己申明语义才不会串。</para>
        /// </summary>
        public void ApplyTheme()
        {
            Inner.BackColor = UIColors.InputBg;
            Inner.ForeColor = _explicitColor ?? UIColors.InputText;

            if (_lblUnit != null) _lblUnit.ForeColor = UIColors.Hint;
            if (_lblLabel != null) _lblLabel.ForeColor = _explicitColor ?? UIColors.InputText;

            this.Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e) {
            var c = Inner.Focused ? UIColors.InputLineFocused : UIColors.InputLine; 
            int h = Inner.Focused ? 2 : 1;

            // 画线逻辑：如果有左侧标签，线条从标签右侧开始画
            int startX = 0;
            if (_lblLabel != null) startX = _lblLabel.Width; 
            int drawWidth = this.Width - startX;

            // 线条画在底部 (Height - h)
            using (var b = new SolidBrush(c)) 
                e.Graphics.FillRectangle(b, startX, Height - h, drawWidth, h);
        }
    }

    // =======================================================================
    // 新增：专门的数字输入框 (继承自下划线输入框)
    // =======================================================================
    public class LiteNumberInput : LiteUnderlineInput
    {
        /// <summary>
        /// ★ 最近一次「合法」的文本 —— 离场时用它回填。
        /// <para>为什么**不能**硬编码 "0"：<c>TextBox.Text</c> 的赋值会**同步**触发 <c>TextChanged</c>。
        ///   于是「非法文本离场」会先被改写成「合法文本 0」，上层那个立即绑定的回写分支
        ///   看到的就成了 "0" —— 解析成功 ⇒ **把 0 真的写进了配置**
        ///   （用户只是往阈值框里粘了个 "."，CPU 负载告警阈值就变成 0 了）。
        ///   回填成「最后一个合法值」时，同步触发的回写写回的是**同一个值** ⇒ 配置不变。</para>
        /// </summary>
        private string _lastValid;

        public LiteNumberInput(
            string text, 
            string unit = "", 
            string label = "",       
            int width = 160, 
            Color? color = null,     
            int maxLength = 10) 
            : base(text, unit, label, width, color, HorizontalAlignment.Center) 
        {
            this.Inner.MaxLength = maxLength;
            _lastValid = TryParseStrict(text, out _) ? text : "0";

            this.Inner.KeyPress += (s, e) =>
            {
                if (char.IsControl(e.KeyChar) || char.IsDigit(e.KeyChar)) return;
                if (e.KeyChar == '.' && !this.Inner.Text.Contains(".")) return;
                if (e.KeyChar == '-' && this.Inner.SelectionStart == 0 && !this.Inner.Text.Contains("-")) return;
                e.Handled = true;
            };

            // ★ 记录最近一次合法文本（程序化同步也会更新它 ⇒ 刷新后回填的是新值）
            this.Inner.TextChanged += (s, e) =>
            {
                if (TryParseStrict(this.Inner.Text, out _)) _lastValid = this.Inner.Text;
            };

            // ★ 离场：非法/空 ⇒ 回填最近一次合法值（**不是**硬编码 "0"）
            this.Inner.Leave += (s, e) =>
            {
                if (TryParseStrict(this.Inner.Text, out _)) return;
                string restore = string.IsNullOrEmpty(_lastValid) ? "0" : _lastValid;
                if (!string.Equals(this.Inner.Text, restore, StringComparison.Ordinal))
                    this.Inner.Text = restore;
            };
        }
        
        /// <summary>
        /// 严格解析：只接受「界面上手打得出来」的数字形式 ——
        /// 数字 / **前导负号** / 至多一个小数点，且至少含一个数字。
        /// <para>★ 与本控件的 KeyPress 过滤器**逐字一致** ⇒ 粘贴也拿不到别的形式。
        ///   拒："+5"（KeyPress 不放行 '+'）、"1e5"（指数）、"1,000"（千分位）、
        ///   " 8 "（首尾空白）、"NaN" / "Infinity"（非有限值）、"-" / "." / "-."（没有数字）。</para>
        /// <para>★ 与阈值行共用同一套判定 —— 两边口径不一致就会出现
        ///   「控件认为合法、行认为非法」的缝隙（回填与回写互相打架）。</para>
        /// </summary>
        public static bool TryParseStrict(string? text, out double value)
        {
            value = 0;
            if (string.IsNullOrEmpty(text)) return false;

            // 字符集校验：与 KeyPress 完全一致
            int i = 0;
            if (text[0] == '-') i = 1;              // 只允许 ASCII '-'，且只能在最前
            bool hasDigit = false;
            bool hasDot = false;
            for (; i < text.Length; i++)
            {
                char c = text[i];
                if (c >= '0' && c <= '9') { hasDigit = true; continue; }
                if (c == '.' && !hasDot) { hasDot = true; continue; }
                return false;                        // 其它任何字符一律拒（含 '+' / 'e' / ',' / 空白）
            }
            if (!hasDigit) return false;            // "-" / "." / "-." 都拒

            const System.Globalization.NumberStyles styles =
                System.Globalization.NumberStyles.AllowLeadingSign |
                System.Globalization.NumberStyles.AllowDecimalPoint;

            if (!double.TryParse(text, styles, System.Globalization.CultureInfo.CurrentCulture, out value))
                return false;

            return double.IsFinite(value);
        }

        public int ValueInt => int.TryParse(Inner.Text, out int v) ? v : 0;
        public double ValueDouble => double.TryParse(Inner.Text, out double v) ? v : 0.0;
    }

    public class LiteColorInput : Panel
    {
        public LiteUnderlineInput Input;
        public LiteColorPicker Picker;
        public string HexValue { get => Input.Inner.Text; set { Input.Inner.Text = value; Picker.SetHex(value); } }

        public LiteColorInput(string initialHex)
        {
            // ★★★ 修改：Size/Location 缩放
            this.Size = new Size(UIUtils.S(95), UIUtils.S(26)); 
            Picker = new LiteColorPicker(initialHex) { Size = new Size(UIUtils.S(26), UIUtils.S(22)), Location = new Point(this.Width - UIUtils.S(26), UIUtils.S(3)) };
            
            // 适配新构造函数
            Input = new LiteUnderlineInput(initialHex, "", "", 60) { Location = new Point(0, 0) };
            
            Picker.ColorChanged += (s, e) => Input.Inner.Text = $"#{Picker.Value.R:X2}{Picker.Value.G:X2}{Picker.Value.B:X2}";
            Input.Inner.TextChanged += (s, e) => Picker.SetHex(Input.Inner.Text);
            this.Controls.Add(Input);
            this.Controls.Add(Picker);
        }
    }

    public class LiteColorPicker : Control
    {
        private Color _color;
        public event EventHandler? ColorChanged;
        public Color Value { get => _color; set { _color = value; Invalidate(); } }
        // ★★★ 修改：Size 缩放
        public LiteColorPicker(string initialHex) { SetHex(initialHex); this.Size = new Size(UIUtils.S(24), UIUtils.S(24)); this.Cursor = Cursors.Hand; this.DoubleBuffered = true; this.Click += (s, e) => PickColor(); }
        public void SetHex(string hex) { try { _color = ColorTranslator.FromHtml(hex); Invalidate(); } catch {} }
        private void PickColor() { using (var cd = new ColorDialog()) { cd.Color = _color; cd.FullOpen = true; if (cd.ShowDialog() == DialogResult.OK) { _color = cd.Color; ColorChanged?.Invoke(this, EventArgs.Empty); Invalidate(); } } }
        protected override void OnPaint(PaintEventArgs e) { using (var b = new SolidBrush(_color)) e.Graphics.FillRectangle(b, 0, 0, Width - 1, Height - 1); using (var p = new Pen(UIColors.Border)) e.Graphics.DrawRectangle(p, 0, 0, Width - 1, Height - 1); }
    }

    // 其他原有组件
    public class LiteNote : Panel { public LiteNote(string text, int indent = 0) { this.Dock = DockStyle.Top; this.Height = UIUtils.S(32); this.Margin = new Padding(0); var lbl = new Label { Text = text, AutoSize = true, Font = UIFonts.Regular(8F), ForeColor = UIColors.Hint, Location = new Point(UIUtils.S(indent), UIUtils.S(10)) }; this.Controls.Add(lbl); } }
    public class LiteComboItem 
    { 
        // ★ 运行时事实：全仓只有 LiteComboBox.AddItem 一处构造它，且必定同时给 Text/Value 赋值
        //   （见下方 AddItem）⇒ 用空串兜底不会改变任何显示结果；
        //   但不给初值编译器会报 CS8618（离开构造函数时属性必须非空）。
        public string Text { get; set; } = ""; 
        public string Value { get; set; } = ""; 
        public override string ToString() => Text;
    }

    public class NoScrollComboBox : ComboBox
    {
        private const int WM_PAINT = 0x000F;
        private const int WM_MOUSEWHEEL = 0x020A;
        private const int WM_PRINTCLIENT = 0x0318;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_MOUSEWHEEL && !this.DroppedDown) return;

            base.WndProc(ref m);

            if (m.Msg == WM_PAINT)
            {
                using var g = Graphics.FromHwnd(this.Handle);
                PaintModernFace(g);
            }
            else if (m.Msg == WM_PRINTCLIENT && m.WParam != IntPtr.Zero)
            {
                using var g = Graphics.FromHdc(m.WParam);
                PaintModernFace(g);
            }
        }

        private void PaintModernFace(Graphics g)
        {
            int w = ClientSize.Width > 0 ? Math.Min(Width, ClientSize.Width) : Width;
            int h = ClientSize.Height > 0 ? Math.Min(Height, ClientSize.Height) : Height;
            var rect = new Rectangle(0, 0, w, h);
            if (rect.Width <= 2 || rect.Height <= 2) return;

            Color bg = Enabled ? UIColors.InputBg : UIColors.SurfaceBg;
            Color fg = Enabled ? UIColors.InputText : UIColors.TextDisabled;
            Color border = (Focused || DroppedDown) ? UIColors.InputLineFocused : UIColors.Border;

            using (var bgBrush = new SolidBrush(bg))
            {
                g.FillRectangle(bgBrush, rect);
            }

            int arrowArea = Math.Max(22, UIUtils.S(24));
            string displayText = SelectedIndex >= 0 && SelectedIndex < Items.Count
                ? (GetItemText(Items[SelectedIndex]) ?? string.Empty)
                : (Text ?? string.Empty);

            if (!string.IsNullOrEmpty(displayText))
            {
                var textRect = new RectangleF(
                    UIUtils.S(7),
                    0,
                    Math.Max(0, w - arrowArea - UIUtils.S(9)),
                    h);
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                using var fgBrush = new SolidBrush(fg);
                using var sf = new StringFormat
                {
                    Alignment = StringAlignment.Near,
                    LineAlignment = StringAlignment.Center,
                    Trimming = StringTrimming.EllipsisCharacter,
                    FormatFlags = StringFormatFlags.NoWrap
                };
                g.DrawString(displayText, Font, fgBrush, textRect, sf);
            }

            // 现代细线向下箭头（暗/浅双色自适应）
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            float cx = w - Math.Max(12f, UIUtils.S(13f));
            float cy = h * 0.5f;
            float halfW = Math.Max(3.2f, UIUtils.S(3.5f));
            float halfH = Math.Max(1.8f, UIUtils.S(2.0f));
            using (var arrowPen = new Pen(Enabled ? UIColors.TextSub : UIColors.TextDisabled, 1.35f)
            {
                StartCap = System.Drawing.Drawing2D.LineCap.Round,
                EndCap = System.Drawing.Drawing2D.LineCap.Round,
                LineJoin = System.Drawing.Drawing2D.LineJoin.Round
            })
            {
                g.DrawLines(arrowPen, new[]
                {
                    new PointF(cx - halfW, cy - halfH),
                    new PointF(cx, cy + halfH),
                    new PointF(cx + halfW, cy - halfH)
                });
            }

            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.None;
            using (var borderPen = new Pen(border))
            {
                g.DrawRectangle(borderPen, 0, 0, w - 1, h - 1);
            }
        }
    }

    public class LiteComboBox : Panel, IThemeRefreshable
    { 
        public ComboBox Inner; 
        
        public LiteComboBox() 
        { 
            this.Size = new Size(UIUtils.S(136), UIUtils.S(28)); 
            this.BackColor = UIColors.InputBg; 
            this.Padding = new Padding(0); 
            
            Inner = new NoScrollComboBox 
            { 
                DropDownStyle = ComboBoxStyle.DropDownList, 
                DrawMode = DrawMode.OwnerDrawFixed,
                ItemHeight = Math.Max(18, UIUtils.S(20)),
                FlatStyle = FlatStyle.Flat, 
                ForeColor = UIColors.InputText, 
                Font = UIFonts.Regular(9F), 
                Dock = DockStyle.None, 
                BackColor = UIColors.InputBg, 
                Margin = new Padding(0) 
            };
            Inner.DrawItem += OnInnerDrawItem;
            Inner.GotFocus += (_, _) => Inner.Invalidate();
            Inner.LostFocus += (_, _) => Inner.Invalidate();
            Inner.DropDown += (_, _) => Inner.Invalidate();
            Inner.DropDownClosed += (_, _) => Inner.Invalidate();
            this.Controls.Add(Inner); 

            this.Layout += (s, e) => {
                if (Inner.Width != this.Width) Inner.Width = this.Width;
                var innerPos = new Point(0, Math.Max(0, (this.Height - Inner.Height) / 2));
                if (Inner.Location != innerPos) Inner.Location = innerPos;
            };
        }

        private void OnInnerDrawItem(object? sender, DrawItemEventArgs e)
        {
            bool isEdit = (e.State & DrawItemState.ComboBoxEdit) != 0;
            bool isSelected = !isEdit && (e.State & DrawItemState.Selected) != 0;
            bool isDisabled = !Inner.Enabled || (e.State & DrawItemState.Disabled) != 0;

            Color bg = isEdit
                ? UIColors.InputBg
                : (isSelected ? UIColors.MenuSelectedBg : UIColors.MenuBg);
            Color fg = isDisabled
                ? UIColors.TextDisabled
                : (isSelected ? UIColors.MenuSelectedText : (isEdit ? UIColors.InputText : UIColors.MenuText));

            using (var bgBrush = new SolidBrush(bg))
            {
                e.Graphics.FillRectangle(bgBrush, e.Bounds);
            }

            if (e.Index >= 0 && e.Index < Inner.Items.Count)
            {
                string itemText = Inner.GetItemText(Inner.Items[e.Index]) ?? string.Empty;
                var textRect = new RectangleF(
                    e.Bounds.X + UIUtils.S(4),
                    e.Bounds.Y,
                    Math.Max(0, e.Bounds.Width - UIUtils.S(8)),
                    e.Bounds.Height);
                e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                using var fgBrush = new SolidBrush(fg);
                using var sf = new StringFormat
                {
                    Alignment = StringAlignment.Near,
                    LineAlignment = StringAlignment.Center,
                    Trimming = StringTrimming.EllipsisCharacter,
                    FormatFlags = StringFormatFlags.NoWrap
                };
                e.Graphics.DrawString(itemText, e.Font ?? Inner.Font, fgBrush, textRect, sf);
            }
        } 
        
        // ★ ComboBox.SelectedItem 本身就是 object?（未选中时为 null）⇒ 这里如实声明为可空，
        //   否则 getter 会报 CS8603（可能返回 null 引用）。
        public object? SelectedItem { get => Inner.SelectedItem; set => Inner.SelectedItem = value; } 
        public int SelectedIndex { get => Inner.SelectedIndex; set => Inner.SelectedIndex = value; } 
        public ComboBox.ObjectCollection Items => Inner.Items; 
        // ★ 基类 Control.Text 的 setter 带 [AllowNull]（允许写入 null），
        //   覆写时必须保持同样的可空性，否则报 CS8765。
        [AllowNull]
        public override string Text { get => Inner.Text; set => Inner.Text = value; } 

        // Helper methods for Key-Value pairs
        public void AddItem(string text, string value)
        {
             Inner.Items.Add(new LiteComboItem { Text = text, Value = value });
             Inner.DisplayMember = "Text";
             Inner.ValueMember = "Value";
        }
        
        public bool SelectValue(string value)
        {
             for(int i=0; i<Inner.Items.Count; i++)
             {
                 if (Inner.Items[i] is LiteComboItem item && item.Value == value)
                 {
                     Inner.SelectedIndex = i;
                     return true;
                 }
             }
             for(int i=0; i<Inner.Items.Count; i++)
             {
                 if (Inner.Items[i] is LiteComboItem item &&
                     string.Equals(item.Text, value, StringComparison.OrdinalIgnoreCase))
                 {
                     Inner.SelectedIndex = i;
                     return true;
                 }
             }
             if (Inner.Items.Count > 0) Inner.SelectedIndex = 0;
             return false;
        }

        public string SelectedValue 
        {
            get => (Inner.SelectedItem as LiteComboItem)?.Value ?? "";
        }

        /// <summary>
        /// 深浅切换时重新取色（<see cref="IThemeRefreshable"/>）。
        /// <para>★ 为什么不能靠"色值重映射"：下拉框的 <c>BackColor</c> 是**复合**的 ——
        ///   外层 Panel 是边框、内层 ComboBox 是编辑框与列表项；两者的目标槽位不同
        ///   （<see cref="UIColors.Border"/> vs <see cref="UIColors.InputBg"/>），
        ///   而重映射只看得见"当前值落在哪个槽位"，当 Towards 浅色两者恰为同一 ARGB 时就会串。</para>
        /// </summary>
        public void ApplyTheme()
        {
            this.BackColor = UIColors.InputBg;
            Inner.BackColor = UIColors.InputBg;
            Inner.ForeColor = UIColors.InputText;
            this.Invalidate(true);
        }
    }
    public class LiteLink : Label
    {
        private Color _normalColor = Color.DodgerBlue;
        private Color _hoverColor = UIColors.PrimaryHover;

        // ★ onClick 是可选回调：调用方不传就是 null，构造函数里本来就有 null 判断。
        public LiteLink(string text, Action? onClick = null)
        {
            this.Text = text;
            this.AutoSize = true;
            this.Cursor = Cursors.Hand;
            this.ForeColor = _normalColor;
            this.Font = UIFonts.Underline(9F);
            
            if (onClick != null)
                this.Click += (s, e) => { if (this.Enabled) onClick(); };

            this.MouseEnter += (s, e) => { if (this.Enabled) this.ForeColor = _hoverColor; };
            this.MouseLeave += (s, e) => { if (this.Enabled) this.ForeColor = _normalColor; };
        }

        public void SetColor(Color normal, Color hover)
        {
            _normalColor = normal;
            _hoverColor = hover;
            if (Enabled) this.ForeColor = normal;
        }

        public new bool Enabled
        { 
            get => base.Enabled; 
            set 
            { 
                base.Enabled = value;
                this.Cursor = value ? Cursors.Hand : Cursors.Default;
                this.ForeColor = value ? _normalColor : UIColors.TextDisabled;
            } 
        }
    }

    // =======================================================================
    // 3. 组合/高级组件 (New Standard Components)
    // =======================================================================


    /// <summary>
    /// 现代 Windows 11 风格胶囊拨动开关（仍继承 <see cref="CheckBox"/> 以保持标准事件与辅助技术兼容）。
    /// </summary>
    public class LiteCheck : CheckBox, IThemeRefreshable
    {
        private bool _hovered;

        public LiteCheck(bool val, string text = "")
        {
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw,
                true);
            Checked = val;
            AutoSize = true;
            Cursor = Cursors.Hand;
            Text = text;
            Padding = UIUtils.S(new Padding(2));
            ForeColor = UIColors.TextMain;
            Font = UIFonts.Regular(9F);
        }

        public void ApplyTheme()
        {
            ForeColor = UIColors.TextMain;
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs eventargs)
        {
            _hovered = true;
            Invalidate();
            base.OnMouseEnter(eventargs);
        }

        protected override void OnMouseLeave(EventArgs eventargs)
        {
            _hovered = false;
            Invalidate();
            base.OnMouseLeave(eventargs);
        }

        protected override void OnCheckedChanged(EventArgs e)
        {
            Invalidate();
            base.OnCheckedChanged(e);
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            Invalidate();
            base.OnEnabledChanged(e);
        }

        public override Size GetPreferredSize(Size proposedSize)
        {
            int trackW = Math.Max(34, UIUtils.S(36));
            int trackH = Math.Max(18, UIUtils.S(20));
            bool hasText = !string.IsNullOrEmpty(Text);
            Size textSize = hasText
                ? TextRenderer.MeasureText(
                    Text,
                    Font ?? UIFonts.Regular(9F),
                    new Size(int.MaxValue, int.MaxValue),
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix)
                : Size.Empty;

            int width = trackW + (hasText ? UIUtils.S(8) + textSize.Width + UIUtils.S(4) : UIUtils.S(2));
            int height = Math.Max(trackH + UIUtils.S(4), textSize.Height + UIUtils.S(4));
            return new Size(width, height);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Color hostBg = Parent?.BackColor ?? UIColors.CardBg;
            if (hostBg.A == 0) hostBg = UIColors.CardBg;
            g.Clear(hostBg);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;

            int trackW = Math.Max(34, UIUtils.S(36));
            int trackH = Math.Max(18, UIUtils.S(20));
            int trackX = 1;
            int trackY = Math.Max(1, (Height - trackH) / 2);

            using (var path = CreatePillPath(trackX, trackY, trackW - 2, trackH - 1))
            {
                if (Checked)
                {
                    Color fill = Enabled
                        ? (_hovered ? UIColors.PrimaryHover : UIColors.Primary)
                        : UIColors.Border;
                    using var brush = new SolidBrush(fill);
                    g.FillPath(brush, path);
                }
                else
                {
                    using var bgBrush = new SolidBrush(UIColors.SurfaceBg);
                    g.FillPath(bgBrush, path);
                    Color borderColor = Enabled
                        ? (_hovered ? UIColors.Primary : UIColors.InputLine)
                        : UIColors.Border;
                    using var borderPen = new Pen(borderColor, 1.25f);
                    g.DrawPath(borderPen, path);
                }
            }

            int thumbDia = Math.Max(10, trackH - UIUtils.S(6));
            int margin = Math.Max(2, (trackH - thumbDia) / 2);
            int thumbX = Checked ? (trackX + trackW - 2 - margin - thumbDia) : (trackX + margin);
            int thumbY = trackY + margin;
            Color thumbColor = Checked
                ? UIColors.MenuSelectedText
                : (Enabled ? (_hovered ? UIColors.TextMain : UIColors.TextSub) : UIColors.TextDisabled);
            using (var thumbBrush = new SolidBrush(thumbColor))
            {
                g.FillEllipse(thumbBrush, thumbX, thumbY, thumbDia, thumbDia);
            }

            if (!string.IsNullOrEmpty(Text))
            {
                int textX = trackX + trackW + UIUtils.S(6);
                var textRect = new Rectangle(textX, 0, Math.Max(0, Width - textX), Height);
                TextRenderer.DrawText(
                    g,
                    Text,
                    Font ?? UIFonts.Regular(9F),
                    textRect,
                    Enabled ? UIColors.TextSub : UIColors.TextDisabled,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            }
        }

        private static System.Drawing.Drawing2D.GraphicsPath CreatePillPath(float x, float y, float w, float h)
        {
            var path = new System.Drawing.Drawing2D.GraphicsPath();
            float r = h;
            path.AddArc(x, y, r, r, 90, 180);
            path.AddArc(x + w - r, y, r, r, 270, 180);
            path.CloseFigure();
            return path;
        }
    }
    
    public class LiteButton : Button, IThemeRefreshable
    { 
        private bool _dashed;

        /// <summary>主按钮（实心强调色）—— ApplyTheme 需要知道当初是哪种样式才能重新取色。</summary>
        private readonly bool _isPrimary;
        
        public LiteButton(string t, bool p = false, bool dashed = false) 
        { 
            Text = t; 
            _dashed = dashed;
            _isPrimary = p;
            Size = new Size(UIUtils.S(80), UIUtils.S(32)); 
            FlatStyle = FlatStyle.Flat; 
            Cursor = Cursors.Hand; 
            Font = UIFonts.Regular(9F); 
            
            ApplyColorScheme(p, dashed); 
        } 

        /// <summary>
        /// 按样式重设三处颜色 —— 构造函数与 <see cref="ApplyTheme"/> 共用同一段，
        /// 避免"新建时一套色、切深浅后换到另一套口径"。
        /// </summary>
        private void ApplyColorScheme(bool p, bool dashed)
        {
            if (p) 
            { 
                BackColor = UIColors.Primary; 
                ForeColor = UIColors.MenuSelectedText; 
                FlatAppearance.BorderSize = 0; 
            } 
            else if (dashed)
            {
                BackColor = Color.Transparent;
                ForeColor = UIColors.TextSub;
                FlatAppearance.BorderSize = 0;
            }
            else 
            { 
                BackColor = UIColors.SurfaceBg; 
                ForeColor = UIColors.TextMain; 
                FlatAppearance.BorderColor = UIColors.Border; 
            } 
        }

        /// <summary>
        /// 深浅切换时重新取色（<see cref="IThemeRefreshable"/>）。
        /// <para>★ 为什么需要它：普通按钮 <c>BackColor</c> 用的是 <see cref="UIColors.SurfaceBg"/>，
        ///   浅色下它等于白色 —— 与"本来就该是白色"的输入框底色是<b>同一个 ARGB</b>。
        ///   只做值的重映射分不清"这是个按钮"还是"这是个输入框"（两者都会映射成 InputBg），
        ///   必须由控件自己申明语义。</para>
        /// </summary>
        public void ApplyTheme()
        {
            ApplyColorScheme(_isPrimary, _dashed);
            this.Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (_dashed)
            {
                using (var pen = new Pen(UIColors.Separator, 1.5f) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash })
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
                }
            }
        }
    }
    /// <summary>
    /// 左侧导航按钮。
    /// <para>★ 自绘（<c>OnPaint</c>）的三个状态色（常态/悬停/选中）是从
    ///   <see cref="UIColors"/> 现取的 ⇒ 换了配色之后重绘一次即可，不需要"记旧色值"。</para>
    /// </summary>
    public class LiteNavBtn : Button, IThemeRefreshable
    {
        private bool _isActive;

        public bool IsActive
        {
            get => _isActive;
            set
            {
                if (_isActive == value) return;
                _isActive = value;
                Invalidate();
            }
        }

        public LiteNavBtn(string text)
        {
            Text = "  " + text;
            Size = new Size(UIUtils.S(146), UIUtils.S(34));
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            TextAlign = ContentAlignment.MiddleLeft;
            Font = UIFonts.Regular(9.5F);
            Cursor = Cursors.Hand;
            Margin = UIUtils.S(new Padding(5, 2, 5, 2));
            BackColor = UIColors.SidebarBg;
            ForeColor = UIColors.TextMain;
        }

        /// <summary>深浅切换：自绘色彩全部重新从 <see cref="UIColors"/> 取值。</summary>
        public void ApplyTheme()
        {
            BackColor = UIColors.SidebarBg;
            ForeColor = UIColors.TextMain;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            // ★ 背景三态（选中 / 悬停 / 常态）在绘制时现取 —— 重绘即生效。
            Color bg = _isActive
                ? UIColors.NavSelected
                : (ClientRectangle.Contains(PointToClient(Cursor.Position)) ? UIColors.NavHover : UIColors.SidebarBg);

            using (var b = new SolidBrush(bg)) e.Graphics.FillRectangle(b, ClientRectangle);

            if (_isActive)
            {
                using (var b = new SolidBrush(UIColors.Primary))
                    e.Graphics.FillRectangle(b, 0, UIUtils.S(6), UIUtils.S(3), Height - UIUtils.S(12));
            }

            Font drawFont = _isActive ? UIFonts.Bold(9.5F) : UIFonts.Regular(9.5F);
            var textRect = new Rectangle(UIUtils.S(12), 0, Math.Max(0, Width - UIUtils.S(16)), Height);
            TextRenderer.DrawText(
                e.Graphics,
                Text,
                drawFont,
                textRect,
                UIColors.TextMain,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); Invalidate(); }
    }
    public class LiteSortBtn : Button { public LiteSortBtn(string txt) { Text = txt; Size = new Size(UIUtils.S(24), UIUtils.S(24)); FlatStyle = FlatStyle.Flat; FlatAppearance.BorderSize = 0; BackColor = UIColors.GroupHeader; ForeColor = UIColors.TextSub; Cursor = Cursors.Hand; Font = UIFonts.Bold(7F); Margin = new Padding(0); } }
    
    // ★★★ New: Header Button (Variable Width) ★★★
    public class LiteHeaderBtn : Button, IThemeRefreshable
    { 
        private bool _hasCustomColor;

        public LiteHeaderBtn(string txt) 
        { 
            Text = txt; 
            FlatStyle = FlatStyle.Flat; 
            FlatAppearance.BorderSize = 0; 
            BackColor = UIColors.NavSelected; 
            ForeColor = UIColors.TextSub; 
            Cursor = Cursors.Hand; 
            Font = UIFonts.Bold(8F); 
            Margin = new Padding(0);
            
            // Auto Width
            int w = TextRenderer.MeasureText(txt, Font).Width + UIUtils.S(16);
            Size = new Size(w, UIUtils.S(24));
        } 

        public void SetColor(Color c)
        {
            _hasCustomColor = true;
            ForeColor = c;
        }

        public void ApplyTheme()
        {
            BackColor = UIColors.NavSelected;
            ForeColor = _hasCustomColor
                ? SettingsThemeApplier.Remap(ForeColor, UIColors.CurrentPalette?.IsDark ?? false)
                : UIColors.TextSub;
            Invalidate();
        }
    }

    
    /// <summary>
    /// 双缓冲容器面板：启用标准双缓冲并拦截背景擦除，避免在深层控件树上开启 WS_EX_COMPOSITED 造成的整窗软合成卡顿。
    /// </summary>
    public class BufferedPanel : Panel
    {
        public BufferedPanel()
        {
            // 开启所有标准的双缓冲标志
            this.DoubleBuffered = true;
            this.SetStyle(ControlStyles.AllPaintingInWmPaint | 
                          ControlStyles.UserPaint | 
                          ControlStyles.OptimizedDoubleBuffer | 
                          ControlStyles.ResizeRedraw |
                          ControlStyles.ContainerControl, true); // 确保它作为容器被优化
            this.UpdateStyles();
        }

        // ★★★ 核心修复：拦截 WM_ERASEBKGND ★★★
        // Windows 默认会先用背景色清除窗口，这会导致一瞬间的“白屏”或“黑屏”。
        // 我们直接返回 1 (true)，告诉 Windows“我已经擦除过了，你别管”，从而消灭闪烁。
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0014) // WM_ERASEBKGND
            {
                m.Result = (IntPtr)1;
                return;
            }
            base.WndProc(ref m);
        }
    }
}
