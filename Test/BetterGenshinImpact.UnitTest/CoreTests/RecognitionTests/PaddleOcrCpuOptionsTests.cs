using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Recognition.ONNX;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.ML.OnnxRuntime;

namespace BetterGenshinImpact.UnitTest.CoreTests.RecognitionTests;

public sealed class PaddleOcrCpuOptionsTests
{
    [Theory]
    [InlineData(false, ExecutionMode.ORT_SEQUENTIAL, 1)]
    [InlineData(true, ExecutionMode.ORT_PARALLEL, 0)]
    public void CustomOptions_AreAppliedToAllPaddleModels(bool parallel, ExecutionMode mode, int interOp)
    {
        var factory = new BgiOnnxSessionFactory(NullLogger<BgiOnnxFactory>.Instance,
            ResolvedInferenceRuntime.Cpu() with
            {
                PaddleOcrCpu = new()
                {
                    Mode = PaddleOcrCpuMode.Custom,
                    DetectionThreads = 1,
                    RecognitionThreads = 0,
                    InterOpThreads = 0,
                    ParallelExecution = parallel,
                    AllowSpinning = false
                }
            });

        // 所有已注册 PPOCR 版本及语言变体都应使用同一套 CPU 参数。
        foreach (var model in BgiOnnxModel.GetAll()
                     .Where(model => model.Name.StartsWith("PpOcr", StringComparison.Ordinal)))
        {
            using var options = new SessionOptions();
            factory.ConfigurePaddleOcrCpu(options, model, true);
            Assert.Equal(model.Name.StartsWith("PpOcrDet", StringComparison.Ordinal) ? 1 : 0,
                options.IntraOpNumThreads);
            Assert.Equal(interOp, options.InterOpNumThreads);
            Assert.Equal(mode, options.ExecutionMode);
        }
    }

    [Fact]
    public void GameplayPriority_CapsDetAndRecThreadsAndDisablesSpinningByDefault()
    {
        var defaults = new PaddleOcrCpuOptions();
        var configDefaults = new PaddleOcrCpuConfig();
        Assert.False(defaults.AllowSpinning);
        Assert.False(configDefaults.AllowSpinning);

        var det = defaults.Resolve(true, 32);
        var rec = defaults.Resolve(false, 32);
        Assert.NotNull(det);
        Assert.NotNull(rec);
        Assert.Equal(4, det.IntraOpThreads);
        Assert.Equal(4, rec.IntraOpThreads);
        Assert.Equal(1, det.InterOpThreads);
        Assert.False(det.AllowSpinning);
    }

    [Fact]
    public void ConfigureCpuSessionOptions_RestrictsLightweightModelsAndDefaultZeroThreads()
    {
        var factory = new BgiOnnxSessionFactory(NullLogger<BgiOnnxFactory>.Instance,
            ResolvedInferenceRuntime.Cpu(0, new PaddleOcrCpuOptions { Mode = PaddleOcrCpuMode.FollowGlobal }));

        foreach (var model in new[]
                 {
                     BgiOnnxModel.BgiAvatarSide,
                     BgiOnnxModel.BgiQClassify,
                     BgiOnnxModel.BgiEClassify,
                     BgiOnnxModel.YapModelTraining
                 })
        {
            using var options = new SessionOptions();
            factory.ConfigureCpuSessionOptions(options, model, true);
            Assert.Equal(1, options.IntraOpNumThreads);
            Assert.Equal(1, options.InterOpNumThreads);
            Assert.Equal(ExecutionMode.ORT_SEQUENTIAL, options.ExecutionMode);
        }

        var expectedDefaultCap = Math.Clamp(Environment.ProcessorCount / 4, 2, 4);
        using var worldOptions = new SessionOptions();
        factory.ConfigureCpuSessionOptions(worldOptions, BgiOnnxModel.BgiWorld, true);
        Assert.Equal(expectedDefaultCap, worldOptions.IntraOpNumThreads);
        Assert.Equal(1, worldOptions.InterOpNumThreads);

        using var ocrDetOptions = new SessionOptions();
        factory.ConfigureCpuSessionOptions(ocrDetOptions, BgiOnnxModel.PaddleOcrDetV5, true);
        Assert.Equal(expectedDefaultCap, ocrDetOptions.IntraOpNumThreads);
        Assert.Equal(1, ocrDetOptions.InterOpNumThreads);
    }
}
