using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.Core.Simulator;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Config;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;
using BetterGenshinImpact.GameTask.AutoHoeing.Services;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Exceptions;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vanara.PInvoke;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing;

internal sealed record ArtifactsGroupPurchasingRouteResult(bool Completed, bool Retryable = false, string? Reason = null);

internal interface IArtifactsGroupPurchasingGame
{
    Task<int?> ObserveSeatAsync(CancellationToken ct);
    Task<int?> ObserveHostPlayerCountAsync(CancellationToken ct);
    Task<bool> PrepareTeamAsync(string? partyName, CancellationToken ct);
    void SwitchToAvatarIfPresent(string avatarName, CancellationToken ct);
    Task AcceptMembersAsync(IReadOnlyList<string> waitingUids, CancellationToken ct);
    Task<bool> JoinAsync(CancellationToken ct);
    Task<bool?> VerifyHostAsync(CancellationToken ct);
    Task<bool?> IsAtAsync(ArtifactsGroupPurchasingPoint point, CancellationToken ct);
    Task<bool> OpenHandbookForRestAsync(CancellationToken ct);
    Task<ArtifactsGroupPurchasingRewards> ReadRewardsAsync(CancellationToken ct);
    Task<ArtifactsGroupPurchasingRouteResult> RunRouteAsync(string path, bool collect, bool verifyHandoff, CancellationToken ct);
    Task<bool> LeaveAsync(CancellationToken ct);
}

/// <summary>原生游戏操作适配。没有锄地 CoordinatorClient，就不会进入锄地的组队同步、战斗同步和统计。</summary>
internal sealed class ArtifactsGroupPurchasingGame : IArtifactsGroupPurchasingGame, IDisposable
{
    private readonly ArtifactsGroupPurchasingContext _context;
    private readonly PathingPartyConfig? _partyConfig;
    private readonly string _recognitionPath;
    private readonly AutoPartyTask _party = new();
    private readonly AnomalyDetector _anomaly = new();
    private readonly NavigationInstance _navigation = new();
    private readonly Dictionary<int, RecognitionObject> _seatTemplates = new();
    private readonly TemplatePickupService? _pickup;
    private readonly ArtifactsGroupPurchasingPickupSettings _pickupSettings;
    private readonly RecognitionObject? _pickupIcon;
    private readonly RecognitionObject? _scrollIcon;
    private readonly bool _pickupReady;

    public ArtifactsGroupPurchasingGame(ArtifactsGroupPurchasingContext context, ArtifactsGroupPurchasingRoutes routes,
        PathingPartyConfig? partyConfig, ArtifactsGroupPurchasingPickupSettings pickupSettings)
    {
        _context = context;
        _partyConfig = partyConfig;
        _pickupSettings = pickupSettings;
        var recognitionPath = _recognitionPath = Path.Combine(routes.AssetsDirectory, "RecognitionObject");
        // 原 JS 的 0P~4P 小地图旁本机席位图标；没有匹配时是未知，不用连接顺序猜测。
        var scale = TaskContext.Instance().SystemInfo.AssetScale; // CaptureToRectArea 已将更高分辨率缩为 1080P
        try
        {
            LoadSeatTemplates(_seatTemplates, recognitionPath, scale);
            try { _anomaly.LoadTemplates(recognitionPath); }
            catch (Exception ex) { Logger.LogWarning(ex, "[狗粮团购] 异常识别模板读取失败，仍使用原生界面恢复：{Path}", recognitionPath); }
            if (context.IsHost)
            {
                // 团购包没有锄地的 targetItems/其他 结构。用现有全模板模式，按原 JS 的 targetItems 递归读取调查及材料。
                _pickup = new TemplatePickupService();
                var iconPath = Path.Combine(routes.AssetsDirectory, "F_Dialogue.png");
                try
                {
                    _pickupIcon = LoadTemplate(iconPath, 1102, 335, 34, 400, .95);
                    _scrollIcon = LoadTemplate(Path.Combine(routes.AssetsDirectory, "拾取滚轮.png"), 1017, 496, 512, 85, .8);
                    _pickup.LoadTemplates(routes.AssetsDirectory, "狗粮和怪物材料");
                    foreach (var item in _pickup.TargetItems) item.Ro.Threshold = _pickupSettings.MatchThreshold;
                    _pickupReady = _pickupIcon is not null && _scrollIcon is not null
                        && new[] { "调查", "冒险家", "幸运儿", "游医" }.All(name => _pickup.TargetItems.Any(item => item.ItemName == name));
                }
                catch (Exception ex) { Logger.LogWarning(ex, "[狗粮团购] 拾取模板读取失败：{Path}", routes.AssetsDirectory); }
                if (!_pickupReady)
                    Logger.LogWarning("[狗粮团购] 拾取所需资源不完整：{Icon}、{Scroll} 或 {Items}，仍继续可执行的交互和路线",
                        iconPath, Path.Combine(routes.AssetsDirectory, "拾取滚轮.png"), Path.Combine(routes.AssetsDirectory, "targetItems"));
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    // 识别暂不可用时交回原来的“未知”分支，不能按退队、失位或整轮失败处理。
    // 交接点已经传送过，先在原地重新取帧。明确的 false 也是真实观察结果。
    internal static async Task<T?> ObserveAsync<T>(Func<Task<T?>> read, ILogger logger, CancellationToken ct,
        int attempts = 1, Func<int, CancellationToken, Task>? delay = null) where T : struct
    {
        delay ??= Task.Delay;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (attempt > 0) await delay(500, ct);
            ct.ThrowIfCancellationRequested();
            try
            {
                var observed = await read();
                ct.ThrowIfCancellationRequested();
                if (observed.HasValue) return observed;
            }
            catch (Exception ex) when (ex is RetryException or MapPositionNotRecognizedException)
            {
                ct.ThrowIfCancellationRequested();
                logger.LogDebug(ex, "[狗粮团购] 当前画面暂无法确认，等待重新识别");
            }
        }
        return null;
    }

    public Task<int?> ObserveSeatAsync(CancellationToken ct) => ObserveAsync(() => ReadStableSeatAsync(ct), Logger, ct);

    private async Task<int?> ReadStableSeatAsync(CancellationToken ct)
    {
        await _party.WaitForResourceUpdateAsync(ct);
        using (var frame = CaptureToRectArea())
        {
            if (!Bv.IsInMainUi(frame))
            {
                if (Bv.ClickIfInReviveModal(frame, ct)) await Delay(1500, ct);
                else await new ReturnMainUiTask().Start(ct, token => _party.WaitForResourceUpdateAsync(token));
                await Delay(300, ct);
            }
        }
        var seat = ReadSeat();
        if (seat is null) return null;
        await Delay(500, ct);
        // 两张稳定主界面上的同一图标，避免把加载中间帧误报为真实退队。
        return ReadSeat() == seat ? seat : null;
    }

    public async Task<int?> ObserveHostPlayerCountAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var count = ReadHostPlayerCount();
            if (count is null) return null;
            await Delay(500, ct);
            return ReadHostPlayerCount() == count ? count : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OperationCanceledException)
        {
            Logger.LogDebug(ex, "[狗粮团购] 未能确认主号画面中的联机人数");
            return null;
        }
    }

    private static int? ReadHostPlayerCount()
    {
        using var frame = CaptureToRectArea();
        if (!Bv.IsInMainUi(frame)) return null;
        var status = PartyAvatarSideIndexHelper.DetectedMultiGameStatus(frame,
            logger: Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, applyAuthoritativeCrossValidation: false);
        return !status.IsInMultiGame || status.IsHost ? status.PlayerCount : null;
    }

    internal static async Task<bool?> ObserveSoloAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (TaskContext.Instance().Runtime is not { } runtime) return null;
        var templates = new Dictionary<int, RecognitionObject>();
        try
        {
            if (!CaptureAvailable()) return null;
            LoadSeatTemplates(templates, Path.Combine(AutoArtifactsGroupPurchasingTask.AssetsDirectory, "RecognitionObject"),
                TaskContext.Instance().SystemInfo.AssetScale);
            var first = SampleHud();
            if (first.Seat is null) return null;
            await Task.Delay(500, ct).ConfigureAwait(false);
            var second = SampleHud();
            ct.ThrowIfCancellationRequested();
            return CaptureAvailable() ? ConfirmSolo(first, second) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            Logger.LogDebug(ex, "[狗粮团购] 当前无法通过 HUD 确认是否已回单人");
            return null;
        }
        finally
        {
            foreach (var template in templates.Values) DisposeTemplate(template);
        }

        bool CaptureAvailable() => ReferenceEquals(runtime, TaskContext.Instance().Runtime) && !runtime.StopRequested
            && runtime.Capture.IsCapturing && runtime.Window.IsAlive && !runtime.Window.IsMinimized;

        (int? Seat, long? FrameIdentity) SampleHud()
        {
            ct.ThrowIfCancellationRequested();
            if (!CaptureAvailable()) return default;
            // 直接观察已绑定的截图。常规截图和 Delay 的失败恢复可能激活窗口或操作界面。
            using var captured = runtime.Capture.Capture();
            if (captured is null || captured.Frame.Empty() || !CaptureAvailable()) return default;
            using var content = new CaptureContent(captured.Frame, 0, 0);
            return (ReadSeat(content.CaptureRectArea, templates), captured.FrameIdentity);
        }
    }

    internal static bool? ConfirmSolo((int? Seat, long? FrameIdentity) first, (int? Seat, long? FrameIdentity) second)
    {
        if (first.Seat is not (>= 0 and <= 4) || first.Seat != second.Seat
            || (first.FrameIdentity is { } frameIdentity && second.FrameIdentity == frameIdentity)) return null;
        return first.Seat == 0;
    }

    private int? ReadSeat()
    {
        using var frame = CaptureToRectArea();
        return ReadSeat(frame, _seatTemplates);
    }

    private static int? ReadSeat(ImageRegion frame, Dictionary<int, RecognitionObject> templates)
    {
        if (!Bv.IsInMainUi(frame)) return null;
        int? seat = null;
        foreach (var (number, template) in templates)
        {
            using var found = frame.Find(template);
            if (!found.IsExist()) continue;
            if (seat.HasValue) return null;
            seat = number;
        }
        return seat;
    }

    private static void LoadSeatTemplates(Dictionary<int, RecognitionObject> templates, string recognitionPath, double scale)
    {
        for (var seat = 0; seat <= 4; seat++)
        {
            var path = Path.Combine(recognitionPath, $"{seat}P.png");
            using var original = Cv2.ImRead(path, ImreadModes.Color);
            if (original.Empty()) throw new InvalidDataException($"无法读取团购席位模板：{path}");
            var mat = new Mat();
            try
            {
                Cv2.Resize(original, mat, new Size(Math.Max(1, (int)Math.Round(original.Width * scale)),
                    Math.Max(1, (int)Math.Round(original.Height * scale))));
                var template = RecognitionObject.TemplateMatch(mat, 200 * scale, 10 * scale, 400 * scale, 70 * scale);
                template.Threshold = .95;
                templates.Add(seat, template);
            }
            catch
            {
                mat.Dispose();
                throw;
            }
        }
    }

    public async Task<bool> PrepareTeamAsync(string? partyName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(partyName))
            partyName = _partyConfig is { Enabled: true } ? _partyConfig.PartyName : null;
        if (string.IsNullOrWhiteSpace(partyName)) return true;

        var visitStatue = _partyConfig is { Enabled: true, IsVisitStatueBeforeSwitchParty: true };
        try
        {
            if (visitStatue)
                await new TpTask(ct).TpToStatueOfTheSeven(requireLoadingScreen: true);
            bool switched;
            try { switched = await new SwitchPartyTask().Start(partyName, ct); }
            catch (PartySetupFailedException) when (!visitStatue)
            {
                await new TpTask(ct).TpToStatueOfTheSeven(requireLoadingScreen: true);
                switched = await new SwitchPartyTask().Start(partyName, ct);
            }
            if (switched) RunnerContext.Instance.PartyName = partyName;
            RunnerContext.Instance.ClearCombatScenes();
            return switched;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "[狗粮团购] 切换队伍 {Party} 失败，保留当前队伍", partyName);
            return false;
        }
    }

    public void SwitchToAvatarIfPresent(string avatarName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            using var frame = CaptureToRectArea();
            if (!Bv.IsInMainUi(frame)) return;

            // 识别当前出战位，避免读取全局战斗配置里的固定队伍名单。
            using var combatScenes = new CombatScenes();
            combatScenes.InitializeTeam(frame, new AutoFightConfig());
            ct.ThrowIfCancellationRequested();
            var name = DefaultAutoFightConfig.CombatAvatarAliasToNameMap.GetValueOrDefault(avatarName, avatarName);
            if (!combatScenes.CheckTeamInitialized() || combatScenes.SelectAvatar(name) is not { } avatar)
            {
                Logger.LogInformation("[狗粮团购] 当前队伍未识别到 {Avatar}，保留当前角色", name);
                return;
            }

            combatScenes.BeforeTask(ct);
            avatar.Switch();
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "[狗粮团购] 主号识别队伍或切换角色 {Avatar} 时出错，继续采集", avatarName);
        }
    }

    public Task AcceptMembersAsync(IReadOnlyList<string> waitingUids, CancellationToken ct)
        => _party.AcceptGroupPurchasingMemberAsync(_context.MemberNames, waitingUids, ct);

    public async Task<bool> JoinAsync(CancellationToken ct)
    {
        using var inputScope = InputHub.BeginOperation(ct);
        var joined = await _party.JoinHostWorldAsync(_context.HostUid, ct);
        RunnerContext.Instance.ClearCombatScenes();
        return joined;
    }

    public Task<bool?> VerifyHostAsync(CancellationToken ct)
        => ObserveAsync(() => _party.VerifyGroupPurchasingHostAsync(_context.HostUid, _context.MemberNames, ct), Logger, ct);

    public async Task<bool> LeaveAsync(CancellationToken ct)
    {
        var left = await _party.LeaveWorldAsync(ct);
        RunnerContext.Instance.ClearCombatScenes();
        return left && await ObserveSeatAsync(ct) == 0;
    }

    public Task<bool?> IsAtAsync(ArtifactsGroupPurchasingPoint point, CancellationToken ct)
        => ObserveAsync(() => Task.FromResult(ObservePosition(point, "Teyvat",
            TaskContext.Instance().Config.PathingConditionConfig.MapMatchingMethod, ct)), Logger, ct);

    public async Task<bool> OpenHandbookForRestAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            using (var frame = CaptureToRectArea())
            {
                if (!Bv.IsInMainUi(frame)) return false;
            }
            InputHub.Foreground.SimulateAction(GIActions.OpenAdventurerHandbook);
            await Delay(700, ct);
            using var opened = CaptureToRectArea();
            return !Bv.IsInMainUi(opened);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OperationCanceledException)
        {
            Logger.LogDebug(ex, "[狗粮团购] 未能打开冒险之证，继续普通占位");
            return false;
        }
    }

    public async Task<ArtifactsGroupPurchasingRewards> ReadRewardsAsync(CancellationToken ct)
    {
        try
        {
            return await new ArtifactsGroupPurchasingRewardReader(_recognitionPath).ReadAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "[狗粮团购] 未能读取背包收益");
            return default;
        }
    }

    private bool? ObservePosition(ArtifactsGroupPurchasingPoint point, string mapName, string matchingMethod, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var frame = CaptureToRectArea();
        if (!Bv.IsInMainUi(frame)) return null;
        var map = MapManager.GetMap(mapName, matchingMethod);
        var imagePosition = _navigation.GetPositionStable(frame, mapName, matchingMethod);
        if (imagePosition == default) return null;
        var position = map.ConvertImageCoordinatesToGenshinMapCoordinates(imagePosition);
        if (position is not { } current || !double.IsFinite(current.X) || !double.IsFinite(current.Y)) return null;
        return point.IsNear(current.X, current.Y);
    }

    public async Task<ArtifactsGroupPurchasingRouteResult> RunRouteAsync(string path, bool collect, bool verifyHandoff, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        PathingTask task;
        try
        {
            // 原脚本 pathingScript.runFile 也是直接读文件并 BuildFromJson；保留其 combat_script、传送、分层地图等原数据。
            task = PathingTask.BuildFromJson(File.ReadAllText(path));
            task.FileName = Path.GetFileName(path);
            task.FullPath = path;
            if (task.Positions.Count == 0) return new(false, Reason: $"路线没有点位：{path}");
            if (string.IsNullOrEmpty(task.Info.MapMatchMethod))
                task.Info.MapMatchMethod = TaskContext.Instance().Config.PathingConditionConfig.MapMatchingMethod;
            if (verifyHandoff && (task.Positions.Count != 1 || task.Positions[0].Type != "teleport"))
                return new(false, Reason: $"交接路线不是当前包约定的真实传送点：{path}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new(false, Reason: $"读取路线失败 {path}：{ex.Message}");
        }

        using var routeProgress = ArtifactsGroupPurchasingRouteProgress.Begin(path, ct);
        using var inputScope = InputHub.BeginOperation(ct);
        PathingPartyConfig partyConfig;
        try
        {
            // 每次路线入口重新识别队伍，尤其在小号分段退队后不能沿用满员时的角色缓存。
            RunnerContext.Instance.ClearCombatScenes();
            await new ReturnMainUiTask().Start(ct, token => _party.WaitForResourceUpdateAsync(token));
            PathingConditionConfig.GetCountryName(path);
            partyConfig = (_partyConfig ?? PathingPartyConfig.BuildDefault()).CloneForSoloTask();
            partyConfig.AutoPickEnabled = false;
            partyConfig.EnablePickupTargetCount = false;
            partyConfig.DisableAutoFetchDispatch = true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OperationCanceledException)
        {
            return new(false, true, $"路线准备失败：{ex.Message}");
        }
        using var auxiliary = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var anomalyTask = Task.Run(async () =>
        {
            using var recoveryInput = InputHub.BeginOperation(auxiliary.Token);
            await _anomaly.RunDetectionLoop(() => !auxiliary.IsCancellationRequested, auxiliary.Token);
        }, auxiliary.Token);
        try
        {
            Logger.LogInformation("[狗粮团购] 执行原生路线 {File}", path);
            // PathExecutor 内部按传送点分段；整个 JSON 的 SuccessEnd 可能在前段重试失败、末段完成时置 true。
            // 团购按同样的传送边界分别检查实际执行结果，不因一个段失败跳过后面可独立传送的段，也不重跑已完成采集。
            var segments = SplitAtTeleports(task);
            var failures = new List<string>();
            for (var index = 0; index < segments.Count; index++)
            {
                if (index > 0) await Delay(1000, ct);
                var segment = segments[index];
                using var pickupStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                Task? pickupTask = null;
                TaskCompletionSource? firstScan = null;
                // 传送、队伍识别都通过后才允许按 F。上一段的拾取在下一段准备前停止。
                void BeginCollection()
                {
                    if (_pickupIcon is null || _pickup is not { TargetItems.Count: > 0 }) return;
                    firstScan = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    pickupTask = Task.Run(() => RunCollectionLoopAsync(firstScan, pickupStop.Token), pickupStop.Token);
                }
                try
                {
                    var executor = new PathExecutor(ct)
                    {
                        PartyConfig = partyConfig,
                        Collection = collect ? new PathExecutor.SinglePassCollection(BeginCollection) : null
                    };
                    await executor.Pathing(segment);
                    ct.ThrowIfCancellationRequested();
                    // SuccessEnd 也可能是提前结束。至少确认该段实际启动并进入末点；交接另有真实坐标复验。
                    if (!executor.SuccessEnd || executor.SkipRouteRequested || executor.CurWaypoints.Item2 is null
                        || executor.CurWaypoint.Item2 is null || executor.CurWaypoint.Item1 != segment.Positions.Count - 1
                        || executor.Collection is { Started: false })
                        failures.Add($"第 {index + 1} 段未确认正常结束");
                    else if (firstScan != null && !await ConfirmFirstScanAsync(firstScan.Task, ct))
                        failures.Add($"第 {index + 1} 段未确认完成首次拾取扫描");
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
                {
                    failures.Add($"第 {index + 1} 段：{ex.Message}");
                    if (collect && ex is RetryException { Message: "回血完成后重试路线-1" or "回血完成后重试路线-2" })
                        Logger.LogWarning(ex, "[狗粮团购] 路线 {File} 第 {Segment} 段因回神像中断。回血已完成；为避免重复采集，本段不重跑，记为未完整采集，继续后续可独立执行的段。", path, index + 1);
                    else
                        Logger.LogWarning(ex, "[狗粮团购] 路线 {File} 第 {Segment} 段失败，继续可独立的段", path, index + 1);
                }
                finally
                {
                    pickupStop.Cancel();
                    if (pickupTask != null)
                    {
                        try { await pickupTask; }
                        catch (OperationCanceledException) when (pickupStop.IsCancellationRequested) { }
                        catch (Exception ex) { failures.Add($"第 {index + 1} 段拾取异常：{ex.Message}"); }
                    }
                }
            }
            if (failures.Count > 0) return new(false, !collect, string.Join("；", failures));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            Logger.LogWarning(ex, "[狗粮团购] 路线执行失败：{File}", path);
            return new(false, !collect, ex.Message);
        }
        finally
        {
            auxiliary.Cancel();
            try { await anomalyTask; }
            catch (OperationCanceledException) when (auxiliary.IsCancellationRequested) { }
            catch (Exception ex) { Logger.LogWarning(ex, "[狗粮团购] 路线伴随任务异常"); }
        }
        if (verifyHandoff)
        {
            await Delay(500, ct);
            var point = task.Positions[^1];
            var target = new ArtifactsGroupPurchasingPoint(point.X, point.Y);
            try
            {
                var reached = await ObserveAsync(() => Task.FromResult(ObservePosition(target, task.Info.MapName,
                    task.Info.MapMatchMethod, ct)), Logger, ct, attempts: 5);
                if (reached != true) return new(false, true, "交接点实际位置未确认");
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
            {
                return new(false, Reason: $"交接点位置校验失败：{ex.Message}");
            }
        }
        // 备选 1P 的专用交互模板也不能以任意普通狗粮模板替代。
        var region = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(path)));
        var requiredMaterial = region switch { "茶叶" => "沉玉仙茗", "风息花" => "风息花", _ => null };
        var missingMaterial = requiredMaterial != null && _pickup?.TargetItems.Any(item => item.ItemName == requiredMaterial) != true;
        return collect && (!_pickupReady || missingMaterial)
            ? new(false, Reason: $"路线已执行，但必要拾取模板不完整{(missingMaterial ? $"：{requiredMaterial}" : "")}")
            : new(true);
    }

    private static IReadOnlyList<PathingTask> SplitAtTeleports(PathingTask task)
    {
        var segments = new List<PathingTask>();
        var current = new List<Waypoint>();
        foreach (var point in task.Positions)
        {
            if (point.Type == "teleport" && current.Count > 0)
            {
                AddSegment(current);
                current = [];
            }
            current.Add(point);
        }
        if (current.Count > 0) AddSegment(current);
        return segments;

        void AddSegment(List<Waypoint> positions) => segments.Add(new PathingTask
        {
            FileName = task.FileName, FullPath = task.FullPath, Info = task.Info,
            Config = task.Config, FarmingInfo = task.FarmingInfo, LogicalRouteId = task.LogicalRouteId,
            Positions = positions
        });
    }

    private static RecognitionObject? LoadTemplate(string path, int x, int y, int width, int height, double threshold)
    {
        if (!File.Exists(path)) return null;
        var mat = Cv2.ImRead(path, ImreadModes.Color);
        if (mat.Empty()) { mat.Dispose(); return null; }
        var template = RecognitionObject.TemplateMatch(mat, x, y, width, height);
        template.Threshold = threshold;
        return template;
    }

    /// <summary>
    /// 复用原生模板拾取服务加载的物品模板和原生模板匹配/输入。团购自己的滚轮模板用来限制
    /// 何时可以滚动，避免在额外路线 set_time 等页面误滚；不修改原锄地的拾取循环。
    /// </summary>
    private async Task RunCollectionLoopAsync(TaskCompletionSource firstScan, CancellationToken ct)
    {
        using var collectionInput = InputHub.BeginOperation(ct);
        string? previousItem = null;
        int previousY = 0;
        var scrollStart = Environment.TickCount64;
        var loggedError = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // CaptureToRectArea 已按原生捕获链将高分辨率缩为 1080P，原团购 ROI 与模板无需再次缩放。
                using var screen = CaptureToRectArea();
                using var f = screen.Find(_pickupIcon!);
                using var scroll = _scrollIcon is null ? null : screen.Find(_scrollIcon);
                if ((!firstScan.Task.IsCompleted || f.IsExist() || scroll?.IsExist() == true) && !Bv.IsInMainUi(screen))
                {
                    await Task.Delay(100, ct);
                    continue;
                }
                if (f.IsExist())
                {
                    var center = f.Y + f.Height / 2;
                    var item = FindCollectionItem(screen, center);
                    if (item != null)
                    {
                        if (item == previousItem && Math.Abs(center - previousY) <= 20)
                        {
                            previousItem = null;
                            await Task.Delay(200, ct);
                            continue;
                        }
                        ct.ThrowIfCancellationRequested();
                        InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_F);
                        previousItem = item;
                        previousY = center;
                        await Task.Delay(_pickupSettings.InteractionDelayMs, ct); // 给游戏及截图响应时间
                        firstScan.TrySetResult();
                        continue;
                    }
                    previousItem = null;
                }
                var scanDelay = _pickupSettings.ScanDelayMs;
                if (scroll?.IsExist() == true)
                {
                    ct.ThrowIfCancellationRequested();
                    var down = (Environment.TickCount64 - scrollStart) % 1000 >= 450;
                    InputHub.Foreground.Mouse.VerticalScroll(down ? -1 : 1);
                    scanDelay = Math.Max(100, scanDelay); // 滚动后的选项要等游戏和截图跨帧更新。
                }
                loggedError = false;
                firstScan.TrySetResult();
                await Task.Delay(scanDelay, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                if (!loggedError) Logger.LogWarning(ex, "[狗粮团购] 拾取识别待恢复");
                loggedError = true;
                await Task.Delay(100, ct);
            }
        }
    }

    // 纯传送段可能在拾取循环得到调度前就已结束。只等首个有效画面，不要求一定有掉落。
    internal static async Task<bool> ConfirmFirstScanAsync(Task firstScan, CancellationToken ct, int timeoutMs = 2500)
    {
        ct.ThrowIfCancellationRequested();
        try { await firstScan.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), ct); }
        catch (TimeoutException) { ct.ThrowIfCancellationRequested(); return false; }
        ct.ThrowIfCancellationRequested();
        return true;
    }

    private string? FindCollectionItem(ImageRegion screen, int centerY)
    {
        foreach (var item in _pickup!.TargetItems)
        {
            var cnLen = Math.Min(item.ItemName.Count(c => c is >= '一' and <= '鿿'), 5);
            // 与原团购 targetItems 模板的相对 F 图标位置一致。
            var width = 12 + 28 * cnLen + 2;
            if (item.Ro.TemplateImageMat is not { } template || template.Width > width || template.Height > 30) continue;
            using var crop = screen.DeriveCrop(1219, centerY - 15, width, 30);
            using var match = crop.Find(item.Ro);
            if (match.IsExist()) return item.ItemName;
        }
        return null;
    }

    public void Dispose()
    {
        DisposeTemplate(_pickupIcon);
        DisposeTemplate(_scrollIcon);
        foreach (var template in _seatTemplates.Values) DisposeTemplate(template);
        if (_pickup != null)
        {
            foreach (var item in _pickup.TargetItems) DisposeTemplate(item.Ro);
        }
    }

    private static void DisposeTemplate(RecognitionObject? template)
    {
        template?.TemplateImageMat?.Dispose();
        template?.TemplateImageGreyMat?.Dispose();
    }
}
