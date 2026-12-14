using System;
using System.Drawing;
using System.Windows.Forms;
using LiteMonitor.src.Core;
using LiteMonitor.src.UI.Controls;

namespace LiteMonitor.UI.Controls;

/// <summary>
/// 侧边导航栏分组标题，支持静态标题或可折叠高级分组开关。
/// </summary>
public sealed class LiteNavSectionHeader : Control, IThemeRefreshable
{
    private readonly bool _collapsible;
    private readonly bool _isFirst;
    private bool _isExpanded;
    private bool _hovered;

    public bool IsCollapsible => _collapsible;
    public bool IsExpanded => _isExpanded;

    public event EventHandler? ExpandedChanged;

    public LiteNavSectionHeader(string text, bool collapsible = false, bool expanded = true, bool first = false)
    {
        Text = text;
        _collapsible = collapsible;
        _isExpanded = expanded;
        _isFirst = first;

        SetStyle(
            ControlStyles.UserPaint |
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw,
            true);

        Size = new Size(UIUtils.S(146), UIUtils.S(24));
        Margin = first ? UIUtils.S(new Padding(5, 2, 5, 2)) : UIUtils.S(new Padding(5, 8, 5, 2));
        BackColor = UIColors.SidebarBg;
        ForeColor = UIColors.TextSub;
        Cursor = collapsible ? Cursors.Hand : Cursors.Default;
    }

    public void SetExpanded(bool expanded, bool raiseEvent = false)
    {
        if (!_collapsible || _isExpanded == expanded) return;
        _isExpanded = expanded;
        Invalidate();
        if (raiseEvent) ExpandedChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ApplyTheme()
    {
        BackColor = UIColors.SidebarBg;
        ForeColor = UIColors.TextSub;
        Invalidate();
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        if (_collapsible)
        {
            _hovered = true;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hovered)
        {
            _hovered = false;
            Invalidate();
        }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (_collapsible && e.Button == MouseButtons.Left)
        {
            SetExpanded(!_isExpanded, raiseEvent: true);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Color bg = (_collapsible && _hovered) ? UIColors.NavHover : UIColors.SidebarBg;
        using (var brush = new SolidBrush(bg))
            e.Graphics.FillRectangle(brush, ClientRectangle);

        if (!_isFirst)
        {
            using var sep = new Pen(UIColors.Separator);
            e.Graphics.DrawLine(sep, UIUtils.S(10), 0, Math.Max(UIUtils.S(10), Width - UIUtils.S(10)), 0);
        }

        string label = _collapsible ? (_isExpanded ? "▾ " : "▸ ") + Text : Text;
        var rect = new Rectangle(UIUtils.S(10), UIUtils.S(2), Math.Max(0, Width - UIUtils.S(16)), Math.Max(0, Height - UIUtils.S(2)));
        TextRenderer.DrawText(
            e.Graphics,
            label,
            UIFonts.Bold(8.5F),
            rect,
            UIColors.TextSub,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}
