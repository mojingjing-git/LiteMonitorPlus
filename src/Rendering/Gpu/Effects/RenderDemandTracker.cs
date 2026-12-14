using System.Diagnostics;
using System.Numerics;

namespace LiteMonitor.Rendering.Gpu.Effects;

public readonly record struct RenderDemandDecision(
    bool ShouldRender,
    bool IsIdleSleeping,
    bool InDragBoost,
    Vector2 PointerPx,
    float PointerIntensity);

/// <summary>
/// 脏驱动自适应渲染需求调度器：
/// - 静止态非透传主题在首帧完成、数据无变化、悬停高光衰减完毕后进入 <c>IsIdleSleeping</c>，跳过全部 GPU 提交；
/// - 拖拽/移动窗体时激活短暂 180ms 高刷窗口（<c>InDragBoost</c>），确保液态玻璃拖拽零卡顿；
/// - 鼠标悬停/离开驱动平滑镜面高光渐变并在收敛后自动停止唤醒。
/// </summary>
public sealed class RenderDemandTracker
{
    private readonly Func<long> _timestampProvider;
    private readonly long _dragBoostTicks;
    private readonly double _pointerFadeInSeconds;
    private readonly double _pointerFadeOutSeconds;

    private bool _sceneDirty = true;
    private bool _visualDirty = true;
    private bool _windowMovedDirty;
    private long _dragBoostUntilTicks;
    private Vector2 _pointerPx;
    private bool _pointerHovered;
    private float _pointerIntensity;
    private long _lastPointerUpdateTicks;

    public RenderDemandTracker(
        Func<long>? timestampProvider = null,
        int dragBoostMilliseconds = 180,
        int pointerFadeInMilliseconds = 120,
        int pointerFadeOutMilliseconds = 240)
    {
        _timestampProvider = timestampProvider ?? Stopwatch.GetTimestamp;
        _dragBoostTicks = Math.Max(1, dragBoostMilliseconds) * Stopwatch.Frequency / 1000;
        _pointerFadeInSeconds = Math.Max(0.02, pointerFadeInMilliseconds / 1000.0);
        _pointerFadeOutSeconds = Math.Max(0.02, pointerFadeOutMilliseconds / 1000.0);
    }

    public bool IsIdleSleeping { get; private set; }

    public bool HasPendingDemand { get; private set; } = true;

    public void MarkSceneDirty()
    {
        _sceneDirty = true;
        HasPendingDemand = true;
        IsIdleSleeping = false;
    }

    public void MarkVisualDirty()
    {
        _visualDirty = true;
        HasPendingDemand = true;
        IsIdleSleeping = false;
    }

    public void MarkWindowMoved()
    {
        long now = _timestampProvider();
        _windowMovedDirty = true;
        _dragBoostUntilTicks = now + _dragBoostTicks;
        HasPendingDemand = true;
        IsIdleSleeping = false;
    }

    public void UpdatePointer(float xPx, float yPx, bool hovered)
    {
        long now = _timestampProvider();
        bool moved = MathF.Abs(_pointerPx.X - xPx) >= 0.5f || MathF.Abs(_pointerPx.Y - yPx) >= 0.5f;
        bool stateChanged = _pointerHovered != hovered;

        if (hovered)
        {
            _pointerPx = new Vector2(xPx, yPx);
        }
        _pointerHovered = hovered;

        if (_lastPointerUpdateTicks == 0)
        {
            _lastPointerUpdateTicks = now;
        }

        if (moved || stateChanged)
        {
            _visualDirty = true;
            HasPendingDemand = true;
            IsIdleSleeping = false;
        }
    }

    public RenderDemandDecision Evaluate(
        bool hasContinuousAnimation,
        bool isLiveCaptureActive,
        bool hasFirstFrame,
        bool pointerLightEnabled)
    {
        long now = _timestampProvider();
        bool pointerTransitioning = StepPointer(now, pointerLightEnabled);
        bool inDragBoost = _dragBoostUntilTicks > now;

        bool shouldRender =
            !hasFirstFrame ||
            _sceneDirty ||
            _visualDirty ||
            _windowMovedDirty ||
            pointerTransitioning ||
            inDragBoost ||
            isLiveCaptureActive ||
            hasContinuousAnimation;

        HasPendingDemand = shouldRender;
        IsIdleSleeping = !shouldRender;

        return new RenderDemandDecision(
            shouldRender,
            IsIdleSleeping,
            inDragBoost,
            _pointerPx,
            pointerLightEnabled ? _pointerIntensity : 0f);
    }

    public void ConsumeRendered()
    {
        _sceneDirty = false;
        _visualDirty = false;
        _windowMovedDirty = false;
    }

    public void Reset()
    {
        _sceneDirty = true;
        _visualDirty = true;
        _windowMovedDirty = false;
        _dragBoostUntilTicks = 0;
        _pointerHovered = false;
        _pointerIntensity = 0f;
        _lastPointerUpdateTicks = 0;
        IsIdleSleeping = false;
        HasPendingDemand = true;
    }

    private bool StepPointer(long now, bool pointerLightEnabled)
    {
        if (!pointerLightEnabled)
        {
            _pointerIntensity = 0f;
            _lastPointerUpdateTicks = now;
            return false;
        }

        if (_lastPointerUpdateTicks == 0)
        {
            _lastPointerUpdateTicks = now;
        }

        double dt = Math.Clamp((now - _lastPointerUpdateTicks) / (double)Stopwatch.Frequency, 0.0, 0.25);
        _lastPointerUpdateTicks = now;

        float target = _pointerHovered ? 1f : 0f;
        if (MathF.Abs(_pointerIntensity - target) < 0.004f)
        {
            _pointerIntensity = target;
            return false;
        }

        double duration = _pointerHovered ? _pointerFadeInSeconds : _pointerFadeOutSeconds;
        float step = (float)(dt / duration);
        _pointerIntensity = _pointerHovered
            ? MathF.Min(1f, _pointerIntensity + step)
            : MathF.Max(0f, _pointerIntensity - step);

        return MathF.Abs(_pointerIntensity - target) >= 0.004f;
    }
}
