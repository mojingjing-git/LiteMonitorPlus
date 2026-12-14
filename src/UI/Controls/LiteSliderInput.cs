using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using LiteMonitor.src.Core;
using LiteMonitor.src.UI.Controls;

namespace LiteMonitor.UI.Controls;

/// <summary>
/// 自绘主题感知滑动条控件：支持鼠标拖拽、键盘方向键步进，
/// 并在程序化静默赋值时保留自定义非步进值以防止配置漂移。
/// </summary>
public sealed class LiteSliderInput : Control, IThemeRefreshable
{
    private readonly Func<int, string> _formatter;
    private int _value;
    private bool _dragging;
    private bool _hovered;

    public int Minimum { get; }
    public int Maximum { get; }
    public int Step { get; }

    public int Value
    {
        get => _value;
        set => SetValueFromUser(value);
    }

    public bool IsDragging => _dragging;

    public event EventHandler? ValueChanged;
    public event EventHandler? DragCompleted;

    public LiteSliderInput(
        int minimum,
        int maximum,
        int step,
        int initialValue,
        Func<int, string>? formatter = null,
        int width = 260)
    {
        Minimum = minimum;
        Maximum = Math.Max(minimum + 1, maximum);
        Step = Math.Max(1, step);
        _formatter = formatter ?? (v => v.ToString());
        _value = initialValue;

        SetStyle(
            ControlStyles.Selectable |
            ControlStyles.UserPaint |
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw,
            true);
        TabStop = true;

        Size = new Size(UIUtils.S(width), UIUtils.S(28));
        BackColor = UIColors.CardBg;
        ForeColor = UIColors.TextMain;
        Cursor = Cursors.Hand;
    }

    /// <summary>程序化同步当前值：保留任意自定义数值且不触发 <see cref="ValueChanged"/>。</summary>
    public void SetValueSilent(int value)
    {
        if (_value == value) return;
        _value = value;
        Invalidate();
    }

    private void SetValueFromUser(int raw)
    {
        int clamped = Math.Clamp(raw, Minimum, Maximum);
        int snapped = Minimum + (int)Math.Round((double)(clamped - Minimum) / Step) * Step;
        snapped = Math.Clamp(snapped, Minimum, Maximum);
        if (_value == snapped) return;
        _value = snapped;
        Invalidate();
        ValueChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ApplyTheme()
    {
        BackColor = UIColors.CardBg;
        ForeColor = UIColors.TextMain;
        Invalidate();
    }

    protected override bool IsInputKey(Keys keyData)
    {
        return keyData is Keys.Left or Keys.Right or Keys.Home or Keys.End || base.IsInputKey(keyData);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!Enabled) return;

        switch (e.KeyCode)
        {
            case Keys.Left:
                SetValueFromUser(_value - Step);
                e.Handled = true;
                break;
            case Keys.Right:
                SetValueFromUser(_value + Step);
                e.Handled = true;
                break;
            case Keys.Home:
                SetValueFromUser(Minimum);
                e.Handled = true;
                break;
            case Keys.End:
                SetValueFromUser(Maximum);
                e.Handled = true;
                break;
        }
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _hovered = true;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hovered = false;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (!Enabled || e.Button != MouseButtons.Left) return;
        Focus();
        _dragging = true;
        Capture = true;
        UpdateFromMouseX(e.X);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragging)
        {
            UpdateFromMouseX(e.X);
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_dragging)
        {
            _dragging = false;
            Capture = false;
            Invalidate();
            DragCompleted?.Invoke(this, EventArgs.Empty);
        }
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        Invalidate();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        Invalidate();
    }

    private int Dip(int px)
    {
        float scale = DeviceDpi > 0 ? DeviceDpi / 96f : UIUtils.ScaleFactor;
        if (!float.IsFinite(scale) || scale <= 0f) scale = 1f;
        return Math.Max(1, (int)Math.Round(px * scale));
    }

    private Rectangle GetTrackRect()
    {
        int valueWidth = Dip(66);
        int padLeft = Dip(8);
        int padRight = Dip(10);
        int trackW = Math.Max(Dip(40), Width - valueWidth - padLeft - padRight);
        int trackH = Math.Max(3, Dip(4));
        int trackY = (Height - trackH) / 2;
        return new Rectangle(padLeft, trackY, trackW, trackH);
    }

    private void UpdateFromMouseX(int mouseX)
    {
        Rectangle track = GetTrackRect();
        double ratio = track.Width > 0 ? Math.Clamp((double)(mouseX - track.Left) / track.Width, 0.0, 1.0) : 0.0;
        int raw = Minimum + (int)Math.Round(ratio * (Maximum - Minimum));
        SetValueFromUser(raw);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        Rectangle track = GetTrackRect();
        double ratio = Maximum > Minimum
            ? Math.Clamp((double)(_value - Minimum) / (Maximum - Minimum), 0.0, 1.0)
            : 0.0;
        int fillW = (int)Math.Round(track.Width * ratio);

        using (var bgBrush = new SolidBrush(UIColors.Separator))
            g.FillRectangle(bgBrush, track);

        Color activeColor = Enabled
            ? ((_hovered || _dragging || Focused) ? UIColors.PrimaryHover : UIColors.Primary)
            : UIColors.TextDisabled;

        if (fillW > 0)
        {
            using var activeBrush = new SolidBrush(activeColor);
            g.FillRectangle(activeBrush, track.Left, track.Top, fillW, track.Height);
        }

        int radius = Math.Max(5, Dip(6));
        int thumbX = track.Left + fillW;
        int thumbY = track.Top + track.Height / 2;

        using (var haloBrush = new SolidBrush(BackColor))
            g.FillEllipse(haloBrush, thumbX - radius - 2, thumbY - radius - 2, (radius + 2) * 2, (radius + 2) * 2);

        using (var thumbBrush = new SolidBrush(activeColor))
            g.FillEllipse(thumbBrush, thumbX - radius, thumbY - radius, radius * 2, radius * 2);

        int valueWidth = Dip(66);
        var valueRect = new Rectangle(Math.Max(0, Width - valueWidth), 0, valueWidth, Height);
        Color textColor = Enabled ? UIColors.TextMain : UIColors.TextDisabled;
        TextRenderer.DrawText(
            g,
            _formatter(_value),
            UIFonts.Regular(9F),
            valueRect,
            textColor,
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
    }
}
