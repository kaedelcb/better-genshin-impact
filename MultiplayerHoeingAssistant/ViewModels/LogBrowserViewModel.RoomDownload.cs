using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Input;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public sealed partial class LogBrowserViewModel
{
    private CancellationTokenSource? _roomLogDownloadCts;
    private string? _roomLogCancellationReason;
    private bool _isRoomLogDownloadRunning;
    public bool IsRoomLogDownloadRunning
    {
        get => _isRoomLogDownloadRunning;
        private set
        {
            if (!SetProperty(ref _isRoomLogDownloadRunning, value)) return;
            OnPropertyChanged(nameof(CanUseSingleRemoteLogs));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool CanUseSingleRemoteLogs => !IsRoomLogDownloadRunning;
    /// <summary>是否有远程日志下载在进行（单个文件下载或整房间收集）；清理 remote_downloads 前须等它结束。</summary>
    public bool IsDownloadActive => IsRoomLogDownloadRunning || _download != null;
    private string _roomLogDownloadStatus = "";
    public string RoomLogDownloadStatus { get => _roomLogDownloadStatus; private set => SetProperty(ref _roomLogDownloadStatus, value); }
    private double _roomLogDownloadProgress;
    public double RoomLogDownloadProgress { get => _roomLogDownloadProgress; private set => SetProperty(ref _roomLogDownloadProgress, value); }
    private string _roomLogDownloadDirectory = "";
    public string RoomLogDownloadDirectory
    {
        get => _roomLogDownloadDirectory;
        private set
        {
            if (!SetProperty(ref _roomLogDownloadDirectory, value)) return;
            OnPropertyChanged(nameof(HasRoomLogDownloadDirectory));
            CommandManager.InvalidateRequerySuggested();
        }
    }
    public bool HasRoomLogDownloadDirectory => Directory.Exists(RoomLogDownloadDirectory);
    public RoomLogDownloadResult? LastRoomLogDownloadResult { get; private set; }

    public RelayCommand DownloadRoomTodayLogsCommand => new(async _ => await DownloadRoomTodayLogsAsync(),
        _ => !IsRoomLogDownloadRunning);
    public RelayCommand CancelRoomLogDownloadCommand => new(_ => CancelRoomLogDownload("已取消批量下载"),
        _ => IsRoomLogDownloadRunning);
    public RelayCommand OpenRoomLogDownloadFolderCommand => new(_ =>
    {
        try { Process.Start(new ProcessStartInfo(RoomLogDownloadDirectory) { UseShellExecute = true }); }
        catch (Exception ex) { RoomLogDownloadStatus = "打开日志目录失败：" + ex.Message; }
    }, _ => HasRoomLogDownloadDirectory);

    private void CancelRoomLogDownload(string reason)
    {
        if (_roomLogDownloadCts == null) return;
        _roomLogCancellationReason = reason;
        _roomLogDownloadCts.Cancel();
    }

    private void ResetRoomLogDownloadSource()
    {
        var reason = IsRoomLogDownloadRunning ? "日志房间已切换，已请求取消原房间的批量下载" : "";
        CancelRoomLogDownload(reason);
        // 旧任务仍在原目录收尾，回贴时用 CTS 引用区分新旧任务。
        _roomLogDownloadCts = null;
        IsRoomLogDownloadRunning = false;
        LastRoomLogDownloadResult = null;
        OnPropertyChanged(nameof(LastRoomLogDownloadResult));
        RoomLogDownloadDirectory = "";
        RoomLogDownloadProgress = 0;
        RoomLogDownloadStatus = reason;
    }

    private static string RemoteDownloadRoot(string serverUrl)
    {
        // 兼容旧地址格式；使用服务器全地址的摘要区分端口、协议和部署子路径。
        var serverKey = RoomServerAddress.TryNormalize(serverUrl, out var normalized) ? normalized : serverUrl.Trim();
        var label = Uri.TryCreate(serverKey, UriKind.Absolute, out var uri) ? SanitizeDirName(uri.Authority) : "未知";
        return Path.Combine(LogFileBrowser.AssistantLogDir, "remote_downloads", $"服务器-{label}-{DownloadDirectoryKey(serverKey)}");
    }

    private static string DownloadDirectoryKey(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..24];

    public async Task DownloadRoomTodayLogsAsync(string? offlineUid = null)
    {
        if (_disposed || IsRoomLogDownloadRunning) return;
        EnsureSignalRHooked();
        if (_pendingListRequestId != null || _download != null)
        { RoomLogDownloadStatus = "请等待当前列表请求或单文件下载结束，再收集全房间日志。"; return; }
        var client = LogClient;
        if (!LogRoomReady || client?.IsConnected != true)
        { RoomLogDownloadStatus = "当前日志房间尚未连接，无法收集全房间日志。"; return; }
        if (client.LogFileUnsupported)
        { RoomLogDownloadStatus = "当前服务端不支持远程日志下载（需新版服务端）。"; return; }

        var assisted = _assistedRoom;
        var ownRoomCode = _mainVm.RoomCode;
        var serverUrl = client.CurrentServerUrl;
        var roomName = assisted?.RoomCode ?? client.CurrentRoomCode;
        var date = DateTime.Today;
        var members = assisted != null
            ? assisted.PlayersSnapshot().Select(p => new RoomLogMember(p.PlayerUid, p.PlayerName, p.Online)).ToArray()
            : _mainVm.Members.Select(p => new RoomLogMember(p.PlayerUid, p.PlayerName, p.Online)).ToArray();
        members = members.Where(p => !string.IsNullOrWhiteSpace(p.Uid)).DistinctBy(p => p.Uid).ToArray();


        using var cts = new CancellationTokenSource();
        _roomLogDownloadCts = cts;
        _roomLogCancellationReason = null;
        LastRoomLogDownloadResult = null;
        OnPropertyChanged(nameof(LastRoomLogDownloadResult));
        RoomLogDownloadDirectory = "";
        RoomLogDownloadProgress = 0;
        IsRoomLogDownloadRunning = true;
        RoomLogDownloadStatus = $"正在收集 {date:yyyy-MM-dd} 的全房间日志，共 {members.Length} 位成员…";
        bool IsCurrentDownload() => !_disposed && ReferenceEquals(_roomLogDownloadCts, cts);
        PropertyChangedEventHandler roomChanged = (_, e) =>
        {
            if (assisted == null && IsCurrentDownload()
                && (e.PropertyName is nameof(MainViewModel.RoomCode) or nameof(MainViewModel.IsConnected) or nameof(MainViewModel.IsStandaloneMode)))
                if (_mainVm.RoomCode != ownRoomCode || !client.IsConnected
                    || !RoomServerAddress.Same(serverUrl, LogRoomServerUrl) || !IsCurrentLogSource(client))
                    CancelRoomLogDownload("本房间或连接已切换，批量下载已取消");
        };
        _mainVm.PropertyChanged += roomChanged;
        try
        {
            await RefreshBackupsAsync();
            if (!IsCurrentDownload() || !IsCurrentLogSource(client)) return;
            cts.Token.ThrowIfCancellationRequested();
            members = IncludeBackups(members, CurrentBackups, date);
            if (offlineUid != null)
            {
                members = members.Where(m => m.Uid == offlineUid && m.Backup?.Version.Length > 0).ToArray();
                if (members.Length == 0) { RoomLogDownloadStatus = "该成员今天未备份或备份不可用"; return; }
                members[0] = members[0] with { Online = false };
            }
            var hosts = offlineUid == null ? CurrentLaunchers : null;
            if (members.Length == 0 && hosts?.Devices.Length is not > 0) { RoomLogDownloadStatus = _launcherListError ?? "当前房间没有可识别的成员或启动器。"; return; }
            var progress = new Progress<RoomLogDownloadProgress>(value =>
            {
                if (!IsCurrentDownload()) return;
                RoomLogDownloadProgress = value.Fraction;
                RoomLogDownloadStatus = value.Message;
            });
            var result = await new RoomLogDownloadService(client).DownloadAsync(roomName, members, date,
                RemoteDownloadRoot(serverUrl), progress, cts.Token, hosts, offlineUid == null ? _launcherListError : null);
            if (!IsCurrentDownload()) return;
            LastRoomLogDownloadResult = result;
            OnPropertyChanged(nameof(LastRoomLogDownloadResult));
            RoomLogDownloadDirectory = result.OutputDirectory;
            var files = result.Members.Sum(member => member.BgiFiles + member.AssistantFiles) + result.LauncherFiles;
            if (hosts?.Devices.Length > 0 && files > 0 && !result.Cancelled && offlineUid == null)
            {
                var zip = result.OutputDirectory + ".zip";
                try
                {
                    await Task.Run(() => System.IO.Compression.ZipFile.CreateFromDirectory(result.OutputDirectory, zip + ".part"), cts.Token);
                    cts.Token.ThrowIfCancellationRequested();
                    File.Move(zip + ".part", zip);
                }
                finally { if (File.Exists(zip + ".part")) File.Delete(zip + ".part"); }
            }
            var complete = result.Members.Count(member => member.Complete);
            var title = result.Cancelled ? (_roomLogCancellationReason ?? "批量下载已取消或连接中断") : offlineUid != null ? "成员备份收集结束" : "全房间日志收集结束";
            RoomLogDownloadStatus = $"{title}，已下载 {files} 个文件。" + (members.Length > 0 ? $"BGI 和助手均收齐 {complete}/{members.Length} 人。\n" : "")
                + string.Join("\n", result.Members.Select(member => $"{member.Name}：{member.Message}"))
                + string.Concat(result.LauncherMessages.Select(msg => "\n" + msg))
                + $"\n保存到 {result.OutputDirectory}（详见下载结果.txt）";
            if (File.Exists(result.OutputDirectory + ".zip")) RoomLogDownloadStatus += $"\n压缩包 {result.OutputDirectory}.zip";
            if (!result.Cancelled) RoomLogDownloadProgress = 1;
            if (!_disposed && files > 0) RefreshFiles();
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentDownload()) RoomLogDownloadStatus = _roomLogCancellationReason ?? "批量下载已取消";
        }
        catch (Exception ex)
        {
            if (IsCurrentDownload()) RoomLogDownloadStatus = "全房间日志收集失败：" + ex.Message;
        }
        finally
        {
            _mainVm.PropertyChanged -= roomChanged;
            if (ReferenceEquals(_roomLogDownloadCts, cts))
            {
                _roomLogDownloadCts = null;
                IsRoomLogDownloadRunning = false;
            }
        }
    }
}
