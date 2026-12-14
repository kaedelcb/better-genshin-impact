using System.IO;
using System.IO.Compression;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public sealed partial class LogBrowserViewModel
{
    private SignalRClient? _backupSource;
    private BackupList? _backups;
    private Mistletoe.Shared.HostLogList? _launchers;
    private Mistletoe.Shared.HostLogList? CurrentLaunchers => _backupSource == LogClient && LogRoomReady ? _launchers : null;
    private string? _launcherListError;
    private CancellationTokenSource? _hostDownload;
    private const string HostPrefix = "host:";

    private void AddLaunchers(List<RemoteMemberOption> options)
    {
        foreach (var host in CurrentLaunchers?.Devices ?? [])
        {
            var status = !host.Online ? host.Backup ? "离线，已备份" : "离线，未备份"
                : host.Shared == null ? "版本不支持" : host.Shared.Value ? "在线" : "未共享";
            options.Add(new RemoteMemberOption(HostPrefix + host.Id, $"小号启动器 · {host.Name} · {host.Id[..6]} · {status}"));
        }
    }

    private async Task FetchLauncherAsync(string uid)
    {
        var version = _remoteContextVersion;
        RemoteFiles.Clear();
        SelectedRemoteFile = null;
        RemoteStatus = "正在获取启动器日志列表…";
        await RefreshBackupsAsync();
        if (version != _remoteContextVersion || SelectedRemoteMember?.Uid != uid) return;
        var host = CurrentLaunchers?.Devices.FirstOrDefault(d => HostPrefix + d.Id == uid);
        if (host == null) { RemoteStatus = _launcherListError ?? "启动器已解除配对"; return; }
        _listMemberUid = uid;
        foreach (var f in host.Files)
            RemoteFiles.Add(new MemberLogFileDescriptor { Name = $"host_launcher.{f.Day}.log", Size = f.Size,
                LastWrite = DateTime.ParseExact(f.Day, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) });
        RemoteStatus = host.Backup ? "离线备份，仅含备份时的当天启动器日志（显示压缩大小）" : !host.Online ? "启动器离线，未取得当天备份"
            : host.Shared == null ? "启动器版本不支持日志" : !host.Shared.Value ? "请先在启动器中允许本房间共享日志"
            : $"共 {RemoteFiles.Count} 个启动器日志，按北京时间分日";
    }

    private async Task DownloadLauncherAsync(SignalRClient client, RemoteDownloadState dl, string day, bool overwrite)
    {
        using var cancel = _hostDownload = new CancellationTokenSource();
        var part = dl.TargetPath + "." + dl.RequestId + ".part";
        try
        {
            var result = await client.DownloadHostLogAsync(dl.MemberUid[HostPrefix.Length..], day, cancel.Token);
            if (_download != dl || !IsCurrentLogSource(client)) return;
            await File.WriteAllBytesAsync(part, result.Data, cancel.Token);
            if (_download != dl || !IsCurrentLogSource(client)) return;
            File.Move(part, dl.TargetPath, overwrite);
            DownloadProgress = 1;
            RemoteStatus = $"已下载{(result.Backup ? "当天备份" : "启动器日志")}到 {dl.TargetPath}";
            RefreshFiles();
            if (Files.FirstOrDefault(f => f.FullPath == dl.TargetPath) is { } item) SelectedFile = item;
        }
        catch (Exception e) { if (_download == dl) FailDownload(e.Message); }
        finally
        {
            if (_download == dl) _download = null;
            if (_hostDownload == cancel) _hostDownload = null;
            try { File.Delete(part); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
        }
    }
    private int _backupRequest;
    private bool _sendingBackup;
    internal bool LogPanelOpen { get; set; }
    private BackupList? CurrentBackups => _backupSource == LogClient && LogRoomReady ? _backups : null;
    public bool CanBackUp => CurrentBackups?.CanUpload == true && !IsAssistedLogRoom && !_mainVm.IsObserverMode;
    public bool CanNotifyBackup => CurrentBackups?.CanNotifyMembers == true && !IsAssistedLogRoom;
    public string FetchLabel => SelectedRemoteMember?.Offline == true ? "下载备份" : "获取列表";

    internal async Task RefreshBackupsAsync()
    {
        var request = ++_backupRequest;
        var client = LogClient;
        BackupList? result = null;
        Mistletoe.Shared.HostLogList? hosts = null;
        string? error = null;
        if (LogRoomReady && client != null)
        {
            try { hosts = await client.ListHostLogsAsync(CancellationToken.None); }
            catch (Exception ex) { error = "启动器列表不可用，" + ex.Message; }
            try { result = await client.ListBackupsAsync(CancellationToken.None); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine("备份列表不可用：" + ex.Message); }
        }
        if (_disposed || client != LogClient || request != _backupRequest) return;
        _backupSource = client;
        _backups = result;
        _launchers = hosts;
        _launcherListError = error;
        OnPropertyChanged(nameof(CanBackUp));
        OnPropertyChanged(nameof(CanNotifyBackup));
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
        if (_sendingBackup || !(notify ? CanNotifyBackup : CanBackUp) || LogClient is not { } client) return;
        const string notifying = "正在通知本房间在线成员…";
        _sendingBackup = true;
        RemoteStatus = notify ? notifying : "正在备份本机当天的本房间日志…";
        try
        {
            var list = await client.ListBackupsAsync(CancellationToken.None);
            if (!IsCurrentLogSource(client) || !(notify ? CanNotifyBackup && list.CanNotifyMembers : CanBackUp && list.CanUpload))
                throw new IOException("本房间暂不可备份");
            if (!notify)
            {
                var result = await client.UploadBackupAsync(list.Day);
                if (IsCurrentLogSource(client)) RemoteStatus = result;
                return;
            }

            var count = await client.NotifyBackupAsync(list.Day, CancellationToken.None);
            if (!IsCurrentLogSource(client)) return;
            RoomLogDownloadStatus = count > 0
                ? $"已向 {count} 个在线执行端和启动器发出备份通知，上传结果待确认。"
                : "没有可通知的在线执行端或启动器。";
            if (RemoteStatus == notifying)
                RemoteStatus = !_mainVm.IsObserverMode && count > 0 ? "等待本机备份结果" : "";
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
                    Mistletoe.Shared.HostLogList? hosts = null;
                    try { hosts = await session.Client.ListHostLogsAsync(cts.Token); }
                    catch (Exception ex) when (!cts.IsCancellationRequested) { messages.Add($"{room.Code} 启动器列表不可用，{ex.Message}"); }
                    if (members.Length == 0 && hosts?.Devices.Length is not > 0) throw new IOException("未找到可下载成员或启动器");
                    var result = await new RoomLogDownloadService(session.Client).DownloadAsync(room.Code, members, date, output, null, cts.Token, hosts);
                    count += result.Members.Sum(m => m.BgiFiles + m.AssistantFiles) + result.LauncherFiles;
                    messages.AddRange(result.LauncherMessages.Select(msg => room.Code + " " + msg));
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
