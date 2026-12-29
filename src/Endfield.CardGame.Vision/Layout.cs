// SPDX-License-Identifier: AGPL-3.0-only
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Endfield.CardGame.Core;
using OpenCvSharp;

namespace Endfield.CardGame.Vision;

public readonly record struct Region(double X, double Y, double Width, double Height)
{
    public static Region Frame => new(0,0,1,1);
    public bool Valid => X >= 0 && Y >= 0 && Width > 0 && Height > 0 && X + Width <= 1.00001 && Y + Height <= 1.00001;
    public Region Within(Region outer) => new(outer.X + X * outer.Width, outer.Y + Y * outer.Height,
        Width * outer.Width, Height * outer.Height);

    public Rect Pixels(int width, int height)
    {
        int left = (int)Math.Round(X * width), top = (int)Math.Round(Y * height);
        return new(left, top, Math.Max(1, (int)Math.Round((X + Width) * width) - left),
            Math.Max(1, (int)Math.Round((Y + Height) * height) - top));
    }
}

public enum Area { Frame, Bottom, LeftInfo, RightInfo, SelfInfo, Left, Right, Self, Hand, Pass, Play }

public sealed record Layout
{
    public const double ReferenceAspect = 1920d / 1080d;

    // Client width divided by height of the frame being mapped. The game draws
    // its table for 16:9 and centers that area when the window has another
    // shape (1920x1200 = 16:10 gets 60 px of scene above and below), so the
    // capture is cropped to the largest centered 16:9 region instead of being
    // stretched: stretching moves every counter and button off its reference spot.
    [JsonIgnore] public double Aspect { get; init; } = ReferenceAspect;

    // Non-black area found in the current capture (black bars are excluded).
    // When present and no manual Frame override is saved, it is the base of the
    // recognition area, so letterboxed or off-centre game content still maps
    // exactly onto the 1920x1080 reference table.
    [JsonIgnore] public Region? Content { get; init; }

    public static readonly IReadOnlyDictionary<Area, (string Name, Rect Box)> Zones =
        new Dictionary<Area, (string, Rect)>
        {
            [Area.Frame] = ("整幅牌桌 · 识别区域", new(0,0,1920,1080)),
            [Area.Bottom] = ("顶部三张底牌", new(842,65,334,133)),
            [Area.LeftInfo] = ("左侧身份和余数", new(136,568,274,92)),
            [Area.RightInfo] = ("右侧身份和余数", new(1510,568,274,92)),
            [Area.SelfInfo] = ("本人身份和余数", new(875,851,170,62)),
            [Area.Left] = ("左侧出牌和时钟", new(460,310,500,184)),
            [Area.Right] = ("右侧出牌和时钟", new(960,310,500,184)),
            [Area.Self] = ("本人出牌和时钟", new(470,499,980,148)),
            [Area.Hand] = ("本人手牌", new(428,647,1064,204)),
            [Area.Pass] = ("左下过牌按钮", new(0,942,492,96)),
            [Area.Play] = ("右下出牌按钮", new(1435,942,485,96))
        };

    // Overrides are always stored in fractions of the uncropped capture.
    public Dictionary<Area, Region> Overrides { get; init; } = [];
    public Region Get(Area area)
    {
        if (Overrides.TryGetValue(area, out var region) && region.Valid) return region;
        if (area == Area.Frame) return FrameRegion();
        var rect = Zones[area].Box;
        return new Region(rect.X/1920d, rect.Y/1080d, rect.Width/1920d, rect.Height/1080d).Within(Get(Area.Frame));
    }

    private Region FrameRegion()
    {
        var full = Overrides.TryGetValue(Area.Frame, out var region) && region.Valid ? region
            : Content is { Valid: true } content ? content
            : Region.Frame;
        if (!(Aspect > 0) || !double.IsFinite(Aspect)) return full;
        double aspect = Aspect * full.Width / full.Height;
        if (Math.Abs(aspect - ReferenceAspect) < .002) return full;
        if (aspect < ReferenceAspect)
        {
            // Taller than 16:9: keep the full width and trim the scene above and below.
            double height = Math.Min(full.Height, full.Width * Aspect / ReferenceAspect);
            return new(full.X, full.Y + (full.Height - height) / 2, full.Width, height);
        }
        // Wider than 16:9: keep the full height and trim the sides.
        double width = Math.Min(full.Width, full.Height * ReferenceAspect / Aspect);
        return new(full.X + (full.Width - width) / 2, full.Y, width, full.Height);
    }

    public PointF Map(Area area, double x, double y)
    {
        var r = Get(area);
        var zone = Zones[area].Box;
        return new(r.X + (x - zone.X) * r.Width / zone.Width, r.Y + (y - zone.Y) * r.Height / zone.Height);
    }

    // Find the non-black content rectangle of a capture. The game renders a
    // 16:9 table and letterboxes it (for example 60 px of black above and below
    // inside a 1920x1200 client). Detects full black rows/columns at the four
    // edges on a 480-wide grayscale probe; returns null for a clean full frame.
    public static Region? DetectContent(Mat image)
    {
        if (image.Empty() || image.Width < 160 || image.Height < 90) return null;
        const int probeWidth = 480;
        int probeHeight = Math.Max(16, (int)Math.Round(probeWidth * (double)image.Height / image.Width));
        using var gray = image.Channels() == 1 ? image.Clone() : image.CvtColor(ColorConversionCodes.BGR2GRAY);
        using var probe = new Mat();
        Cv2.Resize(gray, probe, new Size(probeWidth, probeHeight), 0, 0, InterpolationFlags.Area);
        var pixels = new byte[probeWidth * probeHeight];
        Marshal.Copy(probe.Data, pixels, 0, pixels.Length);
        var rowDark = new bool[probeHeight];
        var colDark = new bool[probeWidth];
        Array.Fill(rowDark, true);
        Array.Fill(colDark, true);
        for (int y = 0; y < probeHeight; y++)
        {
            int row = y * probeWidth;
            for (int x = 0; x < probeWidth; x++)
            {
                if (pixels[row + x] <= 4) continue;
                rowDark[y] = false;
                colDark[x] = false;
            }
        }
        int top = 0, bottom = probeHeight - 1, left = 0, right = probeWidth - 1;
        while (top <= bottom && rowDark[top]) top++;
        while (bottom >= top && rowDark[bottom]) bottom--;
        while (left <= right && colDark[left]) left++;
        while (right >= left && colDark[right]) right--;
        int width = right - left + 1, height = bottom - top + 1;
        if (width < probeWidth * .4 || height < probeHeight * .4) return null;
        if (left == 0 && top == 0 && width == probeWidth && height == probeHeight) return null;
        return new Region(left / (double)probeWidth, top / (double)probeHeight,
            width / (double)probeWidth, height / (double)probeHeight);
    }

    public Mat Normalize(Mat frame)
    {
        using var source = frame[Get(Area.Frame).Pixels(frame.Width, frame.Height)];
        var result = source.Resize(new Size(1920,1080));
        foreach (var (area, box) in Overrides)
        {
            if (area == Area.Frame || !box.Valid || !Zones.TryGetValue(area, out var zone)) continue;
            using var crop = frame[box.Pixels(frame.Width, frame.Height)];
            using var dest = result[zone.Box];
            Cv2.Resize(crop, dest, dest.Size());
        }
        return result;
    }
}
