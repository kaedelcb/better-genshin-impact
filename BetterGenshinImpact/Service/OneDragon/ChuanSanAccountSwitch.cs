using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.Core.Script.Dependence;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoHoeing;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.Service.Execution;

namespace BetterGenshinImpact.Service.OneDragon;

// AccountSwitchStateMachine v1.2: 只使用脚本的识图资源，不执行脚本或读取账号图片。
// 每一步都从新画面判断；登录后返回实读 UID，由协调服决定是否绑定或放行。
internal sealed class ChuanSanAccountSwitch
{
    internal enum Screen { Unknown, Main, Menu, Logout, Login, Exit, Enter, Select, Credentials, Confirm, NoAccount }
    private readonly LimitedFile _files = new(Path.Combine(Global.UserRoot, "JsScript", "AccountSwitchStateMachine", "assets", "RecognitionObjects"));
    private readonly Dictionary<string, RecognitionObject> _templates = new(StringComparer.Ordinal);

    private RecognitionObject Template(string name)
    {
        if (_templates.TryGetValue(name, out var existing)) return existing;
        var image = _files.ReadImageMatSync(name + ".png");
        if (image.Empty()) { image.Dispose(); throw new InvalidOperationException("缺少换号识图资源：" + name); }
        return _templates[name] = RecognitionObject.TemplateMatch(image);
    }

    internal static Screen Detect(Func<string, bool> has)
    {
        if (has("Confirm")) return Screen.Confirm;
        if (has("Paimon")) return Screen.Main;
        if (has("PrepareToLogOut")) return Screen.Logout;
        if (has("Menu")) return Screen.Menu;
        var form = has("EnterAccountAndPassword");
        var phone = has("LoginByPhone");
        var forgot = has("ForgotPassword");
        if (form && (phone || forgot) || phone && forgot) return Screen.Credentials;
        if (has("Exit")) return Screen.Exit;
        if (has("SwitchAccount")) return Screen.Login;
        if (has("EnterGame") && has("LoginOther")) return Screen.Enter;
        if (has("SelectAccount")) return Screen.Select;
        if (!form && !phone && !forgot && has("Login")) return Screen.NoAccount;
        return Screen.Unknown;
    }

    internal string? Nickname { get; private set; }

    internal async Task<string> RunAsync(string? account, string? password, bool switchAccount, CancellationToken ct)
    {
        var runtime = TaskContext.Instance().Runtime ?? throw new InvalidOperationException("游戏窗口未绑定");
        var window = new PotWorldProbe(runtime);
        var handle = TaskContext.Instance().GameHandle;
        void Verify()
        {
            ct.ThrowIfCancellationRequested();
            ExecutionScope.Current!.ThrowIfStopped();
            if (!window.Current || handle == IntPtr.Zero || handle != TaskContext.Instance().GameHandle
                || SystemControl.GetForegroundWindowHandle() != handle)
                throw new InvalidOperationException("游戏窗口失焦或已切换，停止换号");
        }
        async Task<string> ReadUid()
        {
            Verify();
            if (await window.ObserveSoloAsync(ct) != true) throw new InvalidOperationException("尚未确认退出上一队伍");
            var read = await new OneDragonAccountCapability().ReadCurrentUidAsync(ct);
            Verify();
            var uid = read.ActualUid ?? throw new InvalidOperationException("未能复制游戏 UID");
            if (switchAccount)
            {
                try { Nickname = await new GameTask.AutoHoeing.Multiplayer.AutoPartyTask().ReadSoloNicknameAsync(ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { Nickname = null; }
                Verify();
            }
            return uid;
        }
        using var input = Core.Input.InputHub.BeginOperation(ct);
        try
        {
            Verify();
            if (!switchAccount) return await ReadUid();
            if (string.IsNullOrWhiteSpace(account) || string.IsNullOrEmpty(password))
                throw new InvalidOperationException("缺少登录账号或密码");
            var submitted = false;
            var visits = new Dictionary<Screen, int>();
            for (var step = 0; step < 20; step++)
            {
                Verify();
                using var frame = TaskControl.CaptureToRectArea();
                bool Has(string name) { using var match = frame.Find(Template(name)); return !match.IsEmpty(); }
                void Click(string name)
                {
                    using var match = frame.Find(Template(name));
                    if (match.IsEmpty()) throw new InvalidOperationException("未找到登录控件：" + name);
                    Verify();
                    match.Click();
                }
                var state = Bv.IsInMainUi(frame) ? Screen.Main : Detect(Has);
                if (state == Screen.Main && submitted) return await ReadUid();
                if (state == Screen.Confirm) throw new InvalidOperationException("登录需要人工确认");
                if (state == Screen.Unknown || submitted && state == Screen.Credentials)
                {
                    if (submitted && state == Screen.Credentials) throw new InvalidOperationException("账号未登录，请检查密码或验证页面");
                    await TaskControl.Delay(1000, ct);
                    continue;
                }
                visits[state] = visits.GetValueOrDefault(state) + 1;
                if (visits[state] > 5) throw new InvalidOperationException("登录画面未推进，请核对账号状态");
                Verify();
                switch (state)
                {
                    case Screen.Main:
                        if (await window.ObserveSoloAsync(ct) != true) throw new InvalidOperationException("仍在多人世界，未切号");
                        Verify();
                        GlobalMethod.KeyPress("VK_ESCAPE");
                        break;
                    case Screen.Menu: GameCaptureRegion.GameRegion1080PPosClick(50, 1025); break;
                    case Screen.Logout: Click("PrepareToLogOut"); break;
                    case Screen.Login:
                        if (submitted) GameCaptureRegion.GameRegion1080PPosClick(10, 10);
                        else Click("SwitchAccount");
                        break;
                    case Screen.Exit: Click("Exit"); break;
                    case Screen.Enter: Click(submitted ? "EnterGame" : "LoginOther"); break;
                    case Screen.Select: GameCaptureRegion.GameRegion1080PPosClick(957, 404); break;
                    case Screen.NoAccount: Click("Login"); break;
                    case Screen.Credentials:
                        if (Has("Agree")) { Click("Agree"); await TaskControl.Delay(500, ct); }
                        await EnterAsync("EnterAccount", account, Verify, ct);
                        await EnterAsync("EnterPassword", password, Verify, ct);
                        Verify();
                        using (var fresh = TaskControl.CaptureToRectArea())
                        using (var enter = fresh.Find(Template("EnterGame2")))
                        {
                            if (enter.IsEmpty()) throw new InvalidOperationException("未确认登录按钮");
                            Verify();
                            enter.Click();
                        }
                        submitted = true;
                        break;
                }
                await TaskControl.Delay(submitted ? 3000 : 800, ct);
            }
            throw new InvalidOperationException("登录未完成，请检查游戏界面");
        }
        finally
        {
            foreach (var template in _templates.Values)
            {
                template.TemplateImageMat?.Dispose();
                template.TemplateImageGreyMat?.Dispose();
            }
            _templates.Clear();
        }
    }

    private async Task EnterAsync(string name, string text, Action verify, CancellationToken ct)
    {
        verify();
        using var frame = TaskControl.CaptureToRectArea();
        using var match = frame.Find(Template(name));
        if (match.IsEmpty()) throw new InvalidOperationException("未确认账号或密码输入框");
        verify();
        match.Click();
        await TaskControl.Delay(150, ct);
        verify();
        GlobalMethod.InputText(text);
        await TaskControl.Delay(500, ct);
        verify();
        using var fresh = TaskControl.CaptureToRectArea();
        using var empty = fresh.Find(Template(name));
        if (!empty.IsEmpty()) throw new InvalidOperationException("输入未生效，未提交登录");
    }
}
