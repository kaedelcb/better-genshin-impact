using System.IO;
using MultiplayerHoeingAssistant.Services;
using Xunit;

namespace MultiplayerHoeingAssistant.LogRoom.IntegrationTest;

public sealed class RemoteLogRoomHistoryStoreTests
{
    [Fact]
    public void ThreeRooms_ReloadEncryptedPasswords_UpdateAndDeleteIndividually()
    {
        Assert.True(AssistantDataDirectory.IsExplicit, "必须设置隔离 NEXUSBGI_DATA_ROOT。");
        var path = Path.Combine(AssistantDataDirectory.Root, "history-store-" + Guid.NewGuid().ToString("N") + ".json");
        const string server = "http://localhost:49123";
        var store = new RemoteLogRoomHistoryStore(path);
        for (var i = 1; i <= 3; i++) store.Remember(server, "room-" + i, "local-secret-" + i);

        // 沿用旧版 JSON（不含 note）从磁盘载入，三个房间及各自密码均保留。
        Assert.DoesNotContain("\"note\"", File.ReadAllText(path));
        var reloaded = new RemoteLogRoomHistoryStore(path);
        Assert.Equal(3, reloaded.GetRooms(server).Count);
        for (var i = 1; i <= 3; i++)
        {
            Assert.Equal("local-secret-" + i, reloaded.GetPassword(server + "/hub", "room-" + i));
            Assert.DoesNotContain("local-secret-" + i, File.ReadAllText(path));
        }
        var original = reloaded.GetRooms(server).Single(r => r.RoomCode == "room-1");
        reloaded.UpdateNote(server + "/hub", "room-1", "  联机队友  ");
        var noted = reloaded.GetRooms(server).Single(r => r.RoomCode == "room-1");
        Assert.Equal(original.LastUsedUtc, noted.LastUsedUtc);
        Assert.Equal("room-1 · 联机队友", noted.DisplayName);
        Assert.Equal("local-secret-1", reloaded.GetPassword(server, "room-1"));
        reloaded.Remember(server, "room-1", "updated-secret");
        Assert.Equal("联机队友", reloaded.GetRooms(server)[0].Note);
        reloaded.Remember("http://localhost:49124", "room-1", "other-server-secret");
        Assert.Equal(3, reloaded.GetRooms(server).Count);
        Assert.Equal("room-1", reloaded.GetRooms(server)[0].RoomCode);
        Assert.Equal("updated-secret", reloaded.GetPassword(server, "room-1"));
        Assert.Equal("other-server-secret", reloaded.GetPassword("http://localhost:49124", "room-1"));

        // 切换地址不会隐藏或改写旧记录，同房间号在不同服务器仍是独立条目。
        var beforeRead = File.ReadAllBytes(path);
        var all = reloaded.GetAllRooms("http://localhost:49124/hub");
        Assert.Equal(4, all.Count);
        Assert.True(all[0].IsCurrentServer);
        Assert.Equal("http://localhost:49124", all[0].ServerUrl);
        Assert.All(all.Skip(1), entry => Assert.False(entry.IsCurrentServer));
        Assert.Equal(2, all.Count(entry => entry.RoomCode == "room-1"));
        Assert.Contains("其他服务器", all[1].DisplayName);
        Assert.Equal(4, reloaded.GetAllRooms("http://localhost:49125").Count);
        Assert.All(reloaded.GetAllRooms(""), entry => Assert.False(entry.IsCurrentServer));
        Assert.Equal(beforeRead, File.ReadAllBytes(path));

        reloaded.Forget(server, "room-2");
        var afterDelete = new RemoteLogRoomHistoryStore(path);
        Assert.Equal(2, afterDelete.GetRooms(server).Count);
        Assert.Null(afterDelete.GetPassword(server, "room-2"));
        Assert.Equal("local-secret-3", afterDelete.GetPassword(server, "room-3"));
        Assert.Single(afterDelete.GetRooms("http://localhost:49124"));
        Assert.DoesNotContain("updated-secret", File.ReadAllText(path));
    }
}
