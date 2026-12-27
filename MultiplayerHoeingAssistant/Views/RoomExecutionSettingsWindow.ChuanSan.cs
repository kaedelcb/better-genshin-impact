using System.Windows;
using System.Windows.Controls;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.Views;

internal sealed partial class RoomExecutionSettingsWindow
{
    private StackPanel? _chuanEditor;
    private Func<ChuanSanRoomSettings>? _readChuan;
    private Func<ChuanSanRoomSettings, Task<OwnedAssistantRoom>>? _saveChuan;
    private Action? _resetChuan;
    private ChuanSanRoomSettings? _chuanDraft;
    private bool IsChuanHolder(string uid) => _room.ChuanSanSettings is { } settings && !settings.MainUids.Contains(uid);

    // 复用原房间控件和账号池操作，密码不进入执行设置草稿、批量复制或预览。
    internal void AttachChuanSan(StackPanel editor, Func<ChuanSanRoomSettings> read,
        Func<ChuanSanRoomSettings, Task<OwnedAssistantRoom>> save, Action reset)
    {
        var parent = (Panel)editor.Parent;
        var position = parent.Children.IndexOf(editor);
        parent.Children.Remove(editor);
        _chuanEditor = editor;
        _readChuan = read;
        _saveChuan = save;
        _resetChuan = reset;
        var initial = read();
        Closing += (_, args) =>
        {
            if (_closing || _saving || _chuanDraft != null) return;
            var value = read();
            var old = _room.ChuanSanSettings ?? initial;
            if (value.MainUids.SequenceEqual(old.MainUids) && value == (old with { MainUids = value.MainUids })) return;
            args.Cancel = true;
            _chuanDraft = value;
            UpdatePreviewButton();
            PreviewChanges(true);
        };
        Closed += (_, _) =>
        {
            _content.Children.Remove(editor);
            parent.Children.Insert(position, editor);
        };
    }

    private void StageChuan()
    {
        if (_readChuan == null || _room.ChuanSanSettings is not { } old) return;
        var value = _readChuan();
        _chuanDraft = value.MainUids.SequenceEqual(old.MainUids) && value == (old with { MainUids = value.MainUids }) ? null : value;
        UpdatePreviewButton();
    }

    private void RenderChuanSan()
    {
        if (_chuanEditor == null || _room.ChuanSanSettings == null) return;
        _content.Children.Add(Text("传三 · 传奇（4人） · 每组人数固定 · 账号池操作单独生效", "RoomSectionHeading"));
        var preview = Button("预览传三设置");
        preview.IsEnabled = !_sharedUnconfirmed && _chuanEditor.IsEnabled;
        preview.Click += (_, _) =>
        {
            var settings = _readChuan!();
            if (settings.Validate(_room.Members!.Select(m => m.Uid).ToArray()) is { } error) { _status.Text = error; return; }
            var old = _room.ChuanSanSettings!;
            if (settings.MainUids.SequenceEqual(old.MainUids) && settings == (old with { MainUids = settings.MainUids }))
            { _status.Text = "传三设置没有变化"; return; }
            _chuanDraft = settings;
            UpdatePreviewButton();
            PreviewChanges(false);
        };
        _content.Children.Add(preview);
        _content.Children.Add(_chuanEditor);
    }

    private void PreviewChuanSan()
    {
        var old = _room.ChuanSanSettings!;
        var next = _chuanDraft!;
        _content.Children.Add(Text("传三 · 全房共享 · 不启动游戏", "RoomSectionHeading"));
        void Diff(string name, object before, object after)
        {
            if (!Equals(before, after)) _content.Children.Add(Text($"{name}：{before} → {after}", "RoomHelperText"));
        }
        Diff("主号", string.Join("、", old.MainUids), string.Join("、", next.MainUids));
        Diff("每组小号数", old.HoldersPerGroup, next.HoldersPerGroup);
        Diff("小号世界数", old.HolderWorlds, next.HolderWorlds);
        Diff("主号世界", old.MainWorlds ? "开启" : "关闭", next.MainWorlds ? "开启" : "关闭");
        Diff("小号跟跑", old.HoldersFollow ? "开启" : "关闭", next.HoldersFollow ? "开启" : "关闭");
        Diff("提前准备", old.PrepareNext ? "开启" : "关闭", next.PrepareNext ? "开启" : "关闭");
        Diff("全部经验停止", old.StopOnAllExp ? "开启" : "关闭", next.StopOnAllExp ? "开启" : "关闭");
    }
}
