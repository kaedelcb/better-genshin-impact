using System.Windows.Media;
using System.Windows.Media.Imaging;
using BgiCoordinatorServer.Models;
using MultiplayerHoeingAssistant.Services;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public class MemberAvatarPicturesTests
{
    [Fact]
    public async Task EmbeddedCatalogAndCustomCropProduceFixedSizeImages()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var choices = MemberAvatarCatalog.Choices;
                Assert.True(choices.Count >= 128);
                Assert.Equal(choices.Count, choices.Select(c => c.Id).Distinct().Count());
                foreach (var choice in choices)
                {
                    var image = MemberAvatarPictures.Character(choice.Id);
                    Assert.Equal(128, image.PixelWidth);
                    Assert.Equal(128, image.PixelHeight);
                    Assert.True(image.IsFrozen);
                    Assert.True(MemberAvatarCatalog.ValidRing(choice.Ring));
                }
                // The right half is opaque red; shifting a square crop completely to the right selects it.
                var pixels = new byte[256 * 128 * 4];
                for (var y = 0; y < 128; y++)
                    for (var x = 0; x < 256; x++)
                    {
                        var i = (y * 256 + x) * 4;
                        pixels[i + (x < 128 ? 0 : 2)] = 255;
                        pixels[i + 3] = 255;
                    }
                var source = BitmapSource.Create(256, 128, 96, 96, PixelFormats.Bgra32, null, pixels, 256 * 4);
                var crop = MemberAvatarPictures.Crop(source, 1, 1, .5);
                Assert.Equal(128, crop.PixelWidth); Assert.Equal(128, crop.PixelHeight);
                var rgba = MemberAvatarPictures.Pixels(crop);
                Assert.Equal(MemberAvatarCatalog.PixelBytes, rgba.Length);
                Assert.Equal(new byte[] { 255, 0, 0, 255 }, rgba[..4]);
                var zoom = MemberAvatarPictures.Crop(source, 2, 0, .5);
                Assert.Equal(new byte[] { 0, 0, 255, 255 }, MemberAvatarPictures.Pixels(zoom)[..4]);
                completion.TrySetResult();
            }
            catch (Exception ex) { completion.TrySetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.IsBackground = true; thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }
}
