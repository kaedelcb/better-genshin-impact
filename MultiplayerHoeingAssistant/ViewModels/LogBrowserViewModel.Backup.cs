using System.IO;
using System.IO.Compression;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public sealed partial class LogBrowserViewModel
{
    private SignalRClient? _backupSource;
    private BackupList? _backups;
    private int _backupRequest;
    private bool _sendingBackup;
    internal bool LogPanelOpen { get; set; }
    private BackupList? CurrentBackups => _backupSource == LogClient && LogRoomReady ? _backups : null;
    public bool CanBackUp => CurrentBackups?.CanUpload == true && !IsAssistedLogRoom && !_mainVm.IsObserverMode;
    public string FetchLabel => SelectedRemoteMember?.Offline == true ? "下载备份" : "获取列表";

    internal async Task RefreshBackupsAsync()
    {
        var request = ++_backupRequest;
        var client = LogClient;
        BackupList? result = null;
        if (LogRoomReady && client != null)
        {
            try { result = await client.ListBackupsAsync(CancellationToken.None); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine("备份列表不可用：" + ex.Message); }
        }
        if (_disposed || client != LogClient || request != _backupRequest) return;
        _backupSource = client;
        _backups = result;
        OnPropertyChanged(nameof(CanBackUp));
        RefreshRemoteMembers();
    }

    private void AddOfflineMembers(List<RemoteMemberOption> options)
    {
        if (CurrentBackups is not { } list) return;
        foreach (var member in list.Members)
        {
            if (options.Any(m => m.Uid == member.Uid) || (!IsAssistedLogRoom && !_mainVm.IsObserverMode
                && member.Uid == _mainVm.Config?.PlayerUid)) continue;
            var name = string.IsNullOrWhiteSpace(member.Name) ? member.Uid : member.Name;
            options.Add(new RemoteMemberOption(member.Uid, name + (member.Version.Length > 0 ? " · 离线，已备份" : " · 离线，未备份")) { Offline = true });
        }
    }

    internal async Task BackUpAsync(bool notify)
    {
        if (_sendingBackup || !CanBackUp || LogClient is not { } client) return;
        _sendingBackup = true;
        RemoteStatus = notify ? "正在通知本房间在线成员…" : "正在备份本机当天的本房间日志…";
        try
        {
            var list = await client.ListBackupsAsync(CancellationToken.None);
            if (!list.CanUpload || client != LogClient || !CanBackUp) throw new IOException("本房间暂不可备份");
            var result = notify
                ? $"已向 {await client.NotifyBackupAsync(list.Day, CancellationToken.None)} 个在线执行端发送备份通知（含本机），未确认其他成员上传结果。"
                : await client.UploadBackupAsync(list.Day);
            if (client == LogClient && !_disposed)
            {
                if (notify)
                {
                    RoomLogDownloadStatus = result;
                    if (RemoteStatus == "正在通知本房间在线成员…") RemoteStatus = "等待本机备份结果";
                }
                else RemoteStatus = result;
            }
        }
        catch (Exception ex)
        {
            if (client == LogClient && !_disposed) RemoteStatus = "备份请求失败：" + ex.Message;
        }
        finally { _sendingBackup = false; }
    }

    private static RoomLogMember[] IncludeBackups(IEnumerable<RoomLogMember> live, BackupList? list, DateTime date)
    {
        var members = live.Where(m => !string.IsNullOrWhiteSpace(m.Uid)).DistinctBy(m => m.Uid).ToDictionary(m => m.Uid);
        if (list?.Day == date.ToString("yyyy-MM-dd"))
            foreach (var item in list.Members)
            {
                var member = members.GetValueOrDefault(item.Uid) ?? new RoomLogMember(item.Uid,
                    string.IsNullOrWhiteSpace(item.Name) ? item.Uid : item.Name, false);
                members[item.Uid] = member with { Backup = item };
            }
        return members.Values.ToArray();
    }

    internal sealed class LogRoomChoice(string server, string code, string label, Func<string?> password)
    {
        public string Server { get; } = server;
        public string Code { get; } = code;
        public string Label { get; } = label;
        public Func<string?> Password { get; } = password;
        public bool Selected { get; set; }
    }

    internal LogRoomChoice[] RoomChoices()
    {
        var rooms = new Dictionary<(string, string), LogRoomChoice>();
        void Add(string server, string code, string label, Func<string?> password)
        {
            if (!RoomServerAddress.TryNormalize(server, out var url) || string.IsNullOrWhiteSpace(code)) return;
            rooms.TryAdd((url, code), new LogRoomChoice(url, code, $"{code} · {label} · {url}", password)
                { Selected = LogClient?.CurrentRoomCode == code && RoomServerAddress.Same(LogClient.CurrentServerUrl, url) });
        }
        if (_mainVm.Config is { } config)
        {
            var secret = config.ControlRoomPassword;
            Add(config.ServerUrl, _mainVm.RoomCode, "本房间", () => secret);
            foreach (var profile in config.RoomProfiles)
            {
                var password = profile.Password;
                Add(config.GetRoomServerUrl(profile), profile.RoomCode, profile.Name, () => password);
            }
        }
        var history = new RemoteLogRoomHistoryStore();
        foreach (var room in history.GetAllRooms(AssistedLogRoomServerUrl))
            Add(room.ServerUrl, room.RoomCode, room.Note ?? "协助房间", () => history.GetPassword(room.ServerUrl, room.RoomCode));
        return rooms.Values.ToArray();
    }

    internal async Task DownloadRoomsAsync(LogRoomChoice[] selected)
    {
        if (_disposed || selected.Length == 0 || IsRoomLogDownloadRunning || _download != null || _pendingListRequestId != null)
        { RemoteStatus = "请选择房间并等待当前下载结束"; return; }
        using var cts = new CancellationTokenSource();
        _roomLogDownloadCts = cts;
        IsRoomLogDownloadRunning = true;
        RoomLogDownloadProgress = 0;
        RoomLogDownloadDirectory = "";
        var date = DateTime.Today;
        var output = Path.Combine(LogFileBrowser.AssistantLogDir, "remote_downloads", $"多房间-{date:yyyy-MM-dd}-{Guid.NewGuid():N}");
        var package = output + ".zip";
        var messages = new List<string>();
        var count = 0;
        try
        {
            Directory.CreateDirectory(output);
            for (var i = 0; i < selected.Length; i++)
            {
                cts.Token.ThrowIfCancellationRequested();
                var room = selected[i];
                RoomLogDownloadStatus = $"正在收集房间 {room.Code}（{i + 1}/{selected.Length}）";
                try
                {
                    var password = room.Password();
                    if (string.IsNullOrEmpty(password)) throw new IOException("请先通过协助房间输入密码");
                    await using var session = await RemoteLogRoomSession.ConnectAsync(room.Server, room.Code, password,
                        _mainVm.Config?.BypassSystemProxy == true, cts.Token);
                    BackupList? backups = null;
                    try { backups = await session.Client.ListBackupsAsync(cts.Token); }
                    catch (Exception ex) when (!cts.IsCancellationRequested) { messages.Add($"{room.Code}：{ex.Message}"); }
                    var members = IncludeBackups(session.PlayersSnapshot().Select(m => new RoomLogMember(m.PlayerUid, m.PlayerName, m.Online)), backups, date);
                    if (members.Length == 0) throw new IOException("未找到可下载成员");
                    var result = await new RoomLogDownloadService(session.Client).DownloadAsync(room.Code, members, date, output, null, cts.Token);
                    count += result.Members.Sum(m => m.BgiFiles + m.AssistantFiles);
                    messages.Add($"{room.Label}：取得两类日志 {result.Members.Count(m => m.Complete)}/{members.Length} 人，详见 {Path.GetFileName(result.OutputDirectory)}");
                }
                catch (Exception ex) when (!cts.IsCancellationRequested) { messages.Add($"{room.Label}：收集失败，{ex.Message}"); }
                cts.Token.ThrowIfCancellationRequested();
                RoomLogDownloadProgress = (i + 1d) / selected.Length;
            }
            await File.WriteAllLinesAsync(Path.Combine(output, "下载结果.txt"), messages, cts.Token);
            if (count > 0)
            {
                RoomLogDownloadStatus = "正在压缩日志…";
                await Task.Run(() => ZipFile.CreateFromDirectory(output, package + ".part", CompressionLevel.Fastest, true), cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                File.Move(package + ".part", package);
            }
            RoomLogDownloadDirectory = count > 0 ? Path.GetDirectoryName(package)! : output;
            RoomLogDownloadStatus = (count > 0 ? $"已打包 {count} 个日志文件：{package}" : "未取得日志，未生成压缩包") + "\n" + string.Join("\n", messages);
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_roomLogDownloadCts, cts))
            {
                RoomLogDownloadDirectory = output;
                RoomLogDownloadStatus = cts.IsCancellationRequested ? "已取消打包，已下载文件保留" : "打包失败：" + ex.Message;
            }
        }
        finally
        {
            if (ReferenceEquals(_roomLogDownloadCts, cts))
            {
                _roomLogDownloadCts = null;
                IsRoomLogDownloadRunning = false;
            }
            try { File.Delete(package + ".part"); } catch (IOException) { }
        }
    }
}
