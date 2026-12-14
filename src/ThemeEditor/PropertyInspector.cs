using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using LiteMonitor.src.Core;
using LiteMonitor.src.UI.SettingsPage;
using LiteMonitor.UI.Helpers;

namespace LiteMonitor.ThemeEditor
{
    /// <summary>
    /// 属性检查器面板（重做计划 §8 PropertyInspector）：
    /// 按 <see cref="ThemePropertyCatalog"/> 描述符分组渲染编辑行；
    /// 每次编辑经 <see cref="ThemeDocumentSession.ApplyEdit"/> 提交，
    /// 不直接改运行时主题。显式值与模型缺省区分显示；"恢复默认"按描述符删除覆盖。
    /// </summary>
    public sealed class PropertyInspector : Panel
    {
        private static readonly Font s_groupFont = new("Segoe UI", 9F, FontStyle.Bold);
        private static readonly Font s_smallFont = new("Segoe UI", 7.5F);
        private static readonly Font s_monoFont = new("Consolas", 9F);

        private ThemeDocumentSession? _session;
        private IReadOnlyList<ThemePropertyDescriptor> _properties = Array.Empty<ThemePropertyDescriptor>();
        private readonly Dictionary<string, List<Control>> _rowsByPath = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ResetLinkSlot> _resetLinkSlots = new(StringComparer.Ordinal);
        private readonly ToolTip _toolTip = new();

        private sealed class ResetLinkSlot
        {
            public ThemePropertyDescriptor Descriptor { get; }
            public int UnscrolledY { get; }
            public LinkLabel? Link { get; set; }

            public ResetLinkSlot(ThemePropertyDescriptor descriptor, int unscrolledY, LinkLabel? link)
            {
                Descriptor = descriptor;
                UnscrolledY = unscrolledY;
                Link = link;
            }
        }

        /// <summary>
        /// 文本/数字编辑的提交防抖：单级 120ms 合并连续键入，同时避免与预览防抖叠加造成滞后。
        /// </summary>
        private readonly System.Windows.Forms.Timer _textDebounce = new() { Interval = 120 };

        /// <summary>待提交的文本编辑（同一行只保留最后一次输入）。</summary>
        private readonly List<(RowState State, string Text)> _pendingTextEdits = new();

        /// <summary>★ C-2（R8）：检查器配色来源（既有明暗引擎的当前配色）。</summary>
        private SettingsThemePalette _palette = SettingsThemePalette.Light;

        /// <summary>★ E-1（G1）：当前设备 DPI（用于把固定像素布局换算到新 DPI）。</summary>
        private int _dpi = 96;

        private int Scale(int value) => (int)Math.Round(value * _dpi / 96.0);

        /// <summary>[S05] 阈值说明里的数值摘要格式（整数或两位小数）。</summary>
        private static string FormatNumber(double value) => value.ToString("0.##", System.Globalization.CultureInfo.CurrentCulture);

        /// <summary>
        /// ★ E-1（G1）：DPI 变化后重算检查器内部固定像素布局。
        /// <para>
        /// 检查器的行是**绝对定位**的（行首显示名固定 96 像素列宽、组标题 24 像素高等），
        /// DPI 变化后必须整体重算，否则会与旁栏宽度错位。
        /// </para>
        /// </summary>
        public void ApplyDpi(int deviceDpi)
        {
            if (deviceDpi <= 0) return;
            if (_dpi == deviceDpi && _session is null) return;

            _dpi = deviceDpi;
            Padding = new Padding(Scale(12), Scale(8), Scale(12), Scale(8));
            if (_session is not null)
            {
                Rebuild();
            }
        }

        /// <summary>字段被用户编辑（已提交到会话），参数为失效级别。</summary>
        public event EventHandler<ThemePropertyInvalidation>? PropertyEdited;
        public event EventHandler? PropertyStructureEdited;

        /// <summary>当前会话的草稿对象。</summary>
        public Theme? Draft => _session?.Draft;

        public PropertyInspector()
        {
            DoubleBuffered = true;
            AutoScroll = true;
            BackColor = Color.White;
            Padding = new Padding(12, 8, 12, 8);
            _textDebounce.Tick += (_, _) => FlushPendingEdits();
        }

        /// <summary>
        /// ★ C-2（R8）：检查器配色跟随既有明暗引擎。
        /// <para>
        /// 编辑器控件（TextBox/CheckBox/ComboBox）**保持原生样式** ——
        /// 计划 §5.3 C-2 明确「高对比度走原生控件样式」，强行自绘会破坏系统高对比度。
        /// 这里只统一检查器自身底色与行内文字色。
        /// </para>
        /// </summary>
        public void ApplyPalette(SettingsThemePalette palette)
        {
            if (palette == null) throw new ArgumentNullException(nameof(palette));

            _palette = palette;
            BackColor = palette.CardBg;
            ApplyRowColors();
            DwmWindowChromeHelper.ApplyControlTreeScrollBarTheme(this, palette.IsDark);
        }

        private void ApplyRowColors()
        {
            bool styleNativeEditors = !SystemInformation.HighContrast;
            foreach (Control child in Controls)
            {
                switch (child)
                {
                    case LinkLabel link:
                        link.ForeColor = _palette.Primary;
                        break;
                    case Label label when label.Tag as string == "group":
                        label.ForeColor = _palette.TextSub;
                        break;
                    case Label label when label.Tag as string == "shared" || label.Tag as string == "thresholds-note":
                        label.ForeColor = label.Tag as string == "shared" ? _palette.Primary : _palette.TextSub;
                        break;
                    case Label label when label.Tag as string == "name":
                        label.ForeColor = _palette.TextMain;
                        break;
                    case TextBox box when styleNativeEditors:
                        box.BackColor = _palette.InputBg;
                        box.ForeColor = _palette.TextMain;
                        box.BorderStyle = BorderStyle.FixedSingle;
                        break;
                    case ComboBox combo when styleNativeEditors:
                        combo.BackColor = _palette.InputBg;
                        combo.ForeColor = _palette.TextMain;
                        combo.FlatStyle = FlatStyle.Flat;
                        break;
                    case CheckBox check when styleNativeEditors:
                        check.ForeColor = _palette.TextMain;
                        break;
                }
            }
        }

        /// <summary>当前编辑目标（锁定为 GPU 主效果）。</summary>
        public ThemeEditTarget Target { get; private set; } = ThemeEditTarget.GpuMain;

        /// <summary>是否显示高级光学与细节调优参数（false = 仅基础常用项）。</summary>
        public bool ShowAdvanced { get; private set; } = true;

        public void SetShowAdvanced(bool showAdvanced)
        {
            if (ShowAdvanced == showAdvanced) return;
            ShowAdvanced = showAdvanced;
            if (_session is not null)
            {
                _properties = FilterVisibleProperties(ThemePropertyCatalog.GetProperties(_session.Draft, Target));
                Rebuild();
            }
        }

        private IReadOnlyList<ThemePropertyDescriptor> FilterVisibleProperties(
            IReadOnlyList<ThemePropertyDescriptor> all)
        {
            if (ShowAdvanced) return all;
            return all.Where(p => p.Tier == LiteMonitor.Rendering.Configuration.ThemeParameterTier.Basic).ToArray();
        }

        /// <summary>绑定会话并重建检查器（目标默认按文档类型选择）。</summary>
        public void Bind(ThemeDocumentSession session) =>
            Bind(session, ThemePropertyCatalog.DefaultTarget(session.Draft));

        /// <summary>绑定会话与编辑目标；切换目标只换视图，不改 rendering.backend。</summary>
        public void Bind(ThemeDocumentSession session, ThemeEditTarget target)
        {
            _session = session;
            Target = target;
            _properties = FilterVisibleProperties(ThemePropertyCatalog.GetProperties(session.Draft, target));
            Rebuild();
        }

        /// <summary>编辑器偏好（TE05 接偏好持久化前先给固定窄宽）。</summary>
        public int PreferredWidth { get; set; } = 300;

        /// <summary>全部行控件恢复描述符当前值（撤销／重做后调用）。</summary>
        public void RefreshValues()
        {
            // ★ 撤销/重做/整体重建之后必须先丢弃待提交的文本输入：
            //   定时器起跑后 _refreshing 只能抑制 TextChanged、抑制不了已经排队的回调，
            //   让旧输入复活会新建事务——而新建事务会清空重做栈（用户按完 Ctrl+Z，
            //   250ms 后"重做"变灰）。
            DiscardPendingEdits();

            if (_session is null) return;

            foreach (ThemePropertyDescriptor p in _properties)
            {
                if (!_rowsByPath.TryGetValue(p.JsonPath, out List<Control>? rows)) continue;
                foreach (Control row in rows)
                {
                    if (row.Tag is RowState state)
                    {
                        state.Refresh();
                    }
                }
            }

            RefreshOverrideBadges();
        }

        /// <summary>登记一次文本输入，等防抖到期后统一提交（同一行只保留最后一次）。</summary>
        private void QueueTextEdit(RowState state, string text)
        {
            for (int i = 0; i < _pendingTextEdits.Count; i++)
            {
                if (ReferenceEquals(_pendingTextEdits[i].State, state))
                {
                    _pendingTextEdits[i] = (state, text);
                    _textDebounce.Stop();
                    _textDebounce.Start();
                    return;
                }
            }

            _pendingTextEdits.Add((state, text));
            _textDebounce.Stop();
            _textDebounce.Start();
        }

        /// <summary>
        /// 立即提交待处理的文本输入。失焦、Enter、保存、切目标、关窗之前都必须调用
        /// （否则用户刚敲的内容会被防抖窗口吞掉）。
        /// </summary>
        public void FlushPendingEdits()
        {
            _textDebounce.Stop();
            if (_pendingTextEdits.Count == 0) return;

            var pending = _pendingTextEdits.ToArray();
            _pendingTextEdits.Clear();
            foreach ((RowState state, string text) in pending)
            {
                state.CommitPendingText(text);
            }
        }

        /// <summary>
        /// 丢弃待处理的文本输入（撤销/重做/结构重建后调用）：
        /// 已排队的回调不能在新状态上复活，否则会新建事务并清空重做栈。
        /// </summary>
        public void DiscardPendingEdits()
        {
            _textDebounce.Stop();
            _pendingTextEdits.Clear();
        }

        internal Control? EditorForTesting(string jsonPath)
        {            if (!_rowsByPath.TryGetValue(jsonPath, out List<Control>? rows))
            {
                return null;
            }

            return rows.FirstOrDefault(row => row.Tag is RowState);
        }

        internal bool ResetPropertyForTesting(string jsonPath)
        {
            if (!_rowsByPath.TryGetValue(jsonPath, out List<Control>? rows))
            {
                return false;
            }

            LinkLabel? reset = rows
                .OfType<LinkLabel>()
                .FirstOrDefault(link => link.Tag is ThemePropertyDescriptor descriptor &&
                    string.Equals(descriptor.JsonPath, jsonPath, StringComparison.Ordinal));
            if (reset is null)
            {
                return false;
            }

            if (reset.Tag is not ThemePropertyDescriptor descriptor)
            {
                return false;
            }

            ResetToDefault(descriptor);
            return true;
        }

        /// <summary>按属性路径聚焦并滚动对应行到可见区域（N05 点选定位）。</summary>
        public bool FocusProperty(string jsonPath)
        {
            if (string.IsNullOrWhiteSpace(jsonPath)) return false;

            if (_rowsByPath.TryGetValue(jsonPath, out List<Control>? rows) && rows.Count > 0)
            {
                // ★ C-2 整改（计划 §5.3 C-2）：焦点必须落在**可编辑控件**上。
                //   旧实现取 rows[0] —— 那是行首的显示名 Label，Label 不可聚焦，
                //   于是"点选定位"返回 true 但焦点根本没进编辑框（实测 ActiveControl = Label）。
                Control? editor = FindEditableTarget(rows);
                if (editor is null) return false;

                ScrollControlIntoView(editor);
                editor.Focus();
                LastFocusedEditor = editor;
                return true;
            }

            return false;
        }

        /// <summary>
        /// 行内可编辑控件（排除行首显示名 Label 与"恢复默认"LinkLabel —— 后者继承自 Label）。
        /// <para>
        /// ★ 不用 <see cref="Control.CanFocus"/> 作判据：CanFocus 依赖父链的可聚焦性，
        ///   窗体未 Show 时整条父链返回 false，会把真正的编辑框误判成"没有可编辑控件"
        ///   （N05 回归：窗体未显示时点选定位直接失败）。
        ///   这里只排除展示型控件（Label 家族），编辑控件本身由构建器保证。
        /// </para>
        /// </summary>
        private static Control? FindEditableTarget(List<Control> rows)
        {
            foreach (Control row in rows)
            {
                // Label 家族 = 行首显示名 + "恢复默认"链接（LinkLabel 继承自 Label），都不是编辑控件。
                if (row is Label) continue;
                return row;
            }

            return null;
        }

        /// <summary>最近一次点选定位聚焦到的可编辑控件（测试可观测；未定位过则为 null）。</summary>
        internal Control? LastFocusedEditor { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _textDebounce.Stop();
                _textDebounce.Dispose();
                _pendingTextEdits.Clear();
                _toolTip.Dispose();
                while (Controls.Count > 0)
                {
                    Control child = Controls[Controls.Count - 1];
                    Controls.RemoveAt(Controls.Count - 1);
                    child.Dispose();
                }
            }
            base.Dispose(disposing);
        }

        /// <summary>
        /// 结构性刷新：按当前草稿重新解析描述符序列。
        /// <para>
        /// 序列（JsonPath + 分组）与现状一致时只刷新行值，不销毁任何行控件——
        /// 同材质内切换视觉效果预设/玻璃样式的绝大多数情形字段集合不变，
        /// 全量重建会让所有选项控件一起闪烁重建；只有序列真的变化
        /// （如 nebula 预设移除玻璃样式行）才走全量 Rebuild。
        /// </para>
        /// </summary>
        public void RefreshStructure()
        {
            if (_session is null) return;

            IReadOnlyList<ThemePropertyDescriptor> next =
                FilterVisibleProperties(ThemePropertyCatalog.GetProperties(_session.Draft, Target));
            if (SamePropertySequence(_properties, next))
            {
                _properties = next;
                RefreshValues();
                return;
            }

            _properties = next;
            Rebuild();
        }

        private static bool SamePropertySequence(
            IReadOnlyList<ThemePropertyDescriptor> left,
            IReadOnlyList<ThemePropertyDescriptor> right)
        {
            if (left.Count != right.Count) return false;
            for (int i = 0; i < left.Count; i++)
            {
                if (!string.Equals(left[i].JsonPath, right[i].JsonPath, StringComparison.Ordinal) ||
                    !string.Equals(left[i].Group, right[i].Group, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }

        private void Rebuild()
        {
            using IDisposable redrawScope = DwmWindowChromeHelper.SuspendDrawing(this);
            SuspendLayout();
            try
            {
                _toolTip.RemoveAll();
                while (Controls.Count > 0)
                {
                    Control child = Controls[Controls.Count - 1];
                    Controls.RemoveAt(Controls.Count - 1);
                    child.Dispose();
                }

                _rowsByPath.Clear();
                _resetLinkSlots.Clear();

                int y = Padding.Top;
                string? lastGroup = null;
                bool styleNativeEditors = !SystemInformation.HighContrast;

                foreach (ThemePropertyDescriptor p in _properties)
                {
                    if (!string.Equals(p.Group, lastGroup, StringComparison.Ordinal))
                    {
                        var groupLabel = new Label
                        {
                            Text = p.Group,
                            Location = new Point(Padding.Left, y),
                            Size = new Size(Width - Padding.Horizontal, Scale(24)),
                            ForeColor = _palette.TextSub,
                            Font = s_groupFont,
                            Tag = "group",
                        };
                        groupLabel.Margin = new Padding(0, y == Padding.Top ? 0 : Scale(10), 0, Scale(2));
                        Controls.Add(groupLabel);
                        _rowsByPath["#group:" + p.Group] = new List<Control> { groupLabel };
                        y += Scale(30);
                        lastGroup = p.Group;
                    }

                    int rowY = y;
                    var nameLabel = new Label
                    {
                        Text = p.DisplayName,
                        Location = new Point(Padding.Left, rowY + Scale(3)),
                        Size = new Size(Scale(92), Scale(22)),
                        TextAlign = ContentAlignment.MiddleLeft,
                        ForeColor = _palette.TextMain,
                        Tag = "name",
                    };
                    Controls.Add(nameLabel);
                    var rows = new List<Control> { nameLabel };

                    Control editor = BuildEditor(p, styleNativeEditors);
                    editor.Location = new Point(Padding.Left + Scale(96), rowY);
                    editor.Width = Math.Max(Scale(80), Width - Padding.Horizontal - Scale(96));
                    editor.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
                    Controls.Add(editor);
                    rows.Add(editor);
                    y += editor.Height + Scale(4);

                    // 恢复默认按钮按需创建（仅存在显式覆盖时分配 Win32 LinkLabel 句柄，未覆盖行不白建 HWND）
                    int linkY = y;
                    LinkLabel? resetLink = null;
                    if (_session is not null && _session.HasOverride(p.JsonPath))
                    {
                        resetLink = CreateResetLink(p, linkY);
                        Controls.Add(resetLink);
                        rows.Add(resetLink);
                    }
                    _resetLinkSlots[p.JsonPath] = new ResetLinkSlot(p, linkY, resetLink);
                    _rowsByPath[p.JsonPath] = rows;
                    y += Scale(18) + Scale(6);

                    // 共享基础设置显式标注（布局/字体/调色板与 GPU 材质协同生效）
                    if (p.Scope.HasFlag(ThemePropertyScope.Shared))
                    {
                        var sharedLabel = new Label
                        {
                            Text = "共享设置 — 同时作用于主效果",
                            Location = new Point(Padding.Left + Scale(96), y),
                            Size = new Size(Width - Padding.Horizontal - Scale(96), Scale(16)),
                            ForeColor = _palette.Primary,
                            Font = s_smallFont,
                            Tag = "shared",
                        };
                        Controls.Add(sharedLabel);
                        rows.Add(sharedLabel);
                        y += sharedLabel.Height + Scale(4);
                    }
                }

                // [S05] 阈值只读说明：主题不再提供阈值编辑入口，状态阈值来自当前生效设置；
                // 显示实时摘要，避免用户在旧主题 JSON 里找不到阈值字段时产生误解。
                double loadWarn = 0, loadCrit = 0, tempWarn = 0, tempCrit = 0;
                try
                {
                    (loadWarn, loadCrit) = MetricUtils.GetThresholds("CPU.Load");
                    (tempWarn, tempCrit) = MetricUtils.GetThresholds("CPU.Temp");
                }
                catch
                {
                    // 设置不可读时只显示说明文字本身，不拼摘要数值。
                }

                string thresholdDetail = tempWarn > 0 || loadWarn > 0
                    ? $"\n当前生效：负载 {FormatNumber(loadWarn)}/{FormatNumber(loadCrit)}，温度 {FormatNumber(tempWarn)}/{FormatNumber(tempCrit)} ℃"
                    : "";
                var thresholdNote = new Label
                {
                    Text = "状态阈值（负载/温度等）来自当前生效设置，主题只负责颜色。" + thresholdDetail,
                    Location = new Point(Padding.Left, y + Scale(6)),
                    Size = new Size(Width - Padding.Horizontal, Scale(44)),
                    ForeColor = _palette.TextSub,
                    Font = s_smallFont,
                    Tag = "thresholds-note",
                };
                Controls.Add(thresholdNote);
                y += thresholdNote.Height + Scale(10);

                // 底部占位，保证滚动到底部时最后一行不被裁切
                Controls.Add(new Panel { Location = new Point(0, y + 8), Size = new Size(1, 1) });
            }
            finally
            {
                ResumeLayout(performLayout: true);
            }

            DwmWindowChromeHelper.ApplyControlTreeScrollBarTheme(this, _palette.IsDark);
        }

        private LinkLabel CreateResetLink(ThemePropertyDescriptor p, int unscrolledY)
        {
            var resetLink = new LinkLabel
            {
                Text = "恢复默认",
                Location = new Point(Padding.Left + Scale(96) + AutoScrollPosition.X, unscrolledY + AutoScrollPosition.Y),
                Size = new Size(Scale(64), Scale(18)),
                AutoSize = false,
                Font = s_smallFont,
                ForeColor = _palette.Primary,
                LinkColor = _palette.Primary,
                Tag = p,
                Visible = true,
            };
            resetLink.LinkClicked += (_, _) => ResetToDefault(p);
            return resetLink;
        }

        private Control BuildEditor(ThemePropertyDescriptor p, bool styleNativeEditors)
        {
            switch (p.EditorKind)
            {
                case ThemePropertyEditorKind.Color:
                {
                    var box = new TextBox
                    {
                        Font = s_monoFont,
                    };
                    if (styleNativeEditors)
                    {
                        box.BackColor = _palette.InputBg;
                        box.ForeColor = _palette.TextMain;
                        box.BorderStyle = BorderStyle.FixedSingle;
                    }
                    var state = new RowState(p, box, _session, OnRowCommitted, QueueTextEdit);
                    box.Tag = state;
                    box.TextChanged += (_, _) => state.CommitText();
                    // 失焦立即提交：防抖窗口内离开该行不该丢输入。
                    box.Leave += (_, _) => FlushPendingEdits();
                    box.KeyDown += (_, e) =>
                    {
                        if (e.KeyCode != Keys.Enter) return;
                        FlushPendingEdits();
                        e.SuppressKeyPress = true;
                    };
                    return box;
                }
                case ThemePropertyEditorKind.Number:
                {
                    var box = new TextBox { Font = s_monoFont };
                    if (styleNativeEditors)
                    {
                        box.BackColor = _palette.InputBg;
                        box.ForeColor = _palette.TextMain;
                        box.BorderStyle = BorderStyle.FixedSingle;
                    }
                    var state = new RowState(p, box, _session, OnRowCommitted, QueueTextEdit);
                    if (p.Minimum is double min) _toolTip.SetToolTip(box, $"范围 [{min}, {p.Maximum}]");
                    box.Tag = state;
                    box.TextChanged += (_, _) => state.CommitText();
                    // 失焦立即提交：防抖窗口内离开该行不该丢输入。
                    box.Leave += (_, _) => FlushPendingEdits();
                    box.KeyDown += (_, e) =>
                    {
                        if (e.KeyCode != Keys.Enter) return;
                        FlushPendingEdits();
                        e.SuppressKeyPress = true;
                    };
                    return box;
                }
                case ThemePropertyEditorKind.Boolean:
                {
                    var check = new CheckBox { Height = 24, Text = string.Empty };
                    if (styleNativeEditors)
                    {
                        check.ForeColor = _palette.TextMain;
                    }
                    var state = new RowState(p, check, _session, OnRowCommitted);
                    check.Tag = state;
                    check.CheckedChanged += (_, _) => state.CommitCheck();
                    return check;
                }
                case ThemePropertyEditorKind.Choice:
                {
                    var combo = new ComboBox
                    {
                        DropDownStyle = ComboBoxStyle.DropDownList,
                        Height = 24,
                        DrawMode = SystemInformation.HighContrast ? DrawMode.Normal : DrawMode.OwnerDrawFixed,
                        ItemHeight = Scale(18)
                    };
                    if (styleNativeEditors)
                    {
                        combo.BackColor = _palette.InputBg;
                        combo.ForeColor = _palette.TextMain;
                        combo.FlatStyle = FlatStyle.Flat;
                    }
                    if (p.Choices is not null)
                    {
                        foreach (string choice in p.Choices) combo.Items.Add(choice);
                    }
                    combo.DrawItem += (_, e) =>
                    {
                        if (e.Index < 0 || e.Index >= combo.Items.Count) return;
                        bool selected = (e.State & DrawItemState.Selected) != 0;
                        Color bg = selected ? _palette.NavHover : _palette.InputBg;
                        using var backBrush = new SolidBrush(bg);
                        e.Graphics.FillRectangle(backBrush, e.Bounds);
                        string text = combo.Items[e.Index]?.ToString() ?? string.Empty;
                        TextRenderer.DrawText(
                            e.Graphics,
                            text,
                            combo.Font,
                            Rectangle.Inflate(e.Bounds, -4, 0),
                            _palette.TextMain,
                            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                    };

                    var state = new RowState(p, combo, _session, OnRowCommitted);
                    combo.Tag = state;
                    combo.SelectedIndexChanged += (_, _) => state.CommitChoice();
                    return combo;
                }
                default:
                {
                    var box = new TextBox();
                    if (styleNativeEditors)
                    {
                        box.BackColor = _palette.InputBg;
                        box.ForeColor = _palette.TextMain;
                        box.BorderStyle = BorderStyle.FixedSingle;
                    }
                    var state = new RowState(p, box, _session, OnRowCommitted, QueueTextEdit);
                    box.Tag = state;
                    box.TextChanged += (_, _) => state.CommitText();
                    // 失焦立即提交：防抖窗口内离开该行不该丢输入。
                    box.Leave += (_, _) => FlushPendingEdits();
                    box.KeyDown += (_, e) =>
                    {
                        if (e.KeyCode != Keys.Enter) return;
                        FlushPendingEdits();
                        e.SuppressKeyPress = true;
                    };
                    return box;
                }
            }
        }

        private void ResetToDefault(ThemePropertyDescriptor p)
        {
            if (_session is null) return;

            // "恢复默认"= 删除覆盖（JSON 键消失，由模型缺省接管），
            // 草稿回写模型默认值，与解析器语义一致（重做计划 §4.2）；
            // 副作用编辑按缺省值计算并入同一撤销事务。
            _session.ApplyPropertyReset(p);
            RefreshValues();
            OnRowCommitted(p);
        }

        /// <summary>行提交统一出口：字体失效先重建运行期字体，再通知宿主刷新预览。</summary>
        private void OnRowCommitted(ThemePropertyDescriptor p)
        {
            if (_session is not null && p.Invalidation == ThemePropertyInvalidation.Font)
            {
                // 先释放旧运行期字体再重建，避免每帧/每次输入泄漏 GDI 字体句柄；
                // 预览只借用字体，宿主收到 Font 失效后会同步 SetTheme 重新借用新实例。
                _session.Draft.DisposeFonts();
                _session.Draft.BuildFonts();
            }

            if (p.SideEffects is null)
            {
                RefreshOverrideBadge(p.JsonPath);
            }
            else
            {
                RefreshOverrideBadges();
            }
            if (ChangesPropertyStructure(p))
            {
                // 结构变更会让宿主整体重绑检查器（销毁并重建全部行控件）。
                // 若在触发本事件的 ComboBox 事件栈内同步执行，等于在事件处理中
                // Dispose 事件源控件，是 WinForms 已知雷区；有句柄时延迟到消息循环。
                if (IsHandleCreated)
                {
                    BeginInvoke(() => PropertyStructureEdited?.Invoke(this, EventArgs.Empty));
                }
                else
                {
                    PropertyStructureEdited?.Invoke(this, EventArgs.Empty);
                }
            }
            PropertyEdited?.Invoke(this, p.Invalidation);
        }

        private static bool ChangesPropertyStructure(ThemePropertyDescriptor p) =>
            string.Equals(
                p.JsonPath,
                "rendering.family",
                StringComparison.Ordinal) ||
            string.Equals(
                p.JsonPath,
                "rendering.parameters.visualPreset",
                StringComparison.Ordinal) ||
            string.Equals(
                p.JsonPath,
                "rendering.parameters.glassStyle",
                StringComparison.Ordinal);

        private void RefreshOverrideBadges()
        {
            if (_session is null) return;

            foreach (ThemePropertyDescriptor p in _properties)
            {
                RefreshOverrideBadge(p.JsonPath);
            }
        }

        private void RefreshOverrideBadge(string jsonPath)
        {
            if (_session is null) return;
            if (!_resetLinkSlots.TryGetValue(jsonPath, out ResetLinkSlot? slot)) return;

            bool hasOverride = _session.HasOverride(jsonPath);
            if (slot.Link is null)
            {
                if (!hasOverride) return;
                LinkLabel link = CreateResetLink(slot.Descriptor, slot.UnscrolledY);
                slot.Link = link;
                Controls.Add(link);
                if (_rowsByPath.TryGetValue(jsonPath, out List<Control>? rows))
                {
                    rows.Add(link);
                }
                return;
            }

            if (slot.Link.Visible != hasOverride)
            {
                slot.Link.Visible = hasOverride;
            }
        }

        /// <summary>行编辑状态：从描述符读值刷新控件、从控件提交会话。</summary>
        private sealed class RowState
        {
            private readonly ThemePropertyDescriptor _p;
            private readonly ThemeDocumentSession? _session;
            private readonly Action<ThemePropertyDescriptor> _onCommitted;
            private readonly Action<RowState, string>? _onTextEdited;
            private readonly Control _editor;
            private readonly TextBox? _textBox;
            private readonly CheckBox? _checkBox;
            private readonly ComboBox? _combo;
            private bool _refreshing;

            public RowState(
                ThemePropertyDescriptor p,
                Control editor,
                ThemeDocumentSession? session,
                Action<ThemePropertyDescriptor> onCommitted,
                Action<RowState, string>? onTextEdited = null)
            {
                _p = p;
                _session = session;
                _editor = editor;
                _onCommitted = onCommitted;
                _onTextEdited = onTextEdited;
                _textBox = editor as TextBox;
                _checkBox = editor as CheckBox;
                _combo = editor as ComboBox;
                Refresh();
            }

            public void Refresh()
            {
                _refreshing = true;
                try
                {
                    object? value = _p.Getter(SessionDraft);
                    switch (_editor)
                    {
                        case TextBox box:
                        {
                            string nextText = value as string ?? Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
                            if (!string.Equals(box.Text, nextText, StringComparison.Ordinal))
                            {
                                box.Text = nextText;
                            }
                            break;
                        }
                        case CheckBox check:
                        {
                            bool nextChecked = value is true;
                            if (check.Checked != nextChecked)
                            {
                                check.Checked = nextChecked;
                            }
                            break;
                        }
                        case ComboBox combo:
                        {
                            string? text = Convert.ToString(
                                value,
                                System.Globalization.CultureInfo.InvariantCulture);
                            int index = text is null ? -1 : FindChoiceIndex(combo, text);
                            if (combo.SelectedIndex != index)
                            {
                                combo.SelectedIndex = index;
                            }
                            break;
                        }
                    }
                }
                finally
                {
                    _refreshing = false;
                }
            }

            private Theme SessionDraft => _session?.Draft
                ?? throw new InvalidOperationException("Inspector session not bound.");

            /// <summary>把当前文本交给防抖队列（真正的提交在 <see cref="CommitPendingText"/>）。</summary>
            public void CommitText()
            {
                if (_refreshing || _textBox is null) return;
                _onTextEdited?.Invoke(this, _textBox.Text);
            }

            public void CommitCheck()
            {
                if (_refreshing || _checkBox is null) return;
                Submit(_checkBox.Checked);
            }

            public void CommitChoice()
            {
                if (_refreshing || _combo is null || _combo.SelectedIndex < 0) return;
                string? value = _combo.SelectedItem as string;
                if (value is null) return;
                // 结构变更会整体重建检查器（Dispose 全部行控件）。下拉展开中的键盘
                // 导航同样触发本提交——先收起下拉、释放控件的消息状态，再进入异步
                // 重建，避免稍后的 Dispose 命中仍处于展开/捕获状态的 ComboBox
                //（原生访问冲突会让整个进程闪退）。
                if (ChangesPropertyStructure(_p) && _combo.DroppedDown)
                {
                    _combo.DroppedDown = false;
                }
                Submit(value);
            }

            /// <summary>
            /// 提交防抖到期（或失焦/Enter 强制刷新）的文本输入。
            /// 校验按描述符当前值的**运行时类型**做：数值属性只接受合法数值，
            /// 非法输入（空串、字母、小数进整数槽）不提交——绝不能因为一次
            /// 非法输入把 JSON 键删掉（ToJson 对无法转换的值返回 null）。
            /// </summary>
            public void CommitPendingText(string text)
            {
                if (_textBox is null) return;
                if (!TryConvertInput(text, out object? parsed)) return;
                Submit(parsed);
            }

            private bool TryConvertInput(string text, out object? value)
            {
                value = null;
                string trimmed = text.Trim();
                if (trimmed.Length == 0) return false;

                object? current = _p.Getter(SessionDraft);
                switch (current)
                {
                    case int:
                        if (!int.TryParse(
                                trimmed,
                                System.Globalization.NumberStyles.Integer,
                                System.Globalization.CultureInfo.InvariantCulture,
                                out int intValue))
                        {
                            return false;
                        }
                        value = intValue;
                        return true;

                    case double:
                        if (!double.TryParse(
                                trimmed,
                                System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture,
                                out double doubleValue))
                        {
                            return false;
                        }
                        value = doubleValue;
                        return true;

                    case float:
                        if (!float.TryParse(
                                trimmed,
                                System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture,
                                out float floatValue))
                        {
                            return false;
                        }
                        value = floatValue;
                        return true;

                    default:
                        // 颜色/文本：合法性由描述符的 ToJson 判定（见 Submit 的 null 拦截）。
                        value = text;
                        return true;
                }
            }

            private void Submit(object? value)
            {
                ThemeDocumentSession? session = _session;
                if (session is null) return;

                System.Text.Json.Nodes.JsonNode? next = _p.ToJson(value);
                if (next is null)
                {
                    // 无法转成合法 JSON 值（非法颜色、小数进整数槽等）⇒ 不提交，
                    // 否则覆盖层会写入"删除该键"的语义。
                    return;
                }

                // 值等价不提交：草稿里已经是这个值时不产生事务，
                // 避免"打开即脏"和无意义的撤销点（Revision 每次都会自增）。
                if (System.Text.Json.Nodes.JsonNode.DeepEquals(
                        next,
                        session.GetEffectiveValue(_p.JsonPath)))
                {
                    return;
                }

                // 主编辑与描述符声明的副作用编辑（如预设联动 liveBackground/glassStyle）
                // 由会话统一提交进同一撤销事务。
                session.ApplyPropertyEdit(_p, value);
                _onCommitted(_p);
            }

            private static int FindChoiceIndex(ComboBox combo, string text)
            {
                for (int index = 0; index < combo.Items.Count; index++)
                {
                    if (string.Equals(
                        combo.Items[index] as string,
                        text,
                        StringComparison.OrdinalIgnoreCase))
                    {
                        return index;
                    }
                }

                return -1;
            }
        }
    }

}
