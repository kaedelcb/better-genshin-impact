using BetterGenshinImpact.GameTask.AutoPathing;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

public class TeapotVaresaVisionTests
{
    private static readonly VaresaCharges Full = new(VaresaChargeDot.Ready, VaresaChargeDot.Ready);
    private static readonly VaresaCharges One = new(VaresaChargeDot.Ready, VaresaChargeDot.Depleted);
    private static readonly VaresaCharges Empty = new(VaresaChargeDot.Depleted, VaresaChargeDot.Depleted);

    // 仅保存两枚菱形各 13×13 RGB 裁区：双亮来自用户提供的高清原图；一亮一灰/双灰来自现场连续观察。
    // 不含角色名单、地图、UID 或其他原始画面。
    [Theory]
    [InlineData(2, "J0RYJkNXJ0FWKj9WKEBYIUVZH0dcIkhdJUZbJ0RaKUNYKEJZKEJZJ0RYIj5SHjtPIj1PFztMDklZFldqEEddHEpfKElbL0lcJ0FWJ0BYJkNXIj5SHDtPGj5QDEZXAmN1RbTHHX2VAk5nGUhdJUJWJ0BYJ0BYJkJZIj5SGT1REUJYAFFlKMLVG87jKcjlAGuJCUllID9bJUFaJ0BYJUNbGkFWCUNZAExlMrXNFdXrBNvyDNXxIMPjAGaFB0ZjGkZeI0JYGT5WAz9WAF52Kr7cGNPvBNnxANzzAN73DNfyI8vnA4GbB05mHEFZG0JbF1hvRLLKIMrqBtX0A972AN72ANz2Bt75FdXvMsTbLX2SHUVaGTxVDUBYLYiiJ8XfD9XwBtryBeL8ANv7BdT0HcvkKaq+D1VnL1RjI0JaGD1VCU9lAX2TI8vfE9fwB9n0B9PyHtLwD5mvAFZoEktYHj5KLEZdL0leIkpcElZkBXWDH8vgEtHqIM3lCJKmAEpYDUJNHUJMHz1ILkRaLUBTJ0BOGD5FAEVRC46hLMHYI6K0AFVmEkVPIj5HIz9IIT1IKj5SJztJJT1HHzhEETxLAEhaNoyfB0ZaFEFSIj9MJj5IJD1HITxKJzpPJTxJJztJITVFJD9RFkNUFEFUHj1QKkBSJTxJIjlDJT5KITxKIz5OITxKIDtHHjpFHj1FGzxFFjtFFzZFHDJEITBEITBEITBEHzFCIz5OITxKIDtHHjpFHzlCFDxFA0VUA0JRFDRCHi49HS08Gi07HC48Ij1NIDtJHjpFGjpGFkJMAUVSNqW4Pay/AUVSEzpGGTI+HjA8HS89ID5NHjxJHjpFET5KAEtYHJmqJMvlIsvjGputAEVUEjlFHi85HS87Ij1PGT5NC0JPAEpYEJSlJtDmDtj4CtT0JdDoE5anAEFMCDNAFjI/JTxUDEJXAFNkLcDTINfwDtr5Btf/A9X+Edn3F8zjJ7vLAEtYCjdFITZODkZaQbTGJ8zgD9fzAtv/Atj/Adj/ANb1DNbtIMXZPbHBBjlFMUdZG0hZFm9/Nr7SFM7qANb2Adj7ANr5AN30E9fpOr/SCV1uDTZDIDRCGjxJCUZWAFluKb/aEczoCNXyCdj0F9ruI8HSAFhpBjxMFTM/ITZBGzVBETVEADpNAENYLrXMGNPvF9LuMrvWAFVqC0JRHD1JJTxJITZBHzQ/GzFAEzJFATVGAEpcNMHaNMHcAE9oBjhLFTJBHS87ITRAHzZDIDVAITBCGy8/EjA9CDhFElpvDVRsCDVIEi09HS87Gyk1HS06HzZFIDRCITBCHi49Gi86GTI+FTVIEzJFGS09FSUyGCYxGyk1Gys4")]
    [InlineData(1, "S0RXS0RXS0RXSkNSSURSPEZWO0JUSUJXTkNZTENUTERUTERWTERWSkNWSkNWSkNWSERXQERXHkhiKVVxN0xuNENlSzxVUT9WS0JTSkJSSkNWSkNWSkNWPkFVMDxSIGJ9X6bDUn+hK0lqRDpVVERdTENTSkJRSkNWTkJVSUJWIT9YIFpzCcnaFOL0H83kDoSeLUNjPENiS0NTTUJQS0RXRkRYOkFWIVdwUqa+DeDxAeP1FOD3GcfgM2aFMkpoR0JSTEJRTEpeEFlyCW+ICsfcEdvxA9ryBeL8BOH8B9z2F8zmDo6nP05fRkZXQkBVFmV9Qa7GEd3wAtnuAdrzAdv0AN/2A9/2Gtz3IMPdX3OETExcQkFSQExcZomZHczbD9noAtjqANvtAN7uBdfpM8PfL6TAT1xtTkxdSUZWQUFQQE5dD46dFsjVCdztBNrsCNnqCdDiHJGtFF15Q0haRUFTWk5eV1BdTEtXLkxXOnaBGcvbG9rsNMnmHZy4PFFkSUhaV09iV01iV0lZUUpWTElUNkNQMlJfEZ2tIsnbLanGFnmWX2BzdWh6dWl9cmZ8UUhdTlFeUFVjXFh1XFx4UHCAZoqaWW6BWWd8cmSFd2aHe2yCfW+EYlluYWFvYWRyb2yIbGqHW2x8YXGBZ2l7a2p8cmWCdGWEc2R5d2l+SkJUSUFUSUFUSUFUR0JWR0JXRUBVREBVSENYSURZSURZS0VZUEZcSkJSSkJSSkJSSUFRQDxKQT1MRkJRR0NSQDxLREBPR0NRS0dVTkRaSkJRSkJRS0JRSUFQPztISUVTfHiGgn6LSERRPztJQT5LQj5MTUNYTEJRTUNRTEJSSD9OSkVRd3N9lpKdlJCceHN/TEhTOzhCQz1KTkNYS0FSS0FQSkBOUklWcGt0l5ObnZqgmJWbmJWcc293RkJMREFKTkRYRjxTRDlMXE9Vin6AlZKHlZSGlZSAlJOBl5aIlZOIh4SFU09TTEFVSD9WTEFViHuBoZWWlpSJk5ODlJN8lJN9kpGBlZOGlpOUd3N4UEZaUElfTERXa2Fmk4qLmJWOlJOJlJODlJODk5GIlZKMiYWLWlVgTEFWSEFXRT5QRz9DVk9Qh4SAlpWOlZSHlJOGlJKMhoSBUExWQDxJTEJXQDtRQD1PPz9AOzs8RUJKgn6FmJWVmpiYg3+GU09ZRkJYT0lhU0heQDxSQD1PPj9BOz0+NDE7UExWh4SIiYaKT0xWOTRCQTxWT0hjUUZcPTtSPT1QOUBAOT9BPjtLQTxOUU1XS0dROzdIPjtNQDtcRT9hS0FZPTtQPT1OOj9AOz9BPjtLPjpMPTlFPTlEQT5OPzpPQTtbQz1dSkBW")]
    [InlineData(0, "UC2KUC2KUC2JTiyATSt9TCp+TCh/TymMUy2UVjCiWzKnby+xby2xTix9Tix+Tix7SittSyxsSytjVzdwTS5zTi13VDGQWTKXZi2jZiqhTix6Tix7Tix5SixoRyhhYkRzl3ind1iUTzBwUS+HWzaWZS2fYimcUC52US53Ty1yRyhTXD1ioIKYspWrooKmaElzSypwUCx6YCyWYiuZTzB0Ti5zTCxtVzpfk3eVrJGhsZanq4+qn4KjYEF8SytvXSyRYC2VSzZvRjFpXUh7lIWYn5Kfm5CTpJmbnpOXn5SZk4iWZFZtWDd9Ui9/STRsW0Z9loO0oZWmm4+bmpGUmZGRm5KToZmbopukmY6ge1ydVTJ+RC5oTzhxhG2hlIqfmpKilo+Xl5GYm5WbnJeelo+fhHqSZUKEWzV/STNsRS1mTjZsX1RsjYSXnJOempKcmZKbmpGcbGV3RTpSUi1uWDF5WT54Vjt0VDlwUDlgZlBymoWepJCooYykfmmCWEBjWT9mckeDdEeHWj14VjlzWz92VTtlVjtigWeEooikmX6ac1h1fmGJjG2ZnXKsnW+tWjt1YkJ6b02EglWLhlqMh1uEpXmhlGmRkWWOoXKmonOpqHewq3qzdlWOhWKajWmhm2+noXOqmWyYmGyYmm+anG+bo3SqoXKpnnCppXevYy2fYSybWyqVWCqSRyqBQyh8RCV6RiR8TyeJUymOVSeXWCmdZiytXC6QWCuMUimHTymCQituQCtoSTFpTDJsSyl1Sid5TCSMViuaZCymWS2LVSqHTyeCTSl+QixoSzZtg22ch2+gUDB0SSZxTiiMVSyXYyykWC+KVS2GTiqCSCd4TTljfWqMo46lo4yjgGGPWThvTyiAViuNYyuhVy+IVC2FSyh8VDN/dmKFno2opJGhn4qbo4ithGaVWTSCUCeAYyqfUC2GTiuAXjx4kXOjoZGZn5OTnZKLm4+Kn5Ocm4+chnqSTz1jXyqYWDWOVzOIl3awq427o5Sbm5COm5KKnZSMn5acnJOdlo+gfW+PZTGdYTySXzqMe1aVoYG1nJOflI+Tl5OSmZaVlpOgl5SkhoWfVU91XS2VVjCEVi+AVC1tY0B3hXqKlpCZlI+Sko6SlZChfnqOTUtqOzJdXS+SYDN9YDN9YDN6WjByUzhdjneVpZGopJGpi3eeVD9qRjNpSzVxZTuVcEGIcEGJcUKMbECEVjdgak1xoIWinIGfWT9rPiVVRS1pTjN1XzaOdEKFdkSKdkORdEOMbz90az1ufE96eU14YTVtYDVwXjJ7XDJ+WDKGc0SGc0WIdEOMdkaNc0N6azxwaj1rbUBvbkJ8aj57aT6GaT2JYjmL")]
    public void DistinguishesRealChargeDots(int expected, string sample)
    {
        byte[] pixels = Convert.FromBase64String(sample);
        int slotSize = TeapotVaresaVision.DotSize * TeapotVaresaVision.DotSize * 3;
        var charges = new VaresaCharges(TeapotVaresaVision.ClassifyDot(pixels.AsSpan(0, slotSize)),
            TeapotVaresaVision.ClassifyDot(pixels.AsSpan(slotSize, slotSize)));
        Assert.True(charges.BothKnown);
        Assert.Equal(expected, charges.ReadyCount);
        Assert.Equal(expected == 0, charges.AllDepleted);
    }

    [Fact]
    public void UniformGrayOrCyanBackgroundIsNotAChargeDot()
    {
        int n = TeapotVaresaVision.DotSize * TeapotVaresaVision.DotSize;
        Assert.Equal(VaresaChargeDot.Unknown, TeapotVaresaVision.ClassifyDot(Enumerable.Repeat((byte)145, n * 3).ToArray()));
        Assert.Equal(VaresaChargeDot.Unknown, TeapotVaresaVision.ClassifyDot(Enumerable.Range(0, n).SelectMany(_ => new byte[] { 1, 217, 243 }).ToArray()));
    }

    // 仅存 240 行的粉色像素计数。负样本来自用户高清图（旧算法误识别 191 像素），正样本来自现场疾冲。
    [Theory]
    [InlineData(false, "AgIBAQEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAQwMDAwLCgkJCAgHBwcHBwcGBQUEBAQEBAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAEBAAAAAAAAAAAAAAAAAAAA")]
    [InlineData(true, "AAAAAAAAAAAAAAAAAAAAAAAAAwMAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAQABAgMEBgUIBwcGBQQEBAcFBAUFBwICBQUHCQAAAgEFBQcGAwICAQ0NCg0MCwgJBAQHCAYFBwYEBAQEBAQHBw4NDhASEg8PCQgGBgYDBQUGBAgLCgcJCQYGBwUMCQ8TDg4NDAwNDBMSFBQWGxsZGBcXGRkVFRAPDQ0MCwgJCwcGBQUCAQAAAgEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData(true, "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAICAwAAAAAAAAEBAAAAAAEBAQEDAwYGBAMDAwMEAAMEBAoNCwwJCgcFBwYEBAwLDw8QEBETCwwNDgwMCQkHBgoKCAgNDAAABAQPEBAPEA8QEBAREBEPEA0OEhEREhMVExQUFBMSERAPDQwKCggHBwYFBQMAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void NightsoulShapeRejectsPinkBackgroundAndKeepsRealBar(bool expected, string sample)
    {
        var rows = Convert.FromBase64String(sample).Select(p => (int)p).ToArray();
        Assert.Equal(240, rows.Length);
        Assert.Equal(expected, TeapotVaresaVision.HasNightsoulShape(rows, 1));
    }

    [Fact]
    public void SwitchingInWithTwoChargesAndNightsoulDoesNotMeanDashStarted()
    {
        var state = new VaresaHurryState();
        Assert.False(state.Observe(Full, true, 0));
        state.BeginAttempt(Full);
        Assert.False(state.Observe(Full, true, 100)); // 仅夜魂条出现，充能未减少。
        Assert.False(state.Observe(default, true, 200)); // 图标漏检不算消耗。
        Assert.True(state.Observe(One, true, 300));
        Assert.True(state.DashConfirmed);
        Assert.True(state.Observe(One, true, 2000));
        Assert.False(state.Observe(One, false, 2100));
        state.Reset();
        Assert.False(state.Observe(One, true, 2200));
        state.BeginAttempt(One);
        Assert.True(state.Observe(Empty, true, 2500)); // 第二次实际消耗；数值 CD 不妨碍正在疾冲。
    }

    [Fact]
    public void ConsumptionCanPrecedeNightsoulRefreshButCannotBeInheritedAcrossSwitch()
    {
        var state = new VaresaHurryState();
        state.BeginAttempt(Full);
        Assert.True(state.Observe(One, false, 100)); // 消耗已确认，短暂等夜魂条刷新，不会重新按 E。
        Assert.True(state.Observe(One, false, 900));
        Assert.False(state.Observe(One, false, 901));
        Assert.True(state.Observe(One, true, 1000));
        state.Reset();
        Assert.False(state.Observe(Empty, true, 1100));
    }

    [Fact]
    public void ConfirmedUnchangedChargesCanRetryButUnknownOrConsumedCannot()
    {
        var state = new VaresaHurryState();
        state.BeginAttempt(Full);
        Assert.True(state.CanRetry(Full));
        Assert.False(state.CanRetry(default));
        Assert.False(state.CanRetry(One));
        Assert.True(state.Observe(One, true, 100));
        Assert.False(state.CanRetry(One));
    }

    [Fact]
    public void UnknownChargeBeforeCannotConfirmPreexistingNightsoul()
    {
        var state = new VaresaHurryState();
        state.BeginAttempt(default);
        Assert.False(state.Observe(One, true, 100));
        state.BeginAttempt(new VaresaCharges(VaresaChargeDot.Unknown, VaresaChargeDot.Depleted));
        Assert.False(state.Observe(One, true, 400)); // 未知→亮、既有灰点没有变化，不能确认本次消耗。
        Assert.False(state.Observe(Empty, true, 500)); // 未知→灰同样不是已证实的消耗。
    }
}
