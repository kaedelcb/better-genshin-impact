using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.Service.Execution;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing;

/// <summary>只包裹本轮输入。暂停时丢弃旧画面产生的按键，允许释放已按下的键。子操作沿用 InputHub 的取消和抬键所有权。</summary>
internal sealed class PurchaseInput(IInputChannel inner, Func<bool> allowed, ArtifactsGroupPurchasingPickupObservation? pickup = null)
    : IInputChannel, IKeyboardInput, IMouseInput
{
    internal static bool Paused => RunnerContext.Instance.IsSuspend || TaskControl.IsSuspendedByNetwork;

    internal static IDisposable Begin(CancellationToken ct, bool companion = false, ArtifactsGroupPurchasingPickupObservation? pickup = null)
    {
        var runtime = TaskContext.Instance().Runtime;
        var handle = runtime?.Window.Handle;
        var purchase = ExecutionScope.Current?.Purchase;
        bool Allowed()
        {
            ct.ThrowIfCancellationRequested();
            if (runtime == null || !ReferenceEquals(TaskContext.Instance().Runtime, runtime) || runtime.StopRequested
                || !runtime.Window.IsAlive || runtime.Window.Handle != handle)
            {
                purchase?.ObserveWindowLoss();
                purchase?.CheckWindow();
                throw new PurchaseEnvironmentLostException();
            }
            if (companion ? Paused : RunnerContext.Instance.IsSuspend) return false;
            // 同步按键处不能等待 UID 菜单操作。伴随输入即使继承复验上下文也不能借道。
            if (purchase?.Stopped == true) purchase.CheckWindow();
            return purchase?.Progress.CanSendInput(companion) != false;
        }
        var foreground = InputOperationScope.Unwrap(InputHub.Foreground);
        var background = InputOperationScope.Unwrap(InputHub.Background);
        var wrapped = new PurchaseInput(foreground, Allowed, pickup);
        return InputHub.BeginOperation(ct, wrapped, ReferenceEquals(foreground, background) ? wrapped : new PurchaseInput(background, Allowed, pickup));
    }

    // 拾取和异常恢复都从新一帧开始。不能把暂停前已经识别到的按钮排到继续后点击。
    internal static async Task WaitForObservationAsync(Func<bool> paused, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        while (paused()) await Task.Delay(100, ct);
        ct.ThrowIfCancellationRequested();
        ExecutionScope.Current?.Purchase?.CheckWindow();
    }

    public IKeyboardInput Keyboard => this;
    public IMouseInput Mouse => this;
    public bool IsKeyDown(User32.VK key) => inner.IsKeyDown(key);
    public void ReleaseAll() => inner.ReleaseAll();
    public IInputChannel Sleep(int ms) { inner.Sleep(ms); return this; }
    IKeyboardInput IKeyboardInput.Sleep(int ms) { inner.Keyboard.Sleep(ms); return this; }
    IMouseInput IMouseInput.Sleep(int ms) { inner.Mouse.Sleep(ms); return this; }
    public IInputChannel SimulateAction(GIActions action, KeyType type = KeyType.KeyPress)
    {
        if (type == KeyType.KeyUp || allowed()) inner.SimulateAction(action, type);
        return this;
    }
    public IKeyboardInput KeyDown(User32.VK key) { if (allowed()) inner.Keyboard.KeyDown(key); return this; }
    public IKeyboardInput KeyUp(User32.VK key) { inner.Keyboard.KeyUp(key); return this; }
    public IKeyboardInput KeyPress(User32.VK key)
    {
        if (!allowed()) return this;
        var interaction = key == User32.VK.VK_F ? pickup : null;
        interaction?.SendingInteraction();
        inner.Keyboard.KeyPress(key);
        interaction?.Sent();
        return this;
    }
    public IMouseInput MoveMouseBy(int dx, int dy) { if (allowed()) inner.Mouse.MoveMouseBy(dx, dy); return this; }
    public IMouseInput MoveMouseTo(double x, double y) { if (allowed()) inner.Mouse.MoveMouseTo(x, y); return this; }
    public IMouseInput LeftButtonDown() { if (allowed()) inner.Mouse.LeftButtonDown(); return this; }
    public IMouseInput LeftButtonUp() { inner.Mouse.LeftButtonUp(); return this; }
    public IMouseInput LeftButtonClick() { if (allowed()) inner.Mouse.LeftButtonClick(); return this; }
    public IMouseInput RightButtonDown() { if (allowed()) inner.Mouse.RightButtonDown(); return this; }
    public IMouseInput RightButtonUp() { inner.Mouse.RightButtonUp(); return this; }
    public IMouseInput RightButtonClick() { if (allowed()) inner.Mouse.RightButtonClick(); return this; }
    public IMouseInput MiddleButtonDown() { if (allowed()) inner.Mouse.MiddleButtonDown(); return this; }
    public IMouseInput MiddleButtonUp() { inner.Mouse.MiddleButtonUp(); return this; }
    public IMouseInput MiddleButtonClick() { if (allowed()) inner.Mouse.MiddleButtonClick(); return this; }
    public IMouseInput XButtonDown(int id) { if (allowed()) inner.Mouse.XButtonDown(id); return this; }
    public IMouseInput XButtonUp(int id) { inner.Mouse.XButtonUp(id); return this; }
    public IMouseInput XButtonClick(int id) { if (allowed()) inner.Mouse.XButtonClick(id); return this; }
    public IMouseInput VerticalScroll(int amount) { if (allowed()) inner.Mouse.VerticalScroll(amount); return this; }
}
