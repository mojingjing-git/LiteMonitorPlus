using System.Threading;

namespace LiteMonitor.Rendering.Configuration;

/// <summary>
/// 窗口句柄代次的唯一真相源。
/// <para>唯一递增点为 <see cref="Advance"/>，由渲染迁移协调器在 <c>HandleCreated</c> 时驱动。</para>
/// <para>跨代次丢弃判据先于 <c>IsWindow</c> 判定，防止旧句柄销毁后数值被复用导致跨代次误操作。</para>
/// </summary>
public sealed class WindowHandleGeneration
{
    /// <summary>
    /// 进程内**唯一**实例。
    /// <para>【主审裁决 D-G】句柄代次必须**全进程唯一**：若 owner B（协调器）与 owner C（宿主）
    /// 各自 <c>new</c> 一个，两侧会读到**不同的代次** ⇒ 合同 §7.4 的跨代次丢弃判据
    /// （"代次先于 <c>IsWindow</c>"）失效，GPU 清理链与 live 捕获链会互相误判。</para>
    /// <para>因此唯一实例由**类型自身**持有，并落在 owner A 的本文件 ——
    /// <c>src/Rendering/Configuration/</c> 位于 UI 层与 Rendering 层**之下**，
    /// 两侧都只读消费它 ⇒ **不产生层次倒置**，也**不可能**出现第二份 holder。</para>
    /// <para>owner B 与 owner C **禁止**另行 <c>new WindowHandleGeneration()</c>；
    /// 测试如需隔离实例仍可自行 <c>new</c>（生产路径不得）。</para>
    /// </summary>
    public static WindowHandleGeneration Instance { get; } = new WindowHandleGeneration();

    private long _current = 1;

    /// <summary>当前句柄代次。初始为 1。</summary>
    public long Current => Interlocked.Read(ref _current);

    /// <summary>推进一代并返回新的代次。**唯一递增点**。</summary>
    public long Advance() => Interlocked.Increment(ref _current);

    /// <summary>给定代次是否就是当前代次。</summary>
    public bool IsCurrent(long generation) => generation == Current;

    /// <summary>
    /// 给定代次是否早于当前代次（已被取代）。为 true 时**禁止**对该代次的 HWND
    /// 执行任何 Win32 调用（合同 §7.4）。
    /// </summary>
    public bool IsOlder(long generation) => generation < Current;
}
