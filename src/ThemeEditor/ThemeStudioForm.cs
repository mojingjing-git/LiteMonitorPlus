using System;
using LiteMonitor.Rendering.Configuration;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Windows.Forms;
using LiteMonitor.Rendering;
using LiteMonitor.Core.Actions.Services;
using LiteMonitor.src.Core;
using LiteMonitor.src.UI.SettingsPage;
using LiteMonitor.UI.Helpers;

namespace LiteMonitor.ThemeEditor
{
    /// <summary>
    /// 主题工作室主窗体（重做计划 TE02 视觉壳 + TE01/TE03 接线，M1 批次）。
    ///
    /// ★ 窗口合同（计划 §3.1）：标准 WinForms Form，系统标题栏／边框／最小化／最大化／关闭，
    ///   不做任何非客户区自绘；窗口行为（拖动、贴靠、Alt+F4、双击最大化）全部走系统默认。
    /// ★ DPI 合同（计划 §7）：AutoScaleMode.None，句柄创建后取 DeviceDpi，
    ///   经唯一 <see cref="Dip"/> 入口换算全部几何（TE00 探针验证的模式）。
    /// ★ 编辑合同（计划 §5.1）：会话仅持有配置；保存／应用分离；
    ///   视图状态（缩放、背景、选中）不制造脏状态。
    /// </summary>
    public sealed class ThemeStudioForm : Form
    {
        private const int DefaultWidthDip = 1120;
        private const int DefaultHeightDip = 760;

        private static readonly Color LibraryBack = Color.FromArgb(0xF3, 0xF1, 0xEE);
        private static readonly Color AccentBlue = Color.FromArgb(0x2F, 0x6F, 0xED);
        private static readonly Color CanvasBack = Color.FromArgb(0xFA, 0xFA, 0xF8);

        /// <summary>
        /// 预览画布底色 —— ★ **主题产物**，不参与工作区明暗（计划 §5.3 C-2 排除项）：
        /// 画布显示的是"主题在该主题下的真实观感"，被工作区明暗染色就等于伪造预览。
        /// </summary>
        private static readonly Color PreviewBack = Color.FromArgb(0xFF, 0xFF, 0xFF);
        private static readonly Color TextMuted = Color.FromArgb(0x6B, 0x72, 0x80);

        /// <summary>
        /// ★ C-2（R8）：工作区配色来自**既有明暗引擎**（<see cref="SettingsThemeManager"/>），
        /// 不再是文件内的硬编码浅色常量。
        /// <para>
        /// 旧实现把 8 个浅色值写死成 static readonly Color（文件内 <c>IsDark</c>/<c>Palette</c> 零命中），
        /// 于是暗色模式下工作区仍是浅色（实测 actualBack=FFFAFAF8、actualInspectorBack=FFFFFFFF）。
        /// 现在统一读 <c>SettingsThemeManager.CurrentPalette</c>，并订阅 <c>ThemeChanged</c>
        /// 以便窗口已打开时跟随系统主题切换同步。
        /// </para>
        /// </summary>
        private SettingsThemePalette _palette = SettingsThemePalette.Light;

        /// <summary>
        /// 资料库副标题字体（进程内单实例）。
        /// ★ Lane C 基线发现：逐帧 <c>new Font</c> 会让 GDI 计数在 GC 之间振荡（376→868→376）；
        ///   字体只在终结器运行后释放，所以按"谁建谁释放"改为窗体持有、Dispose 时释放。
        /// </summary>
        private readonly Font _librarySubtitleFont = new("Segoe UI", 7.5F);

        private Func<int, int> _dip = v => v;
        private int Dip(int value) => _dip(value);

        /// <summary>★ E-1（G1）：DPI 变化后需要按新 DeviceDpi 重算的固定几何清单。</summary>
        private readonly List<Action<int>> _dpiResetters = new();

        /// <summary>★ E-1（G1）：最近一次生效的设备 DPI（用于算缩放比）。</summary>
        private int _lastDeviceDpi = 96;

        private static int ScaleDip(int value, int deviceDpi) =>
            (int)Math.Round(value * deviceDpi / 96.0);

        private readonly List<(string Name, string Subtitle)> _themes = new();
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime MtimeUtc, long Length, string Subtitle)> s_describeCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly object s_recoveryIoLock = new();
        private long _recoveryWriteSequence;
        private ThemePropertyInvalidation? _pendingPreviewInvalidation;
        private ListBox _libraryList = null!;
        private ToolStrip _docToolbar = null!;
        private ToolStripLabel _docName = null!;
        private ToolStripLabel _dirtyDot = null!;
        private ToolStripButton _undoButton = null!;
        private ToolStripButton _redoButton = null!;
        private ToolStripButton _saveButton = null!;
        private StatusStrip _status = null!;
        private ToolStripStatusLabel _statusSaved = null!;
        private ToolStripStatusLabel _statusRoute = null!;
        private Panel _previewHost = null!;
        private Label _previewPlaceholder = null!;
        private ThemePreviewControl? _preview;
        private System.Windows.Forms.Timer? _previewDebounce;
        private ToolStripComboBox _shapeCombo = null!;
        private ToolStripComboBox _backdropCombo = null!;
        private ToolStripButton _advancedToggle = null!;
        private ToolStripLabel _shapeNotice = null!;
        private PropertyInspector _inspector = null!;
        private Label? _horizontalPlaceholder;
        private TaskbarPreviewControl? _taskbarPreview;
        private PreviewShape _previewShape = PreviewShape.Vertical;
        private ToolStripDropDownButton _exportButton = null!;
        private readonly Settings? _appSettings;

        private ThemeDocumentSession? _session;
        private string _selectedTheme = string.Empty;
        private readonly System.Windows.Forms.Timer _recoveryTimer;
        private Panel _libraryPanel = null!;
        private Panel _libraryButtons = null!;
        private Label _libraryTitle = null!;
        private Panel _canvasPanel = null!;
        private ToolStrip _canvasToolbar = null!;
        private bool _suppressSelection;

        /// <summary>应用执行阶段（N06 三阶段模型）。</summary>
        public enum ThemeApplyStage
        {
            ThemeSaved,
            SettingsPersisted,
            ThemeApplied
        }

        public enum SettingsRollbackState
        {
            NotAttempted,
            Restored,
            Failed,
            Unknown
        }

        /// <summary>应用执行结果细分（N06）。</summary>
        public sealed record ThemeApplyResult(
            bool Success,
            ThemeApplyStage Stage,
            string? Error = null,
            string? EffectiveTheme = null,
            string? EffectiveRoute = null,
            long Revision = 0,
            bool Partial = false,
            IReadOnlyList<ModuleApplyResult>? Modules = null,
            SettingsRollbackState SettingsRollback = SettingsRollbackState.NotAttempted
        );

        /// <summary>应用依赖注入（重做计划 §8 / N06）：保存完成后的应用动作由宿主提供，编辑器不反射。</summary>
        public interface IThemeApplyGateway
        {
            /// <summary>应用已保存的主题；返回细分阶段与生效路线信息。</summary>
            ThemeApplyResult ApplySavedTheme(string themeName, long revision);
        }

        private IThemeApplyGateway? _applyGateway;

        public ThemeStudioForm(IThemeApplyGateway? applyGateway = null, Settings? appSettings = null)
        {
            _applyGateway = applyGateway;
            _appSettings = appSettings;

            Text = "LiteMonitor++ 主题工作室";
            AutoScaleMode = AutoScaleMode.None;
            Font = new Font("Segoe UI", 9F);
            BackColor = CanvasBack;
            StartPosition = FormStartPosition.CenterParent;
            KeyPreview = true;

            _ = Handle; // 取 DeviceDpi 前先建句柄
            _dip = value => (int)Math.Round(value * DeviceDpi / 96.0);
            _lastDeviceDpi = DeviceDpi;
            ClientSize = new Size(Dip(DefaultWidthDip), Dip(DefaultHeightDip));
            MinimumSize = new Size(Dip(720), Dip(480));

            BuildUi();
            // ★ E-1（G1）：检查器内部固定像素布局同样按当前 DeviceDpi 换算（计划 §7 DPI 合同）。
            _inspector.ApplyDpi(DeviceDpi);
            ReloadThemeList();
            RegisterShortcuts();

            // 恢复草稿：空闲 2 秒持久化（重做计划 §5.1）
            _recoveryTimer = new System.Windows.Forms.Timer { Interval = 2000 };
            _recoveryTimer.Tick += (_, _) =>
            {
                _recoveryTimer.Stop();
                PersistRecovery();
            };

            // 关闭 / Alt+F4：有未保存修改时提供保存／放弃／取消
            FormClosing += (_, e) =>
            {
                if (!ConfirmCloseCurrentDocument())
                {
                    e.Cancel = true;
                }
            };

        }

        protected override void OnResizeBegin(EventArgs e)
        {
            _preview?.SetResizeSuspended(true);
            base.OnResizeBegin(e);
        }

        protected override void OnResizeEnd(EventArgs e)
        {
            base.OnResizeEnd(e);
            _preview?.SetResizeSuspended(false);
        }

        private void PersistRecovery()
        {
            if (_session is null || !_session.IsDirty) return;
            try
            {
                ThemeDraftSnapshot snapshot = _session.CaptureSnapshot();
                long seq = System.Threading.Interlocked.Increment(ref _recoveryWriteSequence);
                _ = System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        lock (s_recoveryIoLock)
                        {
                            if (System.Threading.Volatile.Read(ref _recoveryWriteSequence) != seq) return;
                            ThemeDocumentStore.PersistRecovery(snapshot);
                        }
                    }
                    catch
                    {
                        // 恢复草稿写失败不阻塞编辑（正式保存仍是唯一可靠路径）
                    }
                });
            }
            catch
            {
                // 恢复草稿快照失败不阻塞编辑
            }
        }

        // ============================================================
        // UI 构建（三栏：资料库 / 画布 / 检查器；双工具栏 + 状态区）
        // ============================================================

        private void BuildUi()
        {
            // === 状态区（底部）===
            _status = new StatusStrip { SizingGrip = false, BackColor = LibraryBack };
            _statusSaved = new ToolStripStatusLabel("就绪");
            _statusRoute = new ToolStripStatusLabel("预览路线：—");
            _status.Items.AddRange(
                [_statusSaved, new ToolStripStatusLabel("      "), _statusRoute]);
            Controls.Add(_status);

            // === 资料库（左栏）===
            var library = new Panel
            {
                Dock = DockStyle.Left,
                Width = Dip(220),
                BackColor = LibraryBack,
                Padding = new Padding(Dip(8), Dip(8), Dip(4), Dip(4)),
            };
            _libraryPanel = library;
            var libraryTitle = new Label
            {
                Text = "资料库",
                Dock = DockStyle.Top,
                Height = Dip(28),
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = TextMuted,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
            };
            _libraryTitle = libraryTitle;
            var libraryButtons = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = Dip(34),
                BackColor = LibraryBack,
            };
            _libraryButtons = libraryButtons;
            var newButton = new Button
            {
                Text = "新建",
                Dock = DockStyle.Left,
                Width = Dip(64),
                FlatStyle = FlatStyle.Flat,
            };
            newButton.Click += (_, _) => CreateGpuTheme();
            var duplicateButton = new Button
            {
                Text = "复制",
                Dock = DockStyle.Left,
                Width = Dip(64),
                FlatStyle = FlatStyle.Flat,
            };
            duplicateButton.Click += (_, _) => DuplicateSelected();
            var deleteButton = new Button
            {
                Text = "删除",
                Dock = DockStyle.Left,
                Width = Dip(64),
                FlatStyle = FlatStyle.Flat,
            };
            deleteButton.Click += (_, _) => DeleteSelected();
            libraryButtons.Controls.AddRange([newButton, duplicateButton, deleteButton]);

            _libraryList = new ListBox
            {
                Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.None,
                DrawMode = DrawMode.OwnerDrawFixed,
                ItemHeight = Dip(40),
                BackColor = LibraryBack,
                IntegralHeight = false,
            };
            _libraryList.DrawItem += DrawLibraryItem;
            _libraryList.SelectedIndexChanged += (_, _) => OnThemeSelected();
            library.Controls.Add(_libraryList);
            library.Controls.Add(libraryButtons);
            library.Controls.Add(libraryTitle);

            // === 检查器（右栏）===
            _inspector = new PropertyInspector
            {
                Dock = DockStyle.Right,
                Width = Dip(300),
                BackColor = PreviewBack,
            };
            _inspector.PropertyEdited += (_, invalidation) =>
            {
                OnSessionChanged(invalidation);
                if (invalidation == ThemePropertyInvalidation.Font)
                {
                    // 字体对象已重建：预览必须同步重新借用新 Font 实例
                    RefreshPreviewNow(ThemePropertyInvalidation.Font);
                }
            };
            _inspector.PropertyStructureEdited += (_, _) => RebindInspector();

            // === 画布（中栏）===
            var canvas = new Panel { Dock = DockStyle.Fill, BackColor = CanvasBack, Padding = new Padding(Dip(16)) };
            _canvasPanel = canvas;
            _previewHost = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = PreviewBack,
                Padding = new Padding(1),
            };
            _previewHost.Paint += (_, e) =>
            {
                using var pen = new Pen(_palette.Border);
                e.Graphics.DrawRectangle(pen, 0, 0, _previewHost.Width - 1, _previewHost.Height - 1);
            };
            _previewPlaceholder = new Label
            {
                Text = "选择左侧主题开始编辑。\n预览接入前显示占位。",
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = TextMuted,
                BackColor = PreviewBack,
            };
            _previewHost.Controls.Add(_previewPlaceholder);

            // 画布工具栏：预览形态切换（竖向 / 横向 / 任务栏）
            var canvasToolbar = new ToolStrip
            {
                Dock = DockStyle.Top,
                GripStyle = ToolStripGripStyle.Hidden,
                BackColor = CanvasBack,
                RenderMode = ToolStripRenderMode.System,
            };
            _shapeCombo = new ToolStripComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Width = Dip(92),
            };
            _shapeCombo.Items.AddRange(["竖向", "横向", "任务栏"]);
            _shapeCombo.SelectedIndex = 0;
            _shapeCombo.SelectedIndexChanged += (_, _) => OnPreviewShapeChanged();

            _backdropCombo = new ToolStripComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Width = Dip(104),
                ToolTipText = "切换预览画布底图以验证玻璃折射与对比度"
            };
            _backdropCombo.Items.AddRange(["高彩壁纸", "浅色壁纸", "暗色壁纸", "深灰画布", "透明格纹"]);
            _backdropCombo.SelectedIndex = 0;
            _backdropCombo.SelectedIndexChanged += (_, _) =>
            {
                string preset = _backdropCombo.SelectedIndex switch
                {
                    1 => "light",
                    2 => "dark",
                    3 => "solid",
                    4 => "checker",
                    _ => "vibrant"
                };
                _preview?.SetStudioBackdropPreset(preset);
            };

            _advancedToggle = new ToolStripButton("高级光学")
            {
                CheckOnClick = true,
                Checked = true,
                ToolTipText = "切换显示全部高级光学/后处理参数或仅显示基础常用项"
            };
            _advancedToggle.CheckedChanged += (_, _) =>
                _inspector.SetShowAdvanced(_advancedToggle.Checked);

            _shapeNotice = new ToolStripLabel(string.Empty)
            {
                ForeColor = TextMuted,
                Font = new Font("Segoe UI", 7.5F),
            };
            canvasToolbar.Items.AddRange(
                [new ToolStripLabel("预览形态：") { ForeColor = TextMuted },
                 _shapeCombo,
                 new ToolStripSeparator(),
                 new ToolStripLabel("底图：") { ForeColor = TextMuted },
                 _backdropCombo,
                 new ToolStripSeparator(),
                 _advancedToggle,
                 _shapeNotice]);
            _canvasToolbar = canvasToolbar;
            canvas.Controls.Add(canvasToolbar);

            // 同源预览（TE04 首批）：复用生产渲染路径的经典/GPU 预览控件。
            // 文本输入已在检查器侧做 120ms 防抖；此处仅做 16ms 下一帧合并，消除 250+150ms 串联滞后。
            _previewDebounce = new System.Windows.Forms.Timer { Interval = 16 };
            _previewDebounce.Tick += (_, _) =>
            {
                _previewDebounce!.Stop();
                ThemePropertyInvalidation inv = _pendingPreviewInvalidation ?? ThemePropertyInvalidation.Layout;
                _pendingPreviewInvalidation = null;
                RefreshPreviewNow(inv);
            };
            canvas.Controls.Add(_previewHost);

            // === 文档工具栏（顶部）===
            _docToolbar = new ToolStrip
            {
                GripStyle = ToolStripGripStyle.Hidden,
                BackColor = PreviewBack,
                RenderMode = ToolStripRenderMode.System,
                Padding = new Padding(Dip(6), Dip(3), Dip(6), Dip(3)),
            };
            _docName = new ToolStripLabel("—") { Font = new Font("Segoe UI", 9F, FontStyle.Bold) };
            _dirtyDot = new ToolStripLabel("●") { ForeColor = AccentBlue, ToolTipText = "未保存的更改", Visible = false };
            _undoButton = new ToolStripButton("撤销") { Enabled = false };
            _undoButton.Click += (_, _) => Undo();
            _redoButton = new ToolStripButton("重做") { Enabled = false };
            _redoButton.Click += (_, _) => Redo();
            _saveButton = new ToolStripButton("保存") { Enabled = false };
            _saveButton.Click += (_, _) => SaveSession();
            var saveAsButton = new ToolStripButton("另存为…") { Enabled = false };
            saveAsButton.Click += (_, _) => SaveSessionAs();
            var applyButton = new ToolStripButton("应用") { Enabled = false };
            applyButton.Click += (_, _) => ApplySession();
            // N07 导出与投稿准备菜单（计划 §11 / 波次 W2）
            _exportButton = new ToolStripDropDownButton("导出");
            var exportJsonItem = new ToolStripMenuItem("导出主题 JSON");
            exportJsonItem.Click += (_, _) => ExportThemeJsonAction();
            var exportPreviewItem = new ToolStripMenuItem("导出效果图");
            exportPreviewItem.Click += (_, _) => ExportEffectImageAction();
            var exportSubmissionItem = new ToolStripMenuItem("准备投稿资料");
            exportSubmissionItem.Click += (_, _) => PrepareSubmissionMaterialsAction();
            _exportButton.DropDownItems.AddRange(
                [exportJsonItem, exportPreviewItem, exportSubmissionItem]);

            var libraryToggle = new ToolStripButton("资料库");
            libraryToggle.Click += (_, _) => _libraryPanel.Visible = !_libraryPanel.Visible;
            _docToolbar.Items.AddRange(
                [_docName, _dirtyDot, new ToolStripSeparator(), _undoButton, _redoButton,
                 new ToolStripSeparator(), _saveButton, saveAsButton, applyButton,
                 new ToolStripSeparator(), _exportButton,
                 new ToolStripSeparator(), libraryToggle]);

            // Dock 优先级与探针一致：后加入者优先。
            Controls.Add(canvas);
            Controls.Add(_inspector);
            Controls.Add(library);
            Controls.Add(_docToolbar);

            // ★ E-1（G1）：登记 DPI 重算清单。
            //   本窗体 AutoScaleMode.None（计划 §7 合同），所有固定几何都经 Dip() 换算，
            //   但换算只在构造时做了一次 —— 窗口跨不同 DPI 的显示器后不会重算。
            //   这里把所有固定尺寸集中登记，DPI 变化时按新 DeviceDpi 统一重算。
            RegisterDpiGeometry(library, libraryTitle, libraryButtons, newButton, duplicateButton, deleteButton, canvas);

            // ★ C-2（R8）：工作区配色跟随既有明暗引擎；窗口已打开时随系统主题切换同步。
            ApplyWorkspacePalette();
            SettingsThemeManager.ThemeChanged += OnWorkspaceThemeChanged;
        }

        /// <summary>★ E-1（G1）：登记全部固定尺寸几何（分栏宽度、列表行高、工具栏控件宽、画布内边距）。</summary>
        private void RegisterDpiGeometry(
            Panel library,
            Label libraryTitle,
            Panel libraryButtons,
            Button newButton,
            Button duplicateButton,
            Button deleteButton,
            Panel canvas)
        {
            _dpiResetters.Clear();
            _dpiResetters.Add(dpi => library.Width = ScaleDip(220, dpi));
            _dpiResetters.Add(dpi => library.Padding = new Padding(ScaleDip(8, dpi), ScaleDip(8, dpi), ScaleDip(4, dpi), ScaleDip(4, dpi)));
            _dpiResetters.Add(dpi => libraryTitle.Height = ScaleDip(28, dpi));
            _dpiResetters.Add(dpi => libraryButtons.Height = ScaleDip(34, dpi));
            _dpiResetters.Add(dpi =>
            {
                newButton.Width = ScaleDip(64, dpi);
                duplicateButton.Width = ScaleDip(64, dpi);
                deleteButton.Width = ScaleDip(64, dpi);
            });
            _dpiResetters.Add(dpi => _libraryList.ItemHeight = ScaleDip(40, dpi));
            _dpiResetters.Add(dpi => _inspector.Width = ScaleDip(300, dpi));
            _dpiResetters.Add(dpi => canvas.Padding = new Padding(ScaleDip(16, dpi)));
            _dpiResetters.Add(dpi => _shapeCombo.Width = ScaleDip(92, dpi));
            _dpiResetters.Add(dpi => _backdropCombo.Width = ScaleDip(104, dpi));
            _dpiResetters.Add(dpi => _docToolbar.Padding = new Padding(ScaleDip(6, dpi), ScaleDip(3, dpi), ScaleDip(6, dpi), ScaleDip(3, dpi)));
        }

        /// <summary>
        /// ★ E-1（G1）：DPI 变化后重算固定几何。
        /// <para>
        /// 触发源：<c>WM_DPICHANGED</c>（跨显示器）与 <c>DpiChangedAfterParent</c>。
        /// 两者都会先让 WinForms 更新 <see cref="DeviceDpi"/>，再回调到这里重排。
        /// </para>
        /// </summary>
        internal void ApplyDpiScale(int deviceDpi)
        {
            if (deviceDpi <= 0) return;
            if (_lastDeviceDpi <= 0) _lastDeviceDpi = deviceDpi;
            if (deviceDpi == _lastDeviceDpi) return;

            _dip = value => ScaleDip(value, deviceDpi);
            foreach (Action<int> reset in _dpiResetters)
            {
                reset(deviceDpi);
            }

            _inspector.ApplyDpi(deviceDpi);
            MinimumSize = new Size(ScaleDip(720, deviceDpi), ScaleDip(480, deviceDpi));
            _lastDeviceDpi = deviceDpi;
            Invalidate(true);
        }

        protected override void OnDpiChangedAfterParent(EventArgs e)
        {
            base.OnDpiChangedAfterParent(e);
            ApplyDpiScale(DeviceDpi);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            DwmWindowChromeHelper.ApplyToForm(this, _palette.IsDark, _palette.SidebarBg, _palette.Border, _palette.TextMain);
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            // WM_DPICHANGED = 0x02E0：base.WndProc 已更新 DeviceDpi，这里补做几何重算。
            if (m.Msg == 0x02E0)
            {
                ApplyDpiScale(DeviceDpi);
            }
        }

        /// <summary>系统/用户主题切换 ⇒ 重刷工作区配色（预览画布不受影响，见 C-2 排除项）。</summary>
        private void OnWorkspaceThemeChanged(object? sender, EventArgs e)
        {
            if (IsDisposed) return;
            ApplyWorkspacePalette();
        }

        private void DrawLibraryItem(object? sender, DrawItemEventArgs e)
        {
            if (sender is not ListBox list || e.Index < 0 || e.Index >= _themes.Count)
            {
                return;
            }

            (string name, string subtitle) = _themes[e.Index];
            bool selected = (e.State & DrawItemState.Selected) != 0;
            using var backBrush = new SolidBrush(selected ? _palette.NavSelected : list.BackColor);
            e.Graphics.FillRectangle(backBrush, e.Bounds);
            if (selected)
            {
                using var accentBrush = new SolidBrush(_palette.Primary);
                e.Graphics.FillRectangle(accentBrush, e.Bounds.Left, e.Bounds.Top, Dip(3), e.Bounds.Height);
            }

            var nameRect = new Rectangle(e.Bounds.Left + Dip(12), e.Bounds.Top + Dip(5), e.Bounds.Width - Dip(16), Dip(16));
            var subRect = new Rectangle(e.Bounds.Left + Dip(12), e.Bounds.Top + Dip(22), e.Bounds.Width - Dip(16), Dip(14));
            TextRenderer.DrawText(e.Graphics, name, Font, nameRect, _palette.TextMain);
            TextRenderer.DrawText(e.Graphics, subtitle, _librarySubtitleFont, subRect, _palette.TextSub);
            e.DrawFocusRectangle();
        }

        /// <summary>
        /// ★ C-2（R8）：把**工作区**配色对齐到既有明暗引擎的当前配色
        /// （<see cref="SettingsThemeManager.CurrentPalette"/>）。
        /// <para>
        /// 排除项：预览画布（<c>_previewHost</c> 与各预览控件）保持主题产物本色 ——
        /// 画布显示的是主题真实观感，被工作区明暗染色等于伪造预览。
        /// </para>
        /// </summary>
        private void ApplyWorkspacePalette()
        {
            SettingsThemePalette palette = SettingsThemeManager.CurrentPalette;
            _palette = palette;

            BackColor = palette.MainBg;
            _canvasPanel.BackColor = palette.MainBg;
            _canvasToolbar.BackColor = palette.MainBg;
            _libraryPanel.BackColor = palette.SidebarBg;
            _libraryButtons.BackColor = palette.SidebarBg;
            _libraryTitle.ForeColor = palette.TextSub;
            _libraryList.BackColor = palette.SidebarBg;
            _status.BackColor = palette.SidebarBg;
            _statusSaved.ForeColor = palette.TextMain;
            _statusRoute.ForeColor = palette.TextSub;
            _inspector.BackColor = palette.CardBg;
            _inspector.ApplyPalette(palette);
            _docToolbar.BackColor = palette.CardBg;
            _previewPlaceholder.BackColor = palette.SurfaceBg;
            _previewPlaceholder.ForeColor = palette.TextSub;
            _shapeNotice.ForeColor = palette.TextSub;

            // 工具栏渲染器与文字色统一跟随深/浅工作区调色板（高对比度下保留系统原生绘制）。
            var toolStripRenderer = new StudioToolStripRenderer(palette);
            foreach (ToolStrip strip in new ToolStrip[] { _docToolbar, _canvasToolbar, _status })
            {
                strip.Renderer = toolStripRenderer;
            }

            foreach (ToolStripItem canvasItem in _canvasToolbar.Items)
            {
                if (canvasItem is ToolStripLabel canvasLabel) canvasLabel.ForeColor = palette.TextSub;
                else canvasItem.ForeColor = palette.TextMain;
            }
            foreach (ToolStripItem docItem in _docToolbar.Items)
            {
                if (docItem is ToolStripLabel docLabel) docLabel.ForeColor = palette.TextSub;
                else docItem.ForeColor = palette.TextMain;
            }
            if (_exportButton.DropDown is ToolStripDropDown dropDown)
            {
                dropDown.Renderer = toolStripRenderer;
                dropDown.BackColor = palette.CardBg;
                dropDown.ForeColor = palette.TextMain;
                foreach (ToolStripItem dropItem in _exportButton.DropDownItems)
                {
                    dropItem.BackColor = palette.CardBg;
                    dropItem.ForeColor = palette.TextMain;
                }
            }
            if (!SystemInformation.HighContrast)
            {
                foreach (ToolStripComboBox combo in new[] { _shapeCombo, _backdropCombo })
                {
                    combo.BackColor = palette.InputBg;
                    combo.ForeColor = palette.TextMain;
                    if (combo.ComboBox is ComboBox inner)
                    {
                        inner.BackColor = palette.InputBg;
                        inner.ForeColor = palette.TextMain;
                        inner.FlatStyle = FlatStyle.Flat;
                    }
                }
                foreach (Control child in _libraryButtons.Controls)
                {
                    if (child is Button btn)
                    {
                        btn.BackColor = palette.SurfaceBg;
                        btn.ForeColor = palette.TextMain;
                        btn.FlatStyle = FlatStyle.Flat;
                        btn.FlatAppearance.BorderColor = palette.Border;
                        btn.FlatAppearance.MouseOverBackColor = palette.NavHover;
                        btn.FlatAppearance.MouseDownBackColor = palette.NavSelected;
                    }
                }
            }
            _docName.ForeColor = palette.TextMain;
            _dirtyDot.ForeColor = palette.Primary;

            // 预览宿主衬底随工作区融合，GPU SwapChain 表面自身像素不受染色影响。
            _previewHost.BackColor = palette.SurfaceBg;
            if (_preview is not null)
            {
                _preview.BackColor = palette.SurfaceBg;
                _preview.BorderStyle = BorderStyle.None;
            }

            _libraryList.Invalidate();
            _previewHost.Invalidate();
            DwmWindowChromeHelper.ApplyToForm(this, palette.IsDark, palette.SidebarBg, palette.Border, palette.TextMain);
            Invalidate();
        }

        private sealed class StudioToolStripRenderer : ToolStripProfessionalRenderer
        {
            private readonly SettingsThemePalette _palette;

            public StudioToolStripRenderer(SettingsThemePalette palette)
                : base(new StudioToolStripColorTable(palette))
            {
                _palette = palette;
                RoundedEdges = false;
            }

            protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
            {
                using var pen = new Pen(_palette.Border);
                e.Graphics.DrawLine(pen, 0, e.ToolStrip.Height - 1, e.ToolStrip.Width, e.ToolStrip.Height - 1);
            }

            protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
            {
                using var pen = new Pen(_palette.Border);
                int x = e.Item.Width / 2;
                e.Graphics.DrawLine(pen, x, 4, x, e.Item.Height - 4);
            }

            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                if (e.Item is ToolStripButton or ToolStripDropDownButton or ToolStripMenuItem)
                {
                    e.TextColor = e.Item.Enabled ? _palette.TextMain : _palette.TextDisabled;
                }
                base.OnRenderItemText(e);
            }
        }

        private sealed class StudioToolStripColorTable : ProfessionalColorTable
        {
            private readonly SettingsThemePalette _p;

            public StudioToolStripColorTable(SettingsThemePalette palette) => _p = palette;

            public override Color ToolStripDropDownBackground => _p.CardBg;
            public override Color ImageMarginGradientBegin => _p.CardBg;
            public override Color ImageMarginGradientMiddle => _p.CardBg;
            public override Color ImageMarginGradientEnd => _p.CardBg;
            public override Color MenuBorder => _p.Border;
            public override Color MenuItemBorder => _p.Primary;
            public override Color MenuItemSelected => _p.NavHover;
            public override Color MenuItemSelectedGradientBegin => _p.NavHover;
            public override Color MenuItemSelectedGradientEnd => _p.NavHover;
            public override Color MenuItemPressedGradientBegin => _p.NavSelected;
            public override Color MenuItemPressedGradientEnd => _p.NavSelected;
            public override Color ButtonSelectedHighlight => _p.NavHover;
            public override Color ButtonSelectedGradientBegin => _p.NavHover;
            public override Color ButtonSelectedGradientMiddle => _p.NavHover;
            public override Color ButtonSelectedGradientEnd => _p.NavHover;
            public override Color ButtonSelectedBorder => _p.Border;
            public override Color ButtonPressedGradientBegin => _p.NavSelected;
            public override Color ButtonPressedGradientMiddle => _p.NavSelected;
            public override Color ButtonPressedGradientEnd => _p.NavSelected;
            public override Color ButtonPressedBorder => _p.Primary;
            public override Color ButtonCheckedGradientBegin => _p.NavSelected;
            public override Color ButtonCheckedGradientMiddle => _p.NavSelected;
            public override Color ButtonCheckedGradientEnd => _p.NavSelected;
            public override Color ButtonCheckedHighlight => _p.NavSelected;
            public override Color ButtonCheckedHighlightBorder => _p.Primary;
            public override Color CheckBackground => _p.NavSelected;
            public override Color CheckSelectedBackground => _p.NavSelected;
            public override Color SeparatorDark => _p.Border;
            public override Color SeparatorLight => _p.Border;
            public override Color StatusStripGradientBegin => _p.SidebarBg;
            public override Color StatusStripGradientEnd => _p.SidebarBg;
            public override Color ToolStripGradientBegin => _p.CardBg;
            public override Color ToolStripGradientMiddle => _p.CardBg;
            public override Color ToolStripGradientEnd => _p.CardBg;
            public override Color OverflowButtonGradientBegin => _p.MainBg;
            public override Color OverflowButtonGradientMiddle => _p.MainBg;
            public override Color OverflowButtonGradientEnd => _p.MainBg;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                SettingsThemeManager.ThemeChanged -= OnWorkspaceThemeChanged;
                _librarySubtitleFont.Dispose();
                _previewDebounce?.Dispose();
                _recoveryTimer?.Dispose();
            }

            base.Dispose(disposing);
            if (disposing)
            {
                _session?.Dispose();
                _session = null;
            }
        }

        // ============================================================
        // 资料库
        // ============================================================

        private void ReloadThemeList()
        {
            _themes.Clear();
            foreach (string name in ThemeDocumentStore.ListThemes())
            {
                _themes.Add((name, DescribeTheme(name)));
            }

            // 重建列表项会触发 SelectedIndexChanged：抑制它，避免误开/误提示
            _suppressSelection = true;
            try
            {
                _libraryList.BeginUpdate();
                _libraryList.Items.Clear();
                foreach (var t in _themes) _libraryList.Items.Add(t.Name);
                _libraryList.EndUpdate();
                SyncSelectionToList();
            }
            finally
            {
                _suppressSelection = false;
            }
        }

        /// <summary>把当前文档的选中状态同步到列表（不触发打开流程）。</summary>
        private void SyncSelectionToList()
        {
            int index = _themes.FindIndex(t => string.Equals(t.Name, _selectedTheme, StringComparison.Ordinal));
            if (index >= 0)
            {
                _libraryList.SelectedIndex = index;
            }
            else if (_libraryList.SelectedIndex >= 0)
            {
                _libraryList.ClearSelected();
            }
        }

        private static string DescribeTheme(string name)
        {
            try
            {
                string path = ThemeDocumentStore.PathOf(name);
                var info = new FileInfo(path);
                if (!info.Exists) return "无法读取";
                DateTime mtime = info.LastWriteTimeUtc;
                long length = info.Length;
                if (s_describeCache.TryGetValue(path, out var cached) &&
                    cached.MtimeUtc == mtime &&
                    cached.Length == length)
                {
                    return cached.Subtitle;
                }

                byte[] bytes = File.ReadAllBytes(path);
                var node = JsonNode.Parse(bytes) as JsonObject;
                string subtitle;
                // 类型判定走唯一入口 ThemeKindClassifier。
                if (ThemeKindClassifier.FromJsonNode(node) == ThemeKind.Gpu)
                {
                    string material = node?["rendering"]?["material"] is JsonValue mv &&
                        mv.TryGetValue<string>(out string? m) ? m : "gpu";
                    subtitle = "GPU · " + material;
                }
                else
                {
                    subtitle = "不支持（需 GPU）";
                }

                s_describeCache[path] = (mtime, length, subtitle);
                return subtitle;
            }
            catch
            {
                return "无法读取";
            }
        }

        private void OnThemeSelected()
        {
            if (_suppressSelection) return;
            if (_libraryList.SelectedIndex < 0 || _libraryList.SelectedIndex >= _themes.Count)
            {
                return;
            }

            string name = _themes[_libraryList.SelectedIndex].Name;
            if (string.Equals(name, _selectedTheme, StringComparison.Ordinal)) return;

            // 未保存修改：保存／放弃继续，取消则恢复列表选中项
            if (!ConfirmCloseCurrentDocument())
            {
                ReselectList(_selectedTheme);
                return;
            }

            OpenTheme(name);
        }

        private void ReselectList(string name)
        {
            _suppressSelection = true;
            try
            {
                int index = _themes.FindIndex(t => string.Equals(t.Name, name, StringComparison.Ordinal));
                _libraryList.SelectedIndex = index >= 0 ? index : -1;
            }
            finally
            {
                _suppressSelection = false;
            }
        }

        private void OpenTheme(string name)
        {
            ThemeDocumentSession session;
            try
            {
                if (ThemeDocumentStore.TryLoadRecovery(name, out ThemeDraftSnapshot? snapshot) &&
                    snapshot is not null && snapshot.Revision > snapshot.SavedRevision)
                {
                    DialogResult choice = MessageBox.Show(
                        this,
                        $"检测到主题“{name}”的未保存恢复草稿。\n\n" +
                        "“是”= 恢复草稿；“否”= 丢弃草稿并打开磁盘版本。\n" +
                        "若源文件已被外部修改，恢复会打开独立副本，保存前需另存为新主题。\n" +
                        "恢复的草稿中如有旧版阈值编辑，会被自动清理（状态阈值来自当前生效设置，主题只负责颜色）。",
                        "恢复草稿",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Question);
                    if (choice == DialogResult.Yes)
                    {
                        (session, bool conflictCopied) = ThemeDocumentSession.Restore(snapshot);
                        if (conflictCopied)
                        {
                            _statusSaved.Text = "源文件已变化：已打开恢复副本，保存前请另存为新主题。";
                        }
                    }
                    else
                    {
                        ThemeDocumentStore.DeleteRecovery(name);
                        session = ThemeDocumentSession.Open(name);
                    }
                }
                else
                {
                    session = ThemeDocumentSession.Open(name);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "打开主题失败：" + ex.Message, "主题工作室",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            ThemeDocumentSession? previous = _session;
            _session = session;
            _selectedTheme = name;
            _inspector.Bind(_session);
            // 代码路径（新建/复制/打开）同步列表选中项，不触发打开流程
            _suppressSelection = true;
            try
            {
                SyncSelectionToList();
            }
            finally
            {
                _suppressSelection = false;
            }
            UpdateDocumentUi();
            RefreshPreviewNow();

            // ★ 预览此时已切到新草稿，旧会话借出去的 GDI 字体才能安全释放
            //   （每次换文档省下一组 4 个 Font，否则只等终结器回收）。
            previous?.Dispose();
        }

        private bool ConfirmCloseCurrentDocument()
        {
            // ★ 先提交待处理的文本输入：IsDirty 只反映已提交的编辑，
            //   防抖窗口内刚敲进去的值若不先落地，这里会误判"没有改动"而直接放行。
            _inspector.FlushPendingEdits();

            if (_session is null || !_session.IsDirty) return true;

            DialogResult choice = MessageBox.Show(
                this,
                $"主题“{_session.ThemeName}”有未保存的修改。保存吗？",
                "主题工作室",
                MessageBoxButtons.YesNoCancel,
                MessageBoxIcon.Question);
            return choice switch
            {
                DialogResult.Yes => SaveSession().Success,
                DialogResult.No => true,
                _ => false
            };
        }

        private void CreateGpuTheme()
        {
            string? name = PromptName("新建主题", SuggestNewName("新主题"));
            if (name is null) return;

            try
            {
                ThemeFileService.CreateGpuTheme(name);
                ReloadThemeList();
                OpenTheme(name);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "新建失败：" + ex.Message, "主题工作室",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private string SuggestNewName(string prefix = "新主题")
        {
            for (int i = 1; i < 1000; i++)
            {
                string candidate = i == 1 ? prefix : $"{prefix}{i}";
                if (!ThemeDocumentStore.Exists(candidate)) return candidate;
            }

            return "新主题" + Guid.NewGuid().ToString("N")[..6];
        }

        private void DuplicateSelected()
        {
            if (_libraryList.SelectedIndex < 0) return;
            string src = _themes[_libraryList.SelectedIndex].Name;
            string? name = PromptName("复制主题", SuggestDuplicateName(src));
            if (name is null) return;

            try
            {
                ThemeFileService.DuplicateTheme(src, name);
                ReloadThemeList();
                OpenTheme(name);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "复制失败：" + ex.Message, "主题工作室",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private static string SuggestDuplicateName(string src)
        {
            for (int i = 2; i < 1000; i++)
            {
                string candidate = $"{src} 副本{i}";
                if (!ThemeDocumentStore.Exists(candidate)) return candidate;
            }

            return src + " 副本";
        }

        private void DeleteSelected()
        {
            if (_libraryList.SelectedIndex < 0) return;
            string name = _themes[_libraryList.SelectedIndex].Name;

            if (_session is not null &&
                string.Equals(_session.ThemeName, name, StringComparison.Ordinal) &&
                !ConfirmCloseCurrentDocument())
            {
                return;
            }

            if (MessageBox.Show(this, $"删除主题“{name}”？此操作不可撤销。", "主题工作室",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            {
                return;
            }

            try
            {
                if (_session is not null && string.Equals(_session.ThemeName, name, StringComparison.Ordinal))
                {
                    var deletedSession = _session;
                    _session = null;
                    _selectedTheme = string.Empty;
                    RefreshPreviewNow();
                    deletedSession.Dispose();
                }

                ThemeFileService.DeleteTheme(name);
                ReloadThemeList();
                UpdateDocumentUi();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "删除失败：" + ex.Message, "主题工作室",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        // ============================================================
        // 文档操作
        // ============================================================

        private ThemeSaveResult SaveSession(bool suppressDialogs = false)
        {
            if (_session is null) return new ThemeSaveResult { Success = false, Error = "未打开主题。" };

            // 所有保存路径（保存按钮 / Ctrl+S / 保存并应用 / 关窗确认）都先落地待提交输入。
            _inspector.FlushPendingEdits();

            ThemeSaveResult result = _session.Save();
            if (suppressDialogs)
            {
                _statusSaved.Text = result.Success
                    ? "保存成功。"
                    : "保存失败：" + (result.Error ?? "未知错误");
            }
            else
            {
                ReportSaveResult(result, saveAction: "保存");
            }
            if (result.Success)
            {
                _recoveryTimer.Stop();
                ReloadThemeList();
                UpdateDocumentUi();
            }

            return result;
        }

        private ThemeSaveResult SaveSessionAs()
        {
            if (_session is null) return new ThemeSaveResult { Success = false, Error = "未打开主题。" };

            string? name = PromptName("另存为", SuggestDuplicateName(_session.ThemeName));
            if (name is null) return new ThemeSaveResult { Success = false, Error = "已取消。" };

            ThemeSaveResult result = _session.SaveAs(name);
            ReportSaveResult(result, saveAction: "另存为");
            if (result.Success)
            {
                _recoveryTimer.Stop();
                ReloadThemeList();
                UpdateDocumentUi();
            }

            return result;
        }

        private void ApplySession(bool suppressSaveDialogs = false)
        {
            if (_session is null) return;

            // 保存/应用前提交待处理的文本输入，否则防抖窗口内的最后一次编辑不会写盘。
            _inspector.FlushPendingEdits();

            // 有修改时走"保存并应用"顺序；保存失败不进入应用。
            if (_session.IsDirty)
            {
                ThemeSaveResult saved = SaveSession(suppressSaveDialogs);
                if (!saved.Success) return;
            }

            if (_applyGateway is null)
            {
                _statusSaved.Text = "已保存；应用入口未接线。";
                return;
            }

            try
            {
                ThemeApplyResult result = _applyGateway.ApplySavedTheme(_session.ThemeName, _session.Revision);
                if (!result.Success && !result.Partial)
                {
                    _statusSaved.Text = FormatApplyFailureStatus(result);
                    return;
                }

                if (result.Success)
                {
                    _statusSaved.Text = $"已保存并应用（修订 r{result.Revision}，{result.EffectiveRoute ?? "正常生效"}）。";
                }
                else
                {
                    _statusSaved.Text = $"主题已生效（{result.EffectiveTheme ?? "当前主题"}），但部分模块失败：" +
                        (result.Error ?? "可在设置中重试") + "；不存在原子回滚。";
                }
            }
            catch (Exception ex)
            {
                _statusSaved.Text = "已保存；应用异常：" + ex.Message;
            }
        }

        private static string FormatApplyFailureStatus(ThemeApplyResult result)
        {
            string stageDescription = result.Stage switch
            {
                ThemeApplyStage.SettingsPersisted => "Settings 持久化失败",
                ThemeApplyStage.ThemeApplied => "运行时应用失败",
                _ => "应用阶段失败"
            };
            string rollbackDescription = result.SettingsRollback switch
            {
                SettingsRollbackState.Restored => "；Settings 已回滚到旧主题",
                SettingsRollbackState.Failed => "；Settings 回滚失败，磁盘可能仍指向新主题",
                SettingsRollbackState.Unknown => "；Settings 回滚状态未知",
                _ => string.Empty
            };

            return $"已保存；{stageDescription}；" +
                (result.Error ?? "未提供错误信息") +
                rollbackDescription;
        }

        private void ExportThemeJsonAction()
        {
            if (_session is null)
            {
                _statusSaved.Text = "未打开主题，无法导出。";
                return;
            }

            using var sfd = new SaveFileDialog
            {
                Title = "导出主题 JSON",
                Filter = "JSON 文件 (*.json)|*.json",
                FileName = $"{_session.ThemeName}.json"
            };
            if (sfd.ShowDialog(this) == DialogResult.OK)
            {
                ThemeExportResult res = ThemeExportService.ExportJson(_session, sfd.FileName);
                _statusSaved.Text = res.Success
                    ? $"导出 JSON 成功（修订 r{_session.Revision}，{Path.GetFileName(sfd.FileName)}）。"
                    : "导出 JSON 失败：" + res.Error;
            }
        }

        private void ExportEffectImageAction()
        {
            if (_session is null)
            {
                _statusSaved.Text = "未打开主题，无法导出。";
                return;
            }

            using var sfd = new SaveFileDialog
            {
                Title = "导出主题效果图",
                Filter = "PNG 图片 (*.png)|*.png",
                FileName = _previewShape == PreviewShape.Taskbar
                    ? $"{_session.ThemeName}_taskbar.png"
                    : $"{_session.ThemeName}_preview.png"
            };
            if (sfd.ShowDialog(this) == DialogResult.OK)
            {
                var pref = ImageRoutePreference.Auto;
                ThemeExportImageFormFactor formFactor = _previewShape switch
                {
                    PreviewShape.Horizontal => ThemeExportImageFormFactor.Horizontal,
                    PreviewShape.Taskbar => ThemeExportImageFormFactor.Taskbar,
                    _ => ThemeExportImageFormFactor.Vertical
                };
                ThemeImageExportResult res = formFactor == ThemeExportImageFormFactor.Taskbar
                    ? ThemeExportService.ExportEffectImage(
                        _session, sfd.FileName, pref, formFactor,
                        _appSettings, ResolveLightMode(_appSettings))
                    : ThemeExportService.ExportEffectImage(_session, sfd.FileName, pref, formFactor);
                _statusSaved.Text = res.Success
                    ? $"导出效果图成功（路线：{res.Route}）。"
                    : "导出效果图失败：" + res.Error;
            }
        }

        private void PrepareSubmissionMaterialsAction()
        {
            if (_session is null)
            {
                _statusSaved.Text = "未打开主题，无法生成投稿资料。";
                return;
            }

            using var fbd = new FolderBrowserDialog
            {
                Description = "选择投稿资料输出文件夹",
                UseDescriptionForTitle = true
            };
            if (fbd.ShowDialog(this) == DialogResult.OK)
            {
                using var metadataDialog = new ThemeSubmissionDialog(_session.ThemeName);
                if (metadataDialog.ShowDialog(this) != DialogResult.OK) return;
                ThemeSubmissionResult res = ThemeExportService.PrepareSubmissionMaterials(
                    _session, fbd.SelectedPath, metadataDialog.Metadata);
                _statusSaved.Text = res.Success
                    ? $"投稿资料已生成（路径：{res.Directory}，待市场审核）。"
                    : "生成投稿资料失败：" + res.Error;
            }
        }

        private void ReportSaveResult(ThemeSaveResult result, string saveAction)
        {
            if (result.Success)
            {
                _statusSaved.Text = result.Diagnostics.Count > 0
                    ? $"{saveAction}成功（含 {result.Diagnostics.Count} 条诊断）。"
                    : $"{saveAction}成功。";
                return;
            }

            if (result.ExternalConflict)
            {
                DialogResult choice = MessageBox.Show(
                    this,
                    "主题文件已被外部修改。覆盖外部更改，还是另存副本？\n\n" +
                    "“是”= 覆盖外部更改；“否”= 另存副本；“取消”= 保留当前草稿。",
                    saveAction + "冲突",
                    MessageBoxButtons.YesNoCancel,
                    MessageBoxIcon.Warning);
                if (choice == DialogResult.Yes && _session is not null)
                {
                    ThemeSaveResult forced = _session.Save(overwriteExternalChanges: true);
                    ReportSaveResult(forced, saveAction);
                    if (forced.Success)
                    {
                        ReloadThemeList();
                        UpdateDocumentUi();
                    }
                }
                else if (choice == DialogResult.No)
                {
                    SaveSessionAs();
                }

                return;
            }

            _statusSaved.Text = saveAction + "失败：" + result.Error;
            MessageBox.Show(this, saveAction + "失败：" + result.Error, "主题工作室",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        private void Undo()
        {
            if (_session is null) return;
            if (_session.Undo())
            {
                RebindInspector();
                OnSessionChanged();
            }
        }

        private void Redo()
        {
            if (_session is null) return;
            if (_session.Redo())
            {
                RebindInspector();
                OnSessionChanged();
            }
        }

        private void RebindInspector()
        {
            if (_session is null) return;
            // 增量刷新：字段序列不变时只刷新行值（不重建控件），
            // 序列真的变化才整体重建——预设切换不再让所有选项一起闪。
            _inspector.RefreshStructure();
        }

        private void OnSessionChanged(ThemePropertyInvalidation invalidation = ThemePropertyInvalidation.Layout)
        {
            // 视图状态不制造脏状态：这里只反映会话事实。
            UpdateDocumentUi();
            SchedulePreviewRefresh(invalidation);

            // 空闲 2 秒持久化恢复草稿
            _recoveryTimer.Stop();
            if (_session?.IsDirty == true)
            {
                _recoveryTimer.Start();
            }
            else
            {
                System.Threading.Interlocked.Increment(ref _recoveryWriteSequence);
            }
        }

        private static int InvalidationSeverity(ThemePropertyInvalidation inv) => inv switch
        {
            ThemePropertyInvalidation.Layout => 4,
            ThemePropertyInvalidation.Font => 3,
            ThemePropertyInvalidation.Color => 2,
            _ => 1
        };

        /// <summary>防抖刷新预览（连续编辑合并到一次渲染，保留最高失效级别）。</summary>
        private void SchedulePreviewRefresh(ThemePropertyInvalidation invalidation = ThemePropertyInvalidation.Layout)
        {
            if (!_pendingPreviewInvalidation.HasValue ||
                InvalidationSeverity(invalidation) > InvalidationSeverity(_pendingPreviewInvalidation.Value))
            {
                _pendingPreviewInvalidation = invalidation;
            }
            _previewDebounce?.Stop();
            _previewDebounce?.Start();
        }

        /// <summary>立即把草稿交给同源预览控件（按预览形态路由）。</summary>
        private void RefreshPreviewNow(ThemePropertyInvalidation invalidation = ThemePropertyInvalidation.Layout)
        {
            // ★ 取消尚未触发的防抖刷新：本方法本身就是"立刻刷新"。
            _previewDebounce?.Stop();
            _pendingPreviewInvalidation = null;

            if (_session is null)
            {
                _previewPlaceholder.Visible = true;
                ShowPreviewControl(_previewPlaceholder);
                return;
            }

            try
            {
                switch (_previewShape)
                {
                    case PreviewShape.Horizontal:
                        EnsurePreviewControl();
                        _preview!.SetTheme(_session.Draft, PreviewShape.Horizontal, invalidation);
                        if (_preview.IsGpuPreviewActive)
                        {
                            ShowPreviewControl(_preview);
                        }
                        else
                        {
                            ShowHorizontalPlaceholder();
                        }
                        break;

                    case PreviewShape.Taskbar:
                        if (_taskbarPreview is null)
                        {
                            _taskbarPreview = new TaskbarPreviewControl
                            {
                                Dock = DockStyle.Fill,
                                BackColor = PreviewBack,
                            };
                            _previewHost.Controls.Add(_taskbarPreview);
                        }

                        // 任务栏预览只读取 15 个任务栏标量字段，无需整份 Settings JSON 深拷贝。
                        if (_appSettings is not null)
                        {
                            _taskbarPreview.ApplySettings(_appSettings);
                        }
                        _taskbarPreview.LightMode = ResolveLightMode(_appSettings);
                        _taskbarPreview.SetTheme(_session.Draft);
                        ShowPreviewControl(_taskbarPreview);
                        break;

                    default:
                        EnsurePreviewControl();
                        _preview!.SetTheme(_session.Draft, PreviewShape.Vertical, invalidation);
                        ShowPreviewControl(_preview);
                        break;
                }
            }
            catch (Exception ex)
            {
                _statusSaved.Text = "预览失败：" + ex.Message;
                return;
            }

            _previewPlaceholder.Visible = false;
            UpdateRouteStatus();
        }

        private void EnsurePreviewControl()
        {
            if (_preview is null)
            {
                // 竖向预览不再填满宿主：控件按"设置面板宽度比例"自适配尺寸并在
                // 宿主内居中（ThemePreviewControl.UpdatePanelFitBounds），所见即所得；
                // 横向/任务栏形态由各自预览控件负责填满。
                _preview = new ThemePreviewControl
                {
                    Dock = DockStyle.None,
                    BackColor = _palette.SurfaceBg,
                    BorderStyle = BorderStyle.None,
                };
                _preview.GpuPreviewUnavailable += OnGpuPreviewUnavailable;
                _previewHost.Controls.Add(_preview);
            }
        }

        private void OnGpuPreviewUnavailable(object? sender, EventArgs e)
        {
            if (IsDisposed || !IsHandleCreated)
            {
                return;
            }

            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed || _session is null)
                    {
                        return;
                    }

                    // R02：失败通知只切换“现有画布的实际路线”，不能再走
                    // RefreshPreviewNow → SetTheme → UpdateTheme 的完整重建路径。
                    // 后者会在每次失败时重新从 raw theme 开始，形成无输入刷新循环。
                    if (_previewShape == PreviewShape.Horizontal)
                    {
                        ShowHorizontalPlaceholder();
                    }
                    else if (_preview is not null)
                    {
                        ShowPreviewControl(_preview);
                    }

                    UpdateRouteStatus();
                }));
            }
            catch
            {
                // 关闭阶段忽略。
            }
        }

        private void ShowHorizontalPlaceholder()
        {
            _horizontalPlaceholder ??= new Label
            {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(30, 34, 40),
                ForeColor = Color.FromArgb(180, 187, 196),
                TextAlign = ContentAlignment.MiddleCenter,
                Text = "GPU 横向预览在本机不可用\n（编辑与 JSON 导出仍可继续）"
            };
            if (!_previewHost.Controls.Contains(_horizontalPlaceholder))
            {
                _previewHost.Controls.Add(_horizontalPlaceholder);
            }

            ShowPreviewControl(_horizontalPlaceholder);
            UpdateRouteStatus();
        }

        private static bool ResolveLightMode(Settings? settings)
        {
            if (settings is null)
            {
                return false;
            }

            if (settings.SettingThemeMode == SettingThemeMode.Light)
            {
                return true;
            }

            if (settings.SettingThemeMode == SettingThemeMode.Dark)
            {
                return false;
            }

            return SettingsThemeManager.TryReadSystemUsesLightTheme() ?? false;
        }

        private void ShowPreviewControl(Control active)
        {
            if (_preview is not null)
            {
                bool show = ReferenceEquals(_preview, active);
                if (_preview.Visible != show) _preview.Visible = show;
            }
            if (_taskbarPreview is not null)
            {
                bool show = ReferenceEquals(_taskbarPreview, active);
                if (_taskbarPreview.Visible != show) _taskbarPreview.Visible = show;
            }
            if (_horizontalPlaceholder is not null)
            {
                bool show = ReferenceEquals(_horizontalPlaceholder, active);
                if (_horizontalPlaceholder.Visible != show) _horizontalPlaceholder.Visible = show;
            }
            if (!active.Visible) active.Visible = true;
            if (_previewHost.Controls.GetChildIndex(active, false) != 0)
            {
                active.BringToFront();
            }
        }

        private void OnPreviewShapeChanged()
        {
            PreviewShape shape = _shapeCombo.SelectedIndex switch
            {
                1 => PreviewShape.Horizontal,
                2 => PreviewShape.Taskbar,
                _ => PreviewShape.Vertical
            };
            if (shape == _previewShape) return;
            _previewShape = shape;

            _shapeNotice.Text = shape switch
            {
                PreviewShape.Horizontal => "固定模拟数据 · 生产横排渲染",
                PreviewShape.Taskbar => "颜色由设置驱动，主题只影响布局",
                _ => string.Empty
            };

            RefreshPreviewNow();
        }

        private void UpdateRouteStatus()
        {
            if (_session is null)
            {
                _statusRoute.Text = "预览路线：—";
                return;
            }

            if (_previewShape == PreviewShape.Taskbar)
            {
                _statusRoute.Text = "预览形态：任务栏 · 常规绘制（颜色由设置驱动，布局随主题）";
                return;
            }

            if (_previewShape == PreviewShape.Horizontal)
            {
                if (_preview?.IsGpuPreviewActive == true)
                {
                    _statusRoute.Text = "预览形态：横向 · GPU 场景（生产同源）";
                }
                else
                {
                    _statusRoute.Text = "预览形态：横向 · GPU 不可用（占位）";
                }
                return;
            }

            // 竖向 Vertical
            if (_preview?.IsGpuPreviewActive == true)
            {
                string? telemetry = _preview.GpuTelemetrySummary;
                _statusRoute.Text = string.IsNullOrWhiteSpace(telemetry)
                    ? "预览路线：GPU 场景（同源）"
                    : $"预览路线：GPU（{telemetry}）";
            }
            else
            {
                string reason = _preview?.GpuPlaceholderReason
                    ?? _preview?.GpuPreviewError ?? "未启动";
                _statusRoute.Text = "预览路线：GPU 不可用（占位）— " + reason;
            }
        }

        /// <summary>按语义角色点选定位到检查器对应的属性字段（N05）。</summary>
        public bool SelectPropertyByRole(ThemePropertyCatalog.SemanticElementRole role)
        {
            Theme? draft = _session?.Draft;
            string path = ThemePropertyCatalog.ResolvePropertyPath(draft, role, _inspector.Target);
            if (path.Length == 0)
            {
                _statusSaved.Text = "当前主题没有与该语义元素对应的可编辑字段。";
                return false;
            }

            bool focused = _inspector.FocusProperty(path);
            if (focused)
            {
                _statusSaved.Text = $"已定位到属性：{path}";
            }
            return focused;
        }

        private void UpdateDocumentUi()
        {
            // ★ 局部变量单次读取：_session 是可空字段，而 hasDoc 只是布尔推断，
            //   编译器无法据此收窄 _session —— 原写法混用 `_session!` 与裸 `_session.ThemeName`，
            //   后者就是 1018 行的 CS8602。这里改为一次取值 + 派生只读量，语义逐条等价。
            ThemeDocumentSession? session = _session;
            bool hasDoc = session is not null;
            string docName = session?.ThemeName ?? "—";
            bool isDirty = session?.IsDirty ?? false;
            int undoCount = session?.UndoCount ?? 0;
            int redoCount = session?.RedoCount ?? 0;

            _docName.Text = docName;
            _dirtyDot.Visible = isDirty;
            _undoButton.Enabled = undoCount > 0;
            _redoButton.Enabled = redoCount > 0;
            _saveButton.Enabled = hasDoc;
            _statusSaved.Text = isDirty ? "未保存的更改" :
                hasDoc ? "已保存" : "就绪";
            UpdateRouteStatus();
            Text = "LiteMonitor++ 主题工作室" + (isDirty ? " — *" : string.Empty) +
                   (hasDoc ? " — " + docName : string.Empty);
        }

        private void RegisterShortcuts()
        {
            // 计划 §3.2：Ctrl+S 保存、Ctrl+Shift+S 另存为、Ctrl+Z 撤销、Ctrl+Y/Ctrl+Shift+Z 重做。
            KeyDown += (_, e) =>
            {
                if (e.Control && e.Shift && e.KeyCode == Keys.S)
                {
                    SaveSessionAs();
                    e.Handled = true;
                }
                else if (e.Control && e.KeyCode == Keys.S)
                {
                    SaveSession();
                    e.Handled = true;
                }
                else if (e.Control && e.Shift && e.KeyCode == Keys.Z)
                {
                    Redo();
                    e.Handled = true;
                }
                else if (e.Control && e.KeyCode == Keys.Y)
                {
                    Redo();
                    e.Handled = true;
                }
                else if (e.Control && e.KeyCode == Keys.Z)
                {
                    Undo();
                    e.Handled = true;
                }
            };
        }

        // ============================================================
        // 测试钩子（仅供单元测试驱动 UI，生产代码不调用）
        // ============================================================

        internal void OpenThemeForTesting(string themeName) => OpenTheme(themeName);

        /// <summary>★ E-1（G1）：模拟 DPI 变化，触发固定几何重算（测试可观测）。</summary>
        internal void ApplyDpiScaleForTesting(int deviceDpi) => ApplyDpiScale(deviceDpi);

        /// <summary>★ E-1（G1）：资料库分栏宽度（测试可观测）。</summary>
        internal int LibraryPanelWidthForTesting => _libraryPanel.Width;

        /// <summary>★ E-1（G1）：检查器分栏宽度（测试可观测）。</summary>
        internal int InspectorWidthForTesting => _inspector.Width;

        /// <summary>★ E-1（G1）：资料库列表行高（测试可观测）。</summary>
        internal int LibraryItemHeightForTesting => _libraryList.ItemHeight;

        internal void RefreshPreviewForTesting() => RefreshPreviewNow();

        internal PropertyInspector InspectorForTesting => _inspector;

        /// <summary>测试/诊断钩子：GPU 预览会话代次。</summary>
        internal long PreviewGenerationForTesting => _preview?.CurrentGeneration ?? 0;

        /// <summary>测试/诊断钩子：GPU 预览错误信息。</summary>
        internal string? PreviewErrorForTesting => _preview?.GpuPreviewError;

        /// <summary>测试钩子：切换预览形态（0=竖向, 1=横向, 2=任务栏）。</summary>
        internal void SelectPreviewShapeForTesting(int index)
        {
            _shapeCombo.SelectedIndex = index;
        }

        internal Label? HorizontalPlaceholderForTesting => _horizontalPlaceholder;

        internal TaskbarPreviewControl? TaskbarPreviewForTesting => _taskbarPreview;

        internal ToolStripDropDownButton ExportButtonForTesting => _exportButton;

        internal ThemePreviewControl? PreviewControlForTesting => _preview;

        // ★ ToolStripItem.Text 的可空标注使其读取结果为「可能为 null」，直接返回会触发 CS8603。
        //   WinForms 内部保证 Text 永不为 null（getter 返回 _text ?? string.Empty），此处显式兜底为 "",
        //   语义与原实现完全一致（空串而非 null），不改变任何调用方可见行为。
        internal string RouteStatusTextForTesting => _statusRoute.Text ?? "";

        internal string SavedStatusTextForTesting => _statusSaved.Text ?? "";

        internal ThemeDocumentSession? SessionForTesting => _session;

        internal void UndoForTesting() => Undo();

        internal void RedoForTesting() => Redo();

        internal bool PreviewCaptureForTesting(string pngPath) =>
            _preview?.TryCaptureOnceForTesting(pngPath) == true;

        internal void ApplyForTesting() => ApplySession();

        internal void ApplyWithoutDialogsForTesting() => ApplySession(suppressSaveDialogs: true);

        internal void ExportJsonForTesting(string path) => ThemeExportService.ExportJson(_session!, path);

        internal void ExportEffectImageForTesting(string path) => ThemeExportService.ExportEffectImage(_session!, path, ImageRoutePreference.Auto);

        internal void PrepareSubmissionForTesting(string dir) => ThemeExportService.PrepareSubmissionMaterials(_session!, dir);

        private string? PromptName(string title, string initial)
        {
            using var dialog = new Form
            {
                Text = title,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterParent,
                ClientSize = new Size(Dip(360), Dip(110)),
                MaximizeBox = false,
                MinimizeBox = false,
                Font = Font,
            };
            var label = new Label { Text = "主题名：", Location = new Point(Dip(12), Dip(12)), AutoSize = true };
            var box = new TextBox
            {
                Location = new Point(Dip(12), Dip(34)),
                Width = Dip(330),
                Text = initial,
            };
            var ok = new Button
            {
                Text = "确定",
                DialogResult = DialogResult.OK,
                Location = new Point(Dip(190), Dip(70)),
                Width = Dip(72),
            };
            var cancel = new Button
            {
                Text = "取消",
                DialogResult = DialogResult.Cancel,
                Location = new Point(Dip(270), Dip(70)),
                Width = Dip(72),
            };
            dialog.Controls.AddRange([label, box, ok, cancel]);
            dialog.AcceptButton = ok;
            dialog.CancelButton = cancel;

            while (dialog.ShowDialog(this) == DialogResult.OK)
            {
                string name = box.Text.Trim();
                try
                {
                    ThemeFileService.ValidateThemeName(name);
                    return name;
                }
                catch (ArgumentException ex)
                {
                    MessageBox.Show(this, "名称无效：" + ex.Message, title,
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }

            return null;
        }
    }

}
