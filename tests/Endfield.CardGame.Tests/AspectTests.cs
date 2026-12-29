// SPDX-License-Identifier: AGPL-3.0-only
using System.Text.Json;
using Endfield.CardGame.Cloud;
using Endfield.CardGame.Core;
using Endfield.CardGame.Vision;
using OpenCvSharp;

namespace Endfield.CardGame.Tests;

public class AspectTests
{
    // The game centers its 16:9 table inside taller windows (1920x1200 = 16:10
    // adds 60 px of scene at the top and bottom). Stretching that capture to
    // 1920x1080 moves every counter and button off the reference coordinates.
    [Fact]
    public void SixteenTenCaptureIsCroppedAndMappedInsteadOfStretched()
    {
        var layout = new Layout { Aspect = 1920d / 1200d };
        var frame = layout.Get(Area.Frame);
        Assert.Equal(0, frame.X, 6);
        Assert.Equal(.05, frame.Y, 6);
        Assert.Equal(1, frame.Width, 6);
        Assert.Equal(.9, frame.Height, 6);

        var play = layout.Map(Area.Play, 1680, 987);
        Assert.Equal(1680 / 1920d, play.X, 4);
        Assert.Equal((987 + 60) / 1200d, play.Y, 4);
        Assert.Equal(700, Math.Round(layout.Map(Area.Hand, 800, 700).Y * 1200 - 60), 3);

        // Ultra-wide captures keep the full height and trim the sides.
        var wide = new Layout { Aspect = 2560d / 1080d };
        var wided = wide.Get(Area.Frame);
        Assert.Equal(.75, wided.Width, 6);
        Assert.Equal((1920 - 1440) / 2 / 1920d, wided.X, 6);
        Assert.Equal(1, wided.Height, 6);

        // 16:9 input is untouched.
        var normal = new Layout();
        Assert.Equal(Region.Frame, normal.Get(Area.Frame));
        Assert.Equal(987 / 1080d, normal.Map(Area.Play, 1680, 987).Y, 6);
    }

    [Fact]
    public void NormalizeTrimsBarsFromTallerCaptures()
    {
        using var taller = new Mat(1200, 1920, MatType.CV_8UC3, Scalar.All(0));
        Cv2.Rectangle(taller, new Rect(0, 60, 1920, 1080), Scalar.All(200), -1);
        using var result = new Layout { Aspect = 1.6 }.Normalize(taller);
        Assert.Equal(1920, result.Width);
        Assert.Equal(1080, result.Height);
        Assert.Equal((byte)200, result.At<Vec3b>(0, 0).Item0);
        Assert.Equal((byte)200, result.At<Vec3b>(1079, 1919).Item0);
    }

    [Fact]
    public void PaddedSixteenTenDeskStillReadsTheCards()
    {
        // Synthetic rank corners built from the shipped numerical features,
        // drawn 60 px lower inside a 1920x1200 capture.
        using var resource = typeof(Recognizer).Assembly.GetManifestResourceStream("Endfield.CardGame.Vision.Glyphs.json")!;
        var glyphs = JsonSerializer.Deserialize<Dictionary<string, byte[]>>(resource)!;
        using var image = new Mat(1200, 1920, MatType.CV_8UC3, Scalar.All(40));
        const int cx = 1152; // Seat.Right
        void Draw(string line, int y)
        {
            var ranks = Cards.Parse(line).Ranks(true).ToArray();
            int gap = 35, x = cx - 24 - gap * (ranks.Length - 1) / 2;
            Cv2.Rectangle(image, new Rect(x - 17, y - 5, gap * (ranks.Length - 1) + 83, 75), Scalar.All(245), -1);
            foreach (int r in ranks)
            {
                using var small = Mat.FromPixelData(11, 9, MatType.CV_8UC1,
                    glyphs["card" + (Cards.Names[r] == "10" ? "T" : Cards.Names[r])]);
                var size = new Size(22, 22);
                using var letter = small.Resize(size, 0, 0, InterpolationFlags.Linear);
                using var dest = image[new Rect(x - size.Width / 2, y, size.Width, size.Height)];
                using var binary = letter.Threshold(97, 240, ThresholdTypes.BinaryInv);
                Cv2.CvtColor(binary, dest, ColorConversionCodes.GRAY2BGR);
                x += gap;
            }
        }
        Draw("KQJ1098", 355 + 60);
        Draw("76", 390 + 60);
        var desk = new Recognizer().ReadDesk(image, new Layout(), Seat.Right);
        Assert.Equal(DeskKind.Cards, desk.Kind);
        Assert.Equal(Cards.Parse("KQJ109876"), desk.Cards);
    }

    [Fact]
    public void ContentDetectionFindsLetterboxedTable()
    {
        using var image = new Mat(1200, 1920, MatType.CV_8UC3, Scalar.All(0));
        Cv2.Rectangle(image, new Rect(0, 60, 1920, 1080), Scalar.All(120), -1);
        var content = Layout.DetectContent(image);
        Assert.NotNull(content);
        var r = content!.Value;
        Assert.Equal(0, r.X, 3);
        Assert.Equal(.05, r.Y, 3);
        Assert.Equal(1, r.Width, 3);
        Assert.Equal(.9, r.Height, 3);

        var layout = new Layout { Aspect = 1.6, Content = r };
        Assert.Equal(0, layout.Get(Area.Frame).X, 4);
        Assert.Equal(.05, layout.Get(Area.Frame).Y, 4);
        Assert.Equal((987 + 60) / 1200d, layout.Map(Area.Play, 1680, 987).Y, 3);
        Assert.Equal((1680 + 0) / 1920d, layout.Map(Area.Play, 1680, 987).X, 3);

        // A manually saved frame region beats automatic detection.
        var manual = layout with { Overrides = new() { [Area.Frame] = new Region(0, .1, 1, .8) } };
        Assert.Equal(.1, manual.Get(Area.Frame).Y, 4);
    }

    [Fact]
    public void ContentDetectionTrimsAsymmetricBars()
    {
        using var image = new Mat(1200, 1920, MatType.CV_8UC3, Scalar.All(0));
        // 32 px top bar, 88 px bottom bar, 1080 px of content.
        Cv2.Rectangle(image, new Rect(0, 32, 1920, 1080), Scalar.All(180), -1);
        var r = Layout.DetectContent(image)!.Value;
        Assert.Equal(32 / 1200d, r.Y, 3);
        Assert.Equal(1080 / 1200d, r.Height, 3);
        Assert.Equal(0, r.X, 3);
        Assert.Equal(1, r.Width, 3);
    }

    [Fact]
    public void ContentDetectionIgnoresFullFramesAndOnlyDarkFrames()
    {
        using var full = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(80));
        Assert.Null(Layout.DetectContent(full));
        using var black = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(0));
        Assert.Null(Layout.DetectContent(black));
    }
}
