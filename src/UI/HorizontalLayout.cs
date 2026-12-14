using LiteMonitor.src.Core;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;

namespace LiteMonitor
{
    public enum LayoutMode
    {
        Horizontal,
        Taskbar
    }

    public class HorizontalLayout
    {
        private readonly Theme _t;
        private readonly LayoutMode _mode;
        private readonly Settings _settings;

        private readonly int _padding;
        private int _rowH;

        // DPI
        private float _dpiScale = 1f;
        private readonly Control? _measurementControl;

        // ★【F12】受控字体度量：DPI 来源 + 度量缓存。
        //   绘制帧只消费这里算好的结果，不再自己调 Font.GetHeight(Graphics)。
        private readonly IDisplayDpiSource? _dpiSource;
        private readonly FontMetricsCache _metrics;

        // ★【F12】已知被释放的主题字体（只记负向判定）。
        //   高频布局测量不该反复去撞同一个已释放字体的异常。
        private Font? _knownDisposedFont;

        public int PanelWidth { get; private set; }

        /// <summary>
        /// 当前行高（物理像素）。
        /// <para>★【F12】句柄不存在 / 正在销毁时**推迟测量**，此时行高可能仍为 0
        ///   （由 <see cref="MinPanelHeight"/> 兜底保留最小布局）。</para>
        /// </summary>
        internal int RowHeight => _rowH;

        /// <summary>
        /// 当前 DPI 缩放系数（设备 DPI / 96）。
        /// <para>★【F12】句柄不可用、测量被推迟时保持上一次的有效值（初始 1.0）。</para>
        /// </summary>
        internal float DpiScale => _dpiScale;

        /// <summary>
        /// 空态下的**最小面板高度**（物理像素）。
        /// <para>★ 全部可见项关闭时列集合为空，<see cref="Build"/> 过去直接返回 0，
        ///   调用方据此把客户区高度写成 0 ⇒ 面板整个从屏幕上消失。
        ///   用户既看不到任何指标，也分不清是"没有勾选任何项"还是"程序崩了"。
        ///   这里给一个最小高度，让它退化成一块**空面板**而不是凭空消失。</para>
        /// <para>★ 任务栏模式不使用这个值：任务栏高度由任务栏自己的 Placement 决定，
        ///   <c>Build</c> 的返回值在任务栏链路上不被消费（TaskbarForm 只取 PanelWidth）。</para>
        /// </summary>
        public int MinPanelHeight => Math.Max(_rowH + _padding, 24);

        public HorizontalLayout(Theme t, int initialWidth, LayoutMode mode, Settings? settings = null, Control? measurementControl = null)
            : this(t, initialWidth, mode, settings, measurementControl, null, null)
        {
        }

        /// <summary>
        /// ★【F12】受控布局阶段用的构造重载：显式注入 DPI 来源与度量缓存。
        /// <para>★ DPI 来源为 <c>null</c> ⇒ 没有任何显示上下文 ⇒ 用基线 DPI（96）做一次
        ///   **确定性**测量；DPI 来源存在但**当前不可用**（句柄不存在 / 正在销毁）
        ///   ⇒ <b>推迟测量</b>，保留最小布局（见 <see cref="EnsureRowHeight"/>）。</para>
        /// </summary>
        internal HorizontalLayout(
            Theme t,
            int initialWidth,
            LayoutMode mode,
            Settings? settings,
            Control? measurementControl,
            IDisplayDpiSource? dpiSource,
            FontMetricsCache? metrics)
        {
            _t = t;
            _mode = mode;
            _settings = settings ?? Settings.Load();
            _measurementControl = measurementControl;
            _metrics = metrics ?? new FontMetricsCache();
            _dpiSource = dpiSource
                ?? (measurementControl is not null ? new ControlDisplayDpiSource(measurementControl) : null);

            _padding = t.Layout.Padding;

            if (mode == LayoutMode.Horizontal)
            {
                EnsureRowHeight();
            }
            else
                _rowH = 0; // 任务栏模式稍后根据 taskbarHeight 决定

            PanelWidth = initialWidth;
        }

        /// <summary>
        /// ★【F12】受控布局阶段的字体度量：在**有效字体 + 稳定 DPI** 下算出行高并缓存。
        /// <para>★ 这里**不再**调用 <c>Font.GetHeight(Graphics)</c>：
        ///   该重载把 Graphics 交给 GDI+，Graphics 已释放时抛 <c>ArgumentException</c>；
        ///   而 <c>Font.Height</c> / <c>Font.GetHeight(float)</c> 在**字体已释放**时抛
        ///   <c>ArgumentException("Parameter is not valid.")</c> —— 这正是 #574 的崩溃形态。
        ///   现在统一走 <see cref="FontMetricsCache"/>（<c>Font.GetHeight(float dpi)</c>，
        ///   Graphics 无关，且同 DPI 下与 <c>GetHeight(Graphics)</c> 逐位等价）。</para>
        /// <para>★ DPI 必须是**设备 DPI**：主题字体是 Point 单位，GDI+/GDI 都按设备 DPI 放大；
        ///   用 96 DPI 的 <c>Font.Height</c> 会在 150%/200% 下把行高算小 ⇒ 文字被裁切。</para>
        /// <para>★ 句柄不存在 / 正在销毁 ⇒ <b>推迟测量</b>：行高保持不变，
        ///   由 <see cref="MinPanelHeight"/> 兜底保留最小布局。</para>
        /// </summary>
        private void EnsureRowHeight()
        {
            if (_mode != LayoutMode.Horizontal) return;

            int dpi;
            if (_dpiSource is null)
            {
                // 没有任何显示上下文 ⇒ 基线 DPI 的确定性测量（不需要 Graphics）。
                dpi = FontMetricsCache.BaselineDpi;
            }
            else if (!_dpiSource.TryGetDpi(out dpi) || dpi <= 0)
            {
                // ★ 句柄不存在 / 正在销毁 ⇒ 推迟测量（不新建 HWND、不碰已释放对象）。
                return;
            }

            int rowH = _metrics.Measure(_t.FontItem, _t.FontValue, dpi).RowHeight;
            if (rowH <= 0)
            {
                // 字体不可用（多半已被释放）⇒ 推迟测量，保留最小布局。
                // 诊断已由 FontMetricsCache 记录（应用层只补诊断，不冒充原生边界修复）。
                return;
            }

            _rowH = rowH;
            _dpiScale = dpi / 96f;
        }

        /// <summary>
        /// ★【F12】取一个用于**文本宽度测量**的 Graphics。
        /// <para>★ 句柄不存在 / 正在销毁 ⇒ <b>不</b>调用 <c>CreateGraphics()</c>
        ///   （它会强制创建 HWND），退回桌面 DC —— 桌面 DC 始终有效，
        ///   测量因此不会碰到"已释放 Graphics"。</para>
        /// </summary>
        private Graphics CreateMeasurementGraphics()
        {
            Control? control = _measurementControl;
            if (control is not null)
            {
                try
                {
                    if (!control.IsDisposed && control.IsHandleCreated)
                    {
                        Graphics? g = control.CreateGraphics();
                        if (g is not null) return g;
                    }
                }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
            }

            return Graphics.FromHwnd(IntPtr.Zero);
        }

        /// <summary>
        /// ★【F12】取一个**可测量**的字体：主题字体已被释放时退回系统字体并记录诊断。
        /// <para>已释放的字体读度量会抛 <c>ArgumentException("Parameter is not valid.")</c>，
        ///   绝不能让它冒到绘制路径上。</para>
        /// <para>★ 已知被释放的字体只判一次（<see cref="_knownDisposedFont"/>）：
        ///   布局测量在高频路径上重复调用，不能每次都去撞一次异常。</para>
        /// </summary>
        private Font ResolveFont(Font? themeFont)
        {
            // ★ 兜底用**系统**字体（DefaultFont 是系统字体 ⇒ 任何释放流程都不会碰它）。
            if (themeFont is null) return SystemFonts.DefaultFont;

            // 已知被释放 ⇒ 直接退回，不再重复撞异常（只记负向判定，不缓存"可用"结论）。
            if (ReferenceEquals(themeFont, _knownDisposedFont)) return SystemFonts.DefaultFont;

            try
            {
                // 已释放的字体在这里抛 ArgumentException（Font.Height 会检查 disposed）。
                _ = themeFont.Height;
                return themeFont;
            }
            catch (ArgumentException ex)
            {
                _knownDisposedFont = themeFont;
                _metrics.RecordDiagnostic("HorizontalLayout.ResolveFont: 主题字体已释放", ex);
                return SystemFonts.DefaultFont;
            }
        }

        /// <summary>
        /// Build：横屏/任务栏共用布局
        /// </summary>
        public int Build(List<Column> cols, int taskbarHeight = 32) =>
            Build(cols, taskbarHeight, maxPanelWidth: 0);

        /// <summary>
        /// Build：横屏/任务栏共用布局。
        /// 横屏模式下传入正数 <paramref name="maxPanelWidth"/> 时，若单行总宽超过屏幕可用宽度，
        /// 自动将溢出列折行排列，避免窗体超出屏幕工作区或被 Win32 最大尺寸截断。
        /// </summary>
        public int Build(List<Column> cols, int taskbarHeight, int maxPanelWidth)
        {
            // ★【F12】受控布局阶段：行高在"有效字体 + 稳定 DPI"下测量并缓存；
            //   绘制帧只消费缓存结果（缓存命中即零成本，DPI/主题代次变化时才重算）。
            EnsureRowHeight();

            // ★ D10：列集合为空（全部可见项关闭）时**不能返回 0** ——
            //   调用方会把客户区高度写成 0，面板直接消失，用户无从判断原因。
            //   改为返回最小高度，配合 UI 层的空态提示说明"没有可见项"。
            if (cols == null || cols.Count == 0) return MinPanelHeight;
            
            var s = _settings.GetStyle();
            float dpi = _dpiScale;
            float userScale = (_settings.UIScale > 0 && double.IsFinite(_settings.UIScale))
                ? (float)_settings.UIScale
                : 1.0f;
            float layoutScale = _mode == LayoutMode.Horizontal ? dpi * userScale : dpi;

            bool isTaskbarSingle = (_mode == LayoutMode.Taskbar && _settings.TaskbarSingleLine);
            bool isHorizontalSingle = (_mode == LayoutMode.Horizontal && _settings.HorizontalSingleLine);

            int pad = _padding;
            int padV = _padding / 2;
            int cardPadX = 0;
            int cardPadY = 0;
            int rowGap = 0;

            if (_mode == LayoutMode.Taskbar)
            {
                padV = 0;
                _rowH = isTaskbarSingle ? taskbarHeight : taskbarHeight / 2;
            }
            else
            {
                // 横屏 GPU 模式每列是一张带圆角/切角与描边的独立卡片：
                // 必须预留卡片内边距与行距，避免左侧状态点、底部行和右侧数值撞进卡片圆角边框。
                pad = Math.Max(_padding, (int)Math.Ceiling(10 * layoutScale));
                padV = Math.Max((_padding * 2) / 3, (int)Math.Ceiling(8 * layoutScale));
                cardPadX = Math.Max((int)Math.Ceiling(8 * layoutScale), (int)Math.Round(_t.Layout.GroupPadding * 0.85f));
                cardPadY = Math.Max((int)Math.Ceiling(5 * layoutScale), (int)Math.Round(_t.Layout.GroupPadding * 0.55f));
                rowGap = isHorizontalSingle ? 0 : Math.Max((int)Math.Ceiling(2 * layoutScale), 2);
            }

            int totalWidth = pad * 2;

            using (var g = CreateMeasurementGraphics())
            {
                using Font? ownedTaskbarFont = (_mode == LayoutMode.Taskbar)
                    ? new Font(s.Font, s.Size, s.Bold ? FontStyle.Bold : FontStyle.Regular)
                    : null;

                foreach (var col in cols)
                {
                    // 分别计算 Top 和 Bottom 的所需宽度（含精确标签/数值拆分宽度），列宽取两者最大值
                    MetricMeasure topMeasure = MeasureMetricItem(g, col.Top, s, layoutScale, ownedTaskbarFont);
                    MetricMeasure bottomMeasure = MeasureMetricItem(g, col.Bottom, s, layoutScale, ownedTaskbarFont);

                    col.TopLabelWidth = topMeasure.LabelWidth;
                    col.TopValueWidth = topMeasure.ValueWidth;
                    col.BottomLabelWidth = bottomMeasure.LabelWidth;
                    col.BottomValueWidth = bottomMeasure.ValueWidth;

                    int contentWidth = Math.Max(topMeasure.TotalWidth, bottomMeasure.TotalWidth);
                    col.ColumnWidth = contentWidth + cardPadX * 2;

                    totalWidth += col.ColumnWidth;
                }
            }


             // 组间距逻辑
            int gapBase = (_mode == LayoutMode.Taskbar) ? s.Gap : _settings.HorizontalItemSpacing; 
            int gap = (int)Math.Round(gapBase * layoutScale); 

            if (cols.Count > 1) totalWidth += (cols.Count - 1) * gap;

            int colHeight;
            if (_mode == LayoutMode.Taskbar)
            {
                colHeight = isTaskbarSingle ? _rowH : _rowH * 2;
            }
            else
            {
                colHeight = isHorizontalSingle
                    ? _rowH + cardPadY * 2
                    : _rowH * 2 + rowGap + cardPadY * 2;
            }

            bool wrapRows = _mode == LayoutMode.Horizontal && maxPanelWidth > 0 && totalWidth > maxPanelWidth;
            int rowStripGap = wrapRows ? Math.Max((int)Math.Ceiling(6 * layoutScale), Math.Max(gap / 2, 4)) : 0;

            // ===== 设置列 Bounds =====
            int x = pad;
            int y = padV;
            int colsInRow = 0;
            int maxRowWidth = 0;

            foreach (var col in cols)
            {
                if (wrapRows && colsInRow > 0 && x + col.ColumnWidth + pad > maxPanelWidth)
                {
                    maxRowWidth = Math.Max(maxRowWidth, x - gap + pad);
                    x = pad;
                    y += colHeight + rowStripGap;
                    colsInRow = 0;
                }

                col.Bounds = new Rectangle(x, y, col.ColumnWidth, colHeight);

                if (_mode == LayoutMode.Taskbar)
                {
                    int fixOffset = 1; 
                    
                    if (isTaskbarSingle) {
                        col.BoundsTop = new Rectangle(x, col.Bounds.Y + fixOffset, col.ColumnWidth, colHeight);
                        col.BoundsBottom = Rectangle.Empty;
                    } else {
                        // 双行模式
                        col.BoundsTop = new Rectangle(x, col.Bounds.Y + s.VOff + fixOffset, col.ColumnWidth, _rowH - s.VOff);
                        col.BoundsBottom = new Rectangle(x, col.Bounds.Y + _rowH - s.VOff + fixOffset, col.ColumnWidth, _rowH);
                    }
                }
                else
                {
                    // 横屏模式：内容行严格内缩在卡片安全区内
                    int innerX = col.Bounds.X + cardPadX;
                    int innerW = Math.Max(1, col.Bounds.Width - cardPadX * 2);
                    int topY = col.Bounds.Y + cardPadY;

                    if (isHorizontalSingle)
                    {
                        col.BoundsTop = new Rectangle(innerX, topY, innerW, _rowH);
                        col.BoundsBottom = Rectangle.Empty;
                    }
                    else
                    {
                        col.BoundsTop = new Rectangle(innerX, topY, innerW, _rowH);
                        col.BoundsBottom = new Rectangle(innerX, topY + _rowH + rowGap, innerW, _rowH);
                    }
                }

                x += col.ColumnWidth + gap;
                colsInRow++;
            }

            if (wrapRows)
            {
                if (colsInRow > 0)
                {
                    maxRowWidth = Math.Max(maxRowWidth, x - gap + pad);
                }
                PanelWidth = Math.Max(maxRowWidth, pad * 2);
                return y + colHeight + padV;
            }

            PanelWidth = totalWidth;
            return padV * 2 + colHeight;
        }

        private int MeasureTextWidth(Graphics g, string text, Font font)
        {
            int measured = TextRenderer.MeasureText(
                g,
                text,
                font,
                new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPadding).Width;

            if (_mode != LayoutMode.Horizontal) return measured;

            // GPU 横屏前景使用 DirectWrite（DIP 单位，1pt = 4/3 DIP），而 Theme.FontItem/FontValue
            // 为 GDI Point 单位；将 GDI 测量宽按 72/96 (=0.75) 并叠加 12% DirectWrite 字形余量换算，
            // 兼顾与实际绘制字宽精确对齐、零截断且不在卡片中间留下多余空白。
            const float GdiPointToDirectWriteWidthFactor = 0.84f;
            float gDpiScale = g.DpiX > 0 ? g.DpiX / 96f : 1f;
            float dpiRatio = (MathF.Abs(gDpiScale - _dpiScale) > 0.05f && gDpiScale > 0.1f)
                ? (_dpiScale / gDpiScale)
                : 1f;
            return (int)Math.Ceiling(measured * dpiRatio * GdiPointToDirectWriteWidthFactor);
        }

        private readonly record struct MetricMeasure(int TotalWidth, int LabelWidth, int ValueWidth);

        // ★ 运行期事实：调用方传的是 Column.Top / Column.Bottom（两者都是 MetricItem?），
        //   而本方法体第一行就有既存的 null 守卫（item == null → 返回 0）⇒ 形参如实声明为可空，
        //   守卫从"多余检查"变成"真正的契约"，行为不变。
        private MetricMeasure MeasureMetricItem(Graphics g, MetricItem? item, Settings.TBStyle s, float layoutScale, Font? ownedTaskbarFont = null)
        {
            if (item == null) return default;

            float dpi = _dpiScale;
            float horizontalScale = Math.Max(dpi, layoutScale);

            // [通用逻辑] 如果隐藏标签 (ShortLabel 为空 或 " ")，则只计算文本宽
            if (string.IsNullOrEmpty(item.ShortLabel) || item.ShortLabel == " ")
            {
                // 对于 Dashboard/IP 类，直接使用当前文本作为测量依据；缺失态退回状态文案
                string valText = item.TextValue ?? item.GetFormattedText(true);
                if (string.IsNullOrEmpty(valText) && _mode != LayoutMode.Taskbar && item.HardwarePresentation is { HasValue: false } missingEmpty)
                {
                    valText = missingEmpty.StatusText;
                }
                if (string.IsNullOrEmpty(valText)) return default;

                Font valFont;
                bool disposeFont = false;

                if (_mode == LayoutMode.Taskbar)
                {
                    if (ownedTaskbarFont != null)
                    {
                        valFont = ownedTaskbarFont;
                    }
                    else
                    {
                        valFont = new Font(s.Font, s.Size, s.Bold ? FontStyle.Bold : FontStyle.Regular);
                        disposeFont = true;
                    }
                }
                else
                {
                    // 横屏 GPU 前景以 ForegroundTextRole.Body（即 FontValue 等宽粗体）绘制隐藏标签项，
                    // 必须用 FontValue 测量，避免按较窄的 FontItem 测量导致长值文本（如运行时间/IP）挤压裁切。
                    valFont = ResolveFont(_t.FontValue);
                }

                try
                {
                    int w = MeasureTextWidth(g, valText, valFont);

                    if (_mode == LayoutMode.Horizontal)
                    {
                        int statusPrefix = (int)Math.Ceiling(9 * horizontalScale);
                        int safety = (int)Math.Ceiling(4 * horizontalScale);
                        return new MetricMeasure(statusPrefix + w + safety, 0, w + safety);
                    }

                    return new MetricMeasure(w + 4, 0, w + 4);
                }
                finally
                {
                    if (disposeFont) valFont.Dispose();
                }
            }
            else
            {
                // [普通逻辑] 标签 + 数值 + 间距
                // 1. Label
                string label = item.ShortLabel;
                Font labelFont, valueFont;
                bool disposeFont = false;

                if (_mode == LayoutMode.Taskbar)
                {
                    if (ownedTaskbarFont != null)
                    {
                        labelFont = ownedTaskbarFont;
                        valueFont = ownedTaskbarFont;
                    }
                    else
                    {
                        var fs = s.Bold ? FontStyle.Bold : FontStyle.Regular;
                        var f = new Font(s.Font, s.Size, fs);
                        labelFont = f; valueFont = f;
                        disposeFont = true;
                    }
                }
                else
                {
                    // ★【F12】主题字体可能已被释放 ⇒ 走可测量字体（必要时退回系统字体）。
                    labelFont = ResolveFont(_t.FontItem);
                    valueFont = ResolveFont(_t.FontValue);
                }

                try
                {
                    int wLabel = MeasureTextWidth(g, label, labelFont);

                    // 2. Value (使用样本值估算 与 当前真实值取较大者，避免真实值超宽溢出)
                    string sample = GenerateSampleText(item);
                    if (_mode == LayoutMode.Taskbar && !item.Key.StartsWith("DASH.", StringComparison.OrdinalIgnoreCase))
                        sample = "! " + sample;

                    int wValue = MeasureTextWidth(g, sample, valueFont);

                    if (_mode == LayoutMode.Horizontal)
                    {
                        string actualText = item.TextValue ?? item.GetFormattedText(true);
                        if (!string.IsNullOrEmpty(actualText))
                        {
                            int actualWidth = MeasureTextWidth(g, actualText, valueFont);
                            wValue = Math.Max(wValue, actualWidth);
                        }
                    }

                    if (_mode != LayoutMode.Taskbar && item.HardwarePresentation is { HasValue: false } missing)
                    {
                        int statusWidth = MeasureTextWidth(g, missing.StatusText, valueFont);
                        wValue = Math.Max(wValue, statusWidth);
                    }

                    // 3. Padding
                    int paddingX;
                    if (_mode == LayoutMode.Taskbar)
                        paddingX = (int)Math.Round(s.Inner * dpi);
                    else if (_settings.HorizontalFollowsTaskbar)
                        paddingX = Math.Max((int)Math.Round(s.Inner * layoutScale), (int)Math.Ceiling(6 * horizontalScale));
                    else
                        paddingX = Math.Max((int)Math.Round(_settings.HorizontalInnerSpacing * layoutScale), (int)Math.Ceiling(6 * horizontalScale));

                    if (_mode == LayoutMode.Horizontal)
                    {
                        int labelSafety = (int)Math.Ceiling(2 * horizontalScale);
                        int valueSafety = (int)Math.Ceiling(3 * horizontalScale);
                        int statusPrefix = (int)Math.Ceiling(9 * horizontalScale);
                        int measuredLabel = wLabel + labelSafety;
                        int measuredValue = wValue + valueSafety;
                        return new MetricMeasure(
                            statusPrefix + measuredLabel + paddingX + measuredValue,
                            measuredLabel,
                            measuredValue);
                    }

                    return new MetricMeasure(wLabel + wValue + paddingX, wLabel, wValue);
                }
                finally
                {
                    if (disposeFont)
                    {
                        labelFont.Dispose();
                        // valueFont is same reference as labelFont in Taskbar mode
                    }
                }
            }
        }

        private string GenerateSampleText(MetricItem item)
        {
            // 1. 优先获取 TextValue
            string val = item.TextValue ?? "";
            
            // ★★★ 优化：直接调用 GetUnitStr 获取默认单位 ★★★
            // 无论是硬件(°C) 还是 插件(从InfoService查)，这里都能统一拿到了
            string rawUnit = MetricUtils.GetUnitStr(item.Key, 0, MetricUtils.UnitContext.Taskbar);

            // 2. 硬件监控项的特殊处理（如果没有 TextValue 且不是插件项，则使用硬件估算逻辑）
            if (string.IsNullOrEmpty(val) && !item.Key.StartsWith("DASH.", StringComparison.OrdinalIgnoreCase))
            {
                val = MetricUtils.GetSampleValueStr(item.Key);

                // [特殊保留] 网速/硬盘仍需强制 "MB"，防止 GetUnitStr 返回 "KB" 导致宽度不够出现抖动
                var type = MetricUtils.GetType(item.Key);
                if (type == MetricType.DataSpeed || type == MetricType.DataSize)
                {
                    rawUnit = "MB"; 
                }
            }

            // 2. 处理显示单位 (叠加用户配置)
            // ★ BoundConfig 可空、UnitTaskbar 本身就是 string?（src/Core/Settings.cs:971-972），
            //   且 MetricUtils.GetDisplayUnit 的第三形参本来就接受 null（"没有用户自定义单位"）⇒ 如实声明为可空。
            string? userFmt = item.BoundConfig?.UnitTaskbar;
            string unit = MetricUtils.GetDisplayUnit(item.Key, rawUnit, userFmt);

            // 3. 拼接并生成样本 (将所有数字替换为 '0')
            // [Optimization] 使用 string.Create 避免中间数组分配 (Net 8.0+)
            bool appendUnit = !string.IsNullOrEmpty(unit) && !val.EndsWith(unit);
            int totalLen = val.Length + (appendUnit ? unit.Length : 0);
            
            return string.Create(totalLen, (val, unit, appendUnit), (span, state) =>
            {
                var (v, u, append) = state;
                int pos = 0;
                
                // 写入数值部分 (数字转0)
                foreach (char c in v)
                {
                    span[pos++] = char.IsDigit(c) ? '0' : c;
                }
                
                // 写入单位部分
                if (append)
                {
                    foreach (char c in u)
                    {
                        span[pos++] = char.IsDigit(c) ? '0' : c; 
                    }
                }
            });
        }

        // [通用方案] 获取当前布局的签名是否变化 (用于检测是否需要重绘)
        public string GetLayoutSignature(List<Column> cols)
        {
            if (cols == null || cols.Count == 0) return "";
            
            unchecked
            {
                int hash = 17;
                foreach (var col in cols)
                {
                    // 直接计算 Top 和 Bottom 的特征哈希（含短标签与缺失态文案，避免显卡简称就绪后列宽滞后）
                    void AddItemToHash(MetricItem? item)
                    {
                        if (item == null) return;
                        string shortLabel = item.ShortLabel ?? "";
                        hash = hash * 31 + shortLabel.Length;
                        foreach (char c in shortLabel) hash = (hash << 5) - hash + c;

                        string text = item.TextValue ?? item.GetFormattedText(true);
                        hash = hash * 31 + text.Length;
                        // 关键：数字位宽一致，所以只对非数字字符（单位、小数点）做哈希
                        foreach (char c in text) if (!char.IsDigit(c)) hash = (hash << 5) - hash + c;

                        string? statusText = item.HardwarePresentation is { HasValue: false } missing
                            ? missing.StatusText
                            : null;
                        if (!string.IsNullOrEmpty(statusText))
                        {
                            hash = hash * 31 + statusText.Length;
                            foreach (char c in statusText) hash = (hash << 5) - hash + c;
                        }
                    }

                    AddItemToHash(col.Top);
                    AddItemToHash(col.Bottom);
                }
                return hash.ToString();
            }
        }
    }

    public class Column
    {
        public MetricItem? Top;
        public MetricItem? Bottom;

        public int ColumnWidth;
        public Rectangle Bounds = Rectangle.Empty;

        // ★★ B 方案新增：上下行布局由 Layout 计算，不再由 Renderer 处理
        public Rectangle BoundsTop = Rectangle.Empty;
        public Rectangle BoundsBottom = Rectangle.Empty;

        // 横屏 GPU 前景消费的精确标签/数值测量宽度（物理像素；0 表示未测量，前景回退按比例拆分）
        public int TopLabelWidth;
        public int TopValueWidth;
        public int BottomLabelWidth;
        public int BottomValueWidth;
    }
}
