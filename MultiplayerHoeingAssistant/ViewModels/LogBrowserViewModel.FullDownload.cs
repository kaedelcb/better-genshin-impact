using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

/// <summary>完整日志选择窗口中的成员项；默认全选，离线成员按当天分房备份标明不完整。</summary>
internal sealed class MemberLogPackChoice : INotifyPropertyChanged
{
    private bool _selected = true;
    public string Uid { get; }
    public string Name { get; }
    public bool Online { get; }
    public bool HasBackup { get; }
    public MemberLogPackChoice(string uid, string name, bool online, bool hasBackup)
    {
        Uid = uid;
        Name = name;
        Online = online;
        HasBackup = hasBackup;
    }
    public bool Selected
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Selected)));
        }
    }
    public string Label => $"{Name}（{Uid}） · " + (Online ? "在线"
        : HasBackup ? "离线 · 有分房备份（只能取得当天备份，不完整）" : "离线 · 无可用备份（不完整）");
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>点击入口时的房间与成员快照；确认下载前核对仍属于同一房间连接。</summary>
internal sealed class MemberLogPackSnapshot
{
    public required SignalRClient Client { get; init; }
    public required string ServerUrl { get; init; }
    public required string RoomCode { get; init; }
    public required string RoomName { get; init; }
    public required bool IsAssisted { get; init; }
    public BackupList? Backups { get; init; }
    public required MemberLogPackChoice[] Members { get; init; }
}

public sealed partial class LogBrowserViewModel
{
    private bool IsSameLogContext(MemberLogPackSnapshot snapshot)
    {
        var client = LogClient;
        if (_disposed || client == null || !ReferenceEquals(client, snapshot.Client) || !LogRoomReady
            || client.IsConnected != true || !IsCurrentLogSource(client)
            || !RoomServerAddress.Same(snapshot.ServerUrl, client.CurrentServerUrl)) return false;
        return snapshot.IsAssisted
            ? _assistedRoom is { } room && ReferenceEquals(room.Client, client)
                && room.RoomCode == snapshot.RoomCode && RoomServerAddress.Same(room.ServerUrl, snapshot.ServerUrl)
            : _assistedRoom == null && _mainVm.RoomCode == snapshot.RoomCode;
    }

    internal MemberLogPackSnapshot? BuildFullLogSnapshot()
    {
        if (_disposed) return null;
        EnsureSignalRHooked();
        if (_pendingListRequestId != null || _download != null)
        {
            RoomLogDownloadStatus = "请等待当前列表请求或单文件下载结束，再收集完整日志。";
            return null;
        }
        var client = LogClient;
        if (!LogRoomReady || client?.IsConnected != true)
        {
            RoomLogDownloadStatus = "当前日志房间尚未连接，无法打包成员完整日志。";
            return null;
        }
        if (client.LogFileUnsupported)
        {
            RoomLogDownloadStatus = "当前服务端不支持远程日志下载（需新版服务端）。";
            return null;
        }
        var assisted = _assistedRoom;
        var roomCode = assisted?.RoomCode ?? _mainVm.RoomCode;
        var roomName = assisted?.RoomCode ?? client.CurrentRoomCode;
        var live = assisted != null
            ? assisted.PlayersSnapshot().Select(p => new RoomLogMember(p.PlayerUid, p.PlayerName, p.Online))
            : _mainVm.Members.Select(p => new RoomLogMember(p.PlayerUid, p.PlayerName, p.Online));
        var members = live.Where(m => !string.IsNullOrWhiteSpace(m.Uid)).DistinctBy(m => m.Uid).ToList();
        var backups = CurrentBackups;
        var backupMembers = backups?.Members ?? [];
        foreach (var backup in backupMembers)
        {
            if (string.IsNullOrWhiteSpace(backup.Uid) || members.Any(m => m.Uid == backup.Uid)) continue;
            members.Add(new RoomLogMember(backup.Uid, string.IsNullOrWhiteSpace(backup.Name) ? backup.Uid : backup.Name, false));
        }
        var choices = members.Select(m => new MemberLogPackChoice(m.Uid, m.Name, m.Online,
            backupMembers.Any(b => b.Uid == m.Uid && !string.IsNullOrEmpty(b.Version)))).ToArray();
        if (choices.Length == 0)
        {
            RoomLogDownloadStatus = "当前房间没有可识别的成员。";
            return null;
        }
        return new MemberLogPackSnapshot
        {
            Client = client,
            ServerUrl = client.CurrentServerUrl,
            RoomCode = roomCode,
            RoomName = roomName,
            IsAssisted = assisted != null,
            Backups = backups,
            Members = choices
        };
    }

    internal async Task DownloadFullMemberLogsAsync(MemberLogPackSnapshot snapshot,
        MemberLogPackChoice[] selected, DateTime date)
    {
        if (_disposed || IsRoomLogDownloadRunning || selected.Length == 0) return;
        EnsureSignalRHooked();
        if (_pendingListRequestId != null || _download != null)
        {
            RoomLogDownloadStatus = "请等待当前列表请求或单文件下载结束，再收集完整日志。";
            return;
        }
        if (!IsSameLogContext(snapshot))
        {
            RoomLogDownloadStatus = "房间或连接已切换，请重新打开成员选择窗口。";
            return;
        }
        date = date.Date;
        if (date > DateTime.Today)
        {
            RoomLogDownloadStatus = "不能选择未来日期。";
            return;
        }
        var client = snapshot.Client;
        var backupMatches = string.Equals(snapshot.Backups?.Day,
            date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), StringComparison.Ordinal);
        var members = selected.Select(choice =>
        {
            var member = new RoomLogMember(choice.Uid, choice.Name, choice.Online);
            if (!choice.Online && backupMatches && snapshot.Backups?.Members.FirstOrDefault(
                    b => b.Uid == choice.Uid && !string.IsNullOrEmpty(b.Version)) is { } backup)
                member = member with { Backup = backup };
            return member;
        }).ToArray();

        using var cts = new CancellationTokenSource();
        _roomLogDownloadCts = cts;
        _roomLogCancellationReason = null;
        LastRoomLogDownloadResult = null;
        OnPropertyChanged(nameof(LastRoomLogDownloadResult));
        RoomLogDownloadDirectory = "";
        RoomLogDownloadProgress = 0;
        IsRoomLogDownloadRunning = true;
        RoomLogDownloadStatus = $"正在收集 {date:yyyy-MM-dd} 的成员完整日志，共 {members.Length} 位成员…";
        bool IsCurrentDownload() => !_disposed && ReferenceEquals(_roomLogDownloadCts, cts);
        PropertyChangedEventHandler roomChanged = (_, e) =>
        {
            if (!snapshot.IsAssisted && IsCurrentDownload()
                && (e.PropertyName is nameof(MainViewModel.RoomCode) or nameof(MainViewModel.IsConnected) or nameof(MainViewModel.IsStandaloneMode))
                && !IsSameLogContext(snapshot))
                CancelRoomLogDownload("本房间或连接已切换，完整日志下载已取消");
        };
        _mainVm.PropertyChanged += roomChanged;
        try
        {
            var progress = new Progress<RoomLogDownloadProgress>(value =>
            {
                if (!IsCurrentDownload()) return;
                RoomLogDownloadProgress = value.Fraction;
                RoomLogDownloadStatus = value.Message;
            });
            var result = await new RoomLogDownloadService(client).DownloadFullDayAsync(snapshot.RoomName, members,
                date, RemoteDownloadRoot(snapshot.ServerUrl), progress, cts.Token);
            if (!IsCurrentDownload()) return;
            LastRoomLogDownloadResult = result;
            OnPropertyChanged(nameof(LastRoomLogDownloadResult));
            RoomLogDownloadDirectory = result.OutputDirectory;
            var files = result.Members.Sum(member => member.BgiFiles + member.AssistantFiles);
            var zip = result.OutputDirectory + ".zip";
            string? zipError = null;
            if (files > 0 && !result.Cancelled)
            {
                try
                {
                    await Task.Run(() => ZipFile.CreateFromDirectory(result.OutputDirectory, zip + ".part",
                        CompressionLevel.Fastest, true), cts.Token);
                    cts.Token.ThrowIfCancellationRequested();
                    File.Move(zip + ".part", zip);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { zipError = ex.Message; }
                finally { try { if (File.Exists(zip + ".part")) File.Delete(zip + ".part"); } catch (IOException) { } }
            }
            var complete = result.Members.Count(member => member.Complete);
            var partial = result.Members.Count(member => member.Partial);
            var title = result.Cancelled ? (_roomLogCancellationReason ?? "批量下载已取消或连接中断") : "成员完整日志收集结束";
            var status = $"{title}，已下载 {files} 个文件。完整取得所选日期 BGI 和助手日志 {complete}/{members.Length} 人。"
                + (partial > 0 ? $"其中 {partial} 人仅有不完整的分房备份。" : "")
                + "\n" + string.Join("\n", result.Members.Select(member => $"{member.Name}：{member.Message}"))
                + $"\n保存到 {result.OutputDirectory}（详见下载结果.txt）";
            if (File.Exists(zip)) status += $"\n压缩包 {zip}";
            if (zipError != null) status += $"\nZIP 生成失败：{zipError}";
            RoomLogDownloadStatus = status;
            if (!result.Cancelled) RoomLogDownloadProgress = 1;
            if (!_disposed && files > 0) RefreshFiles();
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentDownload()) RoomLogDownloadStatus = _roomLogCancellationReason ?? "批量下载已取消";
        }
        catch (Exception ex)
        {
            if (IsCurrentDownload()) RoomLogDownloadStatus = "成员完整日志收集失败：" + ex.Message;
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
