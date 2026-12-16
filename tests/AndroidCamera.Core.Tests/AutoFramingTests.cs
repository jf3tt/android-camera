using AndroidCamera.Core.Video;
using Microsoft.Extensions.Logging.Abstractions;

namespace AndroidCamera.Core.Tests;

public class FramingGeometryTests
{
    private static readonly FrameSize Hd = new(1280, 720);
    private static readonly CropRect All = CropRect.Full(Hd);
    private static readonly FramingOptions Medium = new(0.5, 2.0);

    private static FaceBox Face(double x, double y, double w, double h) => new(x, y, w, h, 0.99f);

    private static void AssertInside(CropRect crop, CropRect bounds)
    {
        const double e = 1e-6;
        Assert.True(crop.X >= bounds.X - e && crop.Y >= bounds.Y - e, $"{crop} starts outside {bounds}");
        Assert.True(crop.Right <= bounds.Right + e && crop.Bottom <= bounds.Bottom + e, $"{crop} ends outside {bounds}");
    }

    private static void AssertFrameShape(CropRect crop) => Assert.Equal(16.0 / 9, crop.Width / crop.Height, 6);

    [Fact]
    public void NobodyMeansTheWholeFrame() => Assert.Equal(All, FramingGeometry.Target([], Hd, All, Medium));

    [Fact]
    public void ACentredFaceIsFramedWithItsHeadAndShouldersAndTheMinimumMargin()
    {
        var face = Face(600, 250, 80, 100);
        foreach (var tightness in new[] { 0.0, 0.5, 1.0 })
        {
            var crop = FramingGeometry.Target([face], Hd, All, new FramingOptions(tightness, 3.0));
            AssertFrameShape(crop);
            AssertInside(crop, All);
            var subject = FramingGeometry.SubjectBox([face]);
            double margin = FramingGeometry.MinimumMargin * subject.Height;
            Assert.True(crop.Y <= subject.Y - margin + 1e-6 && crop.Bottom >= subject.Bottom + margin - 1e-6, $"vertical margin at {tightness}");
            Assert.True(crop.X <= subject.X - margin + 1e-6 && crop.Right >= subject.Right + margin - 1e-6, $"horizontal margin at {tightness}");
            Assert.Equal(subject.CenterX, crop.CenterX, 6);
            Assert.True(crop.Y < face.Y, "the head stays in the picture");
        }
    }

    [Fact]
    public void TighterFramesCloserAndZoomNeverExceedsTheLimit()
    {
        var face = Face(620, 300, 40, 50); // far away: wants more zoom than allowed
        var loose = FramingGeometry.Target([face], Hd, All, new FramingOptions(0, 4));
        var tight = FramingGeometry.Target([face], Hd, All, new FramingOptions(1, 4));
        Assert.True(tight.Height < loose.Height);
        foreach (var max in new[] { 1.2, 2.0, 3.0 })
        {
            var crop = FramingGeometry.Target([face], Hd, All, new FramingOptions(1, max));
            Assert.Equal(max, crop.ZoomOf(Hd), 6);
        }
        Assert.Equal(All, FramingGeometry.Target([face], Hd, All, new FramingOptions(1, 1)));
    }

    [Fact]
    public void AFaceTooCloseForAnyZoomGetsTheWholeFrame()
    {
        var crop = FramingGeometry.Target([Face(400, 50, 450, 560)], Hd, All, Medium);
        Assert.Equal(All, crop);
    }

    [Theory]
    [InlineData(0, 300)]      // left edge
    [InlineData(1240, 300)]   // right edge
    [InlineData(600, 0)]      // top edge
    [InlineData(600, 680)]    // bottom edge
    [InlineData(1240, 680)]   // corner
    public void AFaceAtTheBorderKeepsTheCropInsideTheFrame(double x, double y)
    {
        var face = Face(x, y, 40, 40);
        var crop = FramingGeometry.Target([face], Hd, All, Medium);
        AssertFrameShape(crop);
        AssertInside(crop, All);
        Assert.True(crop.Height < Hd.Height, "it still zooms");
        Assert.True(crop.X <= face.X && crop.Right >= face.Right && crop.Y <= face.Y && crop.Bottom >= face.Bottom, "the face stays in view");
    }

    [Fact]
    public void PeopleSideBySideAreAllFramed()
    {
        FaceBox left = Face(300, 250, 70, 90), right = Face(850, 260, 60, 80);
        var crop = FramingGeometry.Target([left, right], Hd, All, Medium);
        Assert.Equal(2, FramingGeometry.SelectSubjects([left, right]).Count);
        Assert.True(crop.X <= left.X && crop.Right >= right.Right, "both faces are in view");
        AssertInside(crop, All);
    }

    [Fact]
    public void SomeoneFarBehindIsNotFramed()
    {
        FaceBox near = Face(600, 250, 100, 120), far = Face(100, 100, 30, 36);
        Assert.Equal([near], FramingGeometry.SelectSubjects([far, near]));
        Assert.Equal(FramingGeometry.Target([near], Hd, All, Medium), FramingGeometry.Target([far, near], Hd, All, Medium));
    }

    [Fact]
    public void TheCropStaysOffLetterboxBarsWhenTheZoomAllows()
    {
        var content = new CropRect(0, 90, 1280, 540); // a wider picture letterboxed into 16:9
        var crop = FramingGeometry.Target([Face(620, 100, 60, 75)], Hd, content, new FramingOptions(0.5, 3));
        AssertInside(crop, content);
        AssertFrameShape(crop);

        // A portrait picture cannot be filled within a 2x zoom: centred on it, inside the frame.
        var portrait = new CropRect(437, 0, 406, 720);
        var wide = FramingGeometry.Target([Face(600, 200, 80, 100)], Hd, portrait, new FramingOptions(0.5, 2));
        AssertInside(wide, All);
        Assert.Equal(portrait.CenterX, wide.CenterX, 6);
    }

    [Fact]
    public void ConstrainMovesAndShrinksIntoTheFrame()
    {
        var c = FramingGeometry.Constrain(new CropRect(-100, -50, 640, 360), Hd, All);
        Assert.Equal(new CropRect(0, 0, 640, 360), c);
        var big = FramingGeometry.Constrain(new CropRect(10, 10, 2560, 1440), Hd, All);
        Assert.Equal(All, big);
    }

    [Fact]
    public void LetterboxBarsAreFoundOnlyWhenSymmetric()
    {
        var size = new FrameSize(64, 36);
        var frame = Filled(size, 120);
        Assert.Equal(CropRect.Full(size), FramingGeometry.FindContent(frame, size));

        PaintRows(frame, size, 0, 4, 0);
        Assert.Equal(CropRect.Full(size), FramingGeometry.FindContent(frame, size)); // a dark top only: a dark scene

        PaintRows(frame, size, 32, 36, 0);
        Assert.Equal(new CropRect(0, 4, 64, 28), FramingGeometry.FindContent(frame, size));

        Assert.Equal(CropRect.Full(size), FramingGeometry.FindContent(new byte[size.FrameBytes], size)); // a covered lens
    }

    internal static byte[] Filled(FrameSize size, byte value)
    {
        var frame = new byte[size.FrameBytes];
        Array.Fill(frame, value);
        return frame;
    }

    private static void PaintRows(byte[] frame, FrameSize size, int from, int to, byte value) =>
        Array.Fill(frame, value, from * size.Width * 3, (to - from) * size.Width * 3);
}

public class FramingMotionTests
{
    private static readonly FrameSize Hd = new(1280, 720);
    private static readonly CropRect All = CropRect.Full(Hd);
    private static readonly CropRect Target = CropRect.FromCenter(500, 300, 640, 360);
    private const double Dt = 1 / 30.0;

    private static List<CropRect> Run(FramingMotion motion, int frames, double speed = 0.5)
    {
        var path = new List<CropRect>();
        for (int i = 0; i < frames; i++) path.Add(motion.Step(Dt, speed));
        return path;
    }

    [Fact]
    public void TheCropGlidesToItsTargetWithoutOvershootAndThenStops()
    {
        var motion = new FramingMotion(Hd);
        motion.Observe(Target, All, 0);
        var path = Run(motion, 150);
        for (int i = 1; i < path.Count; i++)
        {
            Assert.True(path[i].Height <= path[i - 1].Height + 1e-9, "the zoom only grows");
            Assert.True(path[i].CenterX <= path[i - 1].CenterX + 1e-9, "the crop moves one way");
            Assert.True(path[i].Height >= Target.Height - 1e-9, "no overshoot");
        }
        Assert.True(path[3].Height > Target.Height + 50, "not a jump");
        Assert.Equal(Target, path[^1]);
        Assert.Equal(Target, motion.Step(Dt, 0.5)); // stays put once there
    }

    [Fact]
    public void FasterSpeedArrivesSooner()
    {
        int FramesToArrive(double speed)
        {
            var motion = new FramingMotion(Hd);
            motion.Observe(Target, All, 0);
            for (int i = 1; i < 1000; i++)
                if (motion.Step(Dt, speed) == Target) return i;
            return int.MaxValue;
        }
        Assert.True(FramesToArrive(1) < FramesToArrive(0.5));
        Assert.True(FramesToArrive(0.5) < FramesToArrive(0));
    }

    [Fact]
    public void SmallMovementsInsideTheDeadZoneDoNotMoveTheCrop()
    {
        var motion = new FramingMotion(Hd);
        motion.Observe(Target, All, 0);
        Run(motion, 200);
        var nudged = Target with { X = Target.X + 0.05 * Target.Width, Height = Target.Height };
        motion.Observe(nudged, All, 1);
        Assert.Equal(Target, motion.Target);
        Assert.Equal(Target, motion.Step(Dt, 0.5));

        var moved = Target with { X = Target.X + 0.2 * Target.Width };
        motion.Observe(moved, All, 2);
        Assert.Equal(moved, motion.Target);
    }

    [Fact]
    public void NobodyForAWhileEasesBackToTheWholeFrame()
    {
        var motion = new FramingMotion(Hd);
        motion.Observe(Target, All, 0);
        Run(motion, 200);
        motion.Observe(null, All, FramingMotion.HoldSeconds - 0.1);
        Assert.Equal(Target, motion.Target); // held: a face turned away briefly does not reset the framing
        motion.Observe(null, All, FramingMotion.HoldSeconds + 0.1);
        Assert.Equal(All, motion.Target);
        var path = Run(motion, 400);
        Assert.True(path[2].Height < 700, "eases out rather than jumping");
        Assert.Equal(All, path[^1]);
        Assert.True(motion.AtRest);
    }

    [Fact]
    public void ReleaseAndResetReturnToTheWholeFrame()
    {
        var motion = new FramingMotion(Hd);
        motion.Observe(Target, All, 0);
        Run(motion, 10);
        motion.Release();
        Assert.False(motion.AtRest);
        Run(motion, 400);
        Assert.True(motion.AtRest);

        motion.Observe(Target, All, 0);
        Run(motion, 10);
        motion.Reset();
        Assert.True(motion.AtRest);
        Assert.Equal(All, motion.Current);
    }

    [Fact]
    public void TheSameInputsGiveTheSamePath()
    {
        List<CropRect> Path()
        {
            var motion = new FramingMotion(Hd);
            var path = new List<CropRect>();
            for (int i = 0; i < 120; i++)
            {
                if (i % 4 == 0) motion.Observe(CropRect.FromCenter(400 + i * 3, 300, 640, 360), All, i * Dt);
                path.Add(motion.Step(Dt, 0.7));
            }
            return path;
        }
        Assert.Equal(Path(), Path());
    }

    [Fact]
    public void ALongStallDoesNotFlingTheCrop()
    {
        var motion = new FramingMotion(Hd);
        motion.Observe(Target, All, 0);
        var crop = motion.Step(30, 1);
        Assert.True(crop.Height > Target.Height, "a 30 s gap counts as a short step");
        Assert.True(crop.X >= 0 && crop.Right <= Hd.Width);
    }
}

public class CropScalerTests
{
    private static byte[] Gradient(FrameSize size)
    {
        var frame = new byte[size.FrameBytes];
        for (int y = 0; y < size.Height; y++)
            for (int x = 0; x < size.Width; x++)
            {
                int i = 3 * (y * size.Width + x);
                frame[i] = (byte)(x * 10);
                frame[i + 1] = (byte)(y * 10);
                frame[i + 2] = 200;
            }
        return frame;
    }

    [Fact]
    public void TheWholeFrameIsUnchanged()
    {
        var size = new FrameSize(8, 6);
        var frame = Gradient(size);
        Assert.Equal(frame, new CropScaler(size).Apply(frame, CropRect.Full(size)));
    }

    [Fact]
    public void ACentredHalfIsScaledUpBilinearly()
    {
        var size = new FrameSize(8, 4);
        var frame = Gradient(size);
        var output = new CropScaler(size).Apply(frame, new CropRect(2, 1, 4, 2));
        // Output pixel x samples source x = 2 + (x + 0.5) / 2 - 0.5: 1.75, 2.25, ... 5.25.
        byte[] expectedBlue = [18, 23, 28, 33, 38, 43, 48, 53];
        for (int x = 0; x < 8; x++) Assert.Equal(expectedBlue[x], output[3 * x]);
        byte[] expectedGreen = [8, 13, 18, 23]; // rows: source y = 0.75, 1.25, 1.75, 2.25
        for (int y = 0; y < 4; y++) Assert.Equal(expectedGreen[y], output[3 * (y * 8) + 1]);
        Assert.All(Enumerable.Range(0, 32), p => Assert.Equal(200, output[3 * p + 2]));
    }

    [Fact]
    public void ACropAtTheEdgeRepeatsTheEdgePixelInsteadOfReadingOutside()
    {
        var size = new FrameSize(8, 4);
        var frame = Gradient(size);
        var output = new CropScaler(size).Apply(frame, new CropRect(4, 2, 4, 2));
        Assert.Equal(70, output[3 * 7]);             // the last column, clamped
        Assert.Equal(30, output[3 * (3 * 8) + 1]);   // the last row, clamped
    }
}

public class CropScalerReferenceTests
{
    /// <summary>The same fixed-point bilinear sampling, one pixel at a time.</summary>
    private static byte Reference(byte[] frame, FrameSize size, CropRect crop, int x, int y, int c)
    {
        static (int, int) Sample(double p, int n)
        {
            p = Math.Clamp(p, 0, n - 1);
            int first = (int)p, f = (int)Math.Round((p - first) * 256);
            return f >= 256 ? (Math.Min(first + 1, n - 1), 0) : (first, f);
        }
        var (x0, fx) = Sample(crop.X + (x + 0.5) * crop.Width / size.Width - 0.5, size.Width);
        var (y0, fy) = Sample(crop.Y + (y + 0.5) * crop.Height / size.Height - 0.5, size.Height);
        int x1 = Math.Min(x0 + 1, size.Width - 1), y1 = Math.Min(y0 + 1, size.Height - 1);
        int Row(int row) => frame[3 * (row * size.Width + x0) + c] * (256 - fx) + frame[3 * (row * size.Width + x1) + c] * fx;
        return fy == 0 ? (byte)((Row(y0) + 128) >> 8) : (byte)((Row(y0) * (256 - fy) + Row(y1) * fy + 32768) >> 16);
    }

    [Theory]
    [InlineData(0, 0, 64, 36)]
    [InlineData(10.3, 4.7, 32, 18)]
    [InlineData(31.9, 17.9, 32, 18)]
    [InlineData(0.25, 0.4, 21.3, 12)]
    public void EveryPixelMatchesTheReference(double x, double y, double w, double h)
    {
        var size = new FrameSize(64, 36); // wide enough for the vector path
        var random = new Random(42);
        var frame = new byte[size.FrameBytes];
        random.NextBytes(frame);
        var crop = new CropRect(x, y, w, h);
        var output = new CropScaler(size).Apply(frame, crop);
        for (int py = 0; py < size.Height; py++)
            for (int px = 0; px < size.Width; px++)
                for (int c = 0; c < 3; c++)
                    Assert.Equal(Reference(frame, size, crop, px, py, c), output[3 * (py * size.Width + px) + c]);
    }
}

public class FaceDetectionTests
{
    [Fact]
    public void ConfidentBoxesAreKeptScaledAndDeduplicated()
    {
        var scores = new float[2 * 5];
        var boxes = new float[4 * 5];
        void Set(int i, float score, float x1, float y1, float x2, float y2)
        {
            scores[2 * i + 1] = score;
            boxes[4 * i] = x1; boxes[4 * i + 1] = y1; boxes[4 * i + 2] = x2; boxes[4 * i + 3] = y2;
        }
        Set(0, 0.95f, 0.40f, 0.10f, 0.60f, 0.60f);
        Set(1, 0.90f, 0.41f, 0.11f, 0.61f, 0.61f);  // the same face again
        Set(2, 0.50f, 0.00f, 0.00f, 0.20f, 0.20f);  // not confident
        Set(3, float.NaN, 0.7f, 0.1f, 0.8f, 0.3f);  // garbage
        Set(4, 0.80f, 0.70f, 0.20f, 1.20f, 0.50f);  // runs off the edge: clamped
        var faces = FaceDetection.Decode(scores, boxes, new FrameSize(1000, 500));
        Assert.Equal(2, faces.Count);
        Assert.Equal(new FaceBox(400, 50, 200, 250, 0.95f), faces[0] with { X = Math.Round(faces[0].X), Y = Math.Round(faces[0].Y), Width = Math.Round(faces[0].Width), Height = Math.Round(faces[0].Height) });
        Assert.Equal(1000, faces[1].Right, 3);
    }

    [Fact]
    public void TheInputIsSampledAndNormalizedToRgbPlanes()
    {
        var size = new FrameSize(640, 480);
        var frame = FramingGeometryTests.Filled(size, 0);
        for (int p = 0; p < size.Width * size.Height; p++)
        {
            frame[3 * p] = 255;   // blue
            frame[3 * p + 2] = 127; // red
        }
        var sample = new byte[FaceDetection.InputPixels * 3];
        FaceDetection.Sample(frame, size, sample);
        var input = new float[3 * FaceDetection.InputPixels];
        FaceDetection.Normalize(sample, input);
        Assert.Equal(0f, input[0]);                                    // red plane
        Assert.Equal(-127 / 128f, input[FaceDetection.InputPixels]);   // green plane
        Assert.Equal(1f, input[2 * FaceDetection.InputPixels + 5]);    // blue plane
    }
}

public class AutoFramingTests
{
    private static readonly FrameSize Size = new(320, 180);
    private static readonly Preferences On = Preferences.Defaults with { AutoFraming = true, FramingSpeed = 100 };

    /// <summary>Reports one face in the middle of the left half, or throws.</summary>
    private sealed class FakeDetector(Exception? fail = null) : IFaceDetector
    {
        public int Calls;
        public bool Disposed;
        public void Detect(float[] input, float[] scores, float[] boxes)
        {
            Interlocked.Increment(ref Calls);
            if (fail != null) throw fail;
            Array.Clear(scores);
            scores[1] = 0.99f;
            boxes[0] = 0.20f; boxes[1] = 0.30f; boxes[2] = 0.28f; boxes[3] = 0.45f;
        }
        public void Dispose() => Disposed = true;
    }

    private static byte[] Frame()
    {
        var frame = new byte[Size.FrameBytes];
        for (int i = 0; i < frame.Length; i++) frame[i] = (byte)(i * 7 % 251);
        return frame;
    }

    [Fact]
    public async Task FramesThePersonWithoutBlockingAndReturnsToTheWholePictureWhenTurnedOff()
    {
        var detector = new FakeDetector();
        var errors = new List<string>();
        var framing = new AutoFraming(Size, () => detector, NullLogger.Instance, errors.Add);
        var frame = Frame();
        Assert.Equal(frame, framing.Process(frame, On).ToArray()); // nothing found yet: unchanged
        var limit = DateTime.UtcNow.AddSeconds(5);
        while (framing.Process(frame, On).SequenceEqual(frame) || framing.Status.Zoom < 1.2)
        {
            Assert.True(DateTime.UtcNow < limit, "expected a crop");
            await Task.Delay(5);
        }
        Assert.True(framing.Status.Active);
        Assert.Equal(1, framing.Status.Faces);
        Assert.True(framing.Status.Zoom > 1);

        var off = On with { AutoFraming = false };
        limit = DateTime.UtcNow.AddSeconds(10);
        while (!framing.Process(frame, off).SequenceEqual(frame))
        {
            Assert.True(DateTime.UtcNow < limit, "expected the whole picture again");
            await Task.Delay(5);
        }
        Assert.False(framing.Status.Active);
        framing.Dispose();
        Assert.True(detector.Disposed);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task ADetectorErrorTurnsAutoFramingOffOnceAndFramesPassThrough()
    {
        var detector = new FakeDetector(new InvalidOperationException("model broke"));
        var errors = new List<string>();
        using var framing = new AutoFraming(Size, () => detector, NullLogger.Instance, e => { lock (errors) errors.Add(e); });
        var frame = Frame();
        var limit = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            Assert.Equal(frame, framing.Process(frame, On).ToArray());
            lock (errors) if (errors.Count > 0) break;
            Assert.True(DateTime.UtcNow < limit, "expected an error");
            await Task.Delay(5);
        }
        for (int i = 0; i < 20; i++) Assert.Equal(frame, framing.Process(frame, On).ToArray());
        Assert.Equal(["model broke"], errors);
        Assert.Equal(1, detector.Calls);
        Assert.False(framing.Status.Active);
    }

    [Fact]
    public async Task AFailingModelLoadIsReportedToo()
    {
        var errors = new List<string>();
        using var framing = new AutoFraming(Size, () => throw new FileNotFoundException("no model"), NullLogger.Instance,
            e => { lock (errors) errors.Add(e); });
        var frame = Frame();
        var limit = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            Assert.Equal(frame, framing.Process(frame, On).ToArray());
            lock (errors) if (errors.Count > 0) break;
            Assert.True(DateTime.UtcNow < limit, "expected an error");
            await Task.Delay(5);
        }
        Assert.Equal(["no model"], errors);
    }
}

public class AutoFramingPreferencesTests
{
    [Fact]
    public void DefaultsAreOffAndChangesNeverRestartTheStream()
    {
        var d = Preferences.Defaults;
        Assert.False(d.AutoFraming);
        Assert.Equal((50, 50, 200), (d.FramingTightness, d.FramingSpeed, d.FramingMaxZoom));
        var on = d with { AutoFraming = true, FramingTightness = 80, FramingSpeed = 10, FramingMaxZoom = 300 };
        Assert.True(on.IsValid());
        Assert.Equal(d.StreamPart, on.StreamPart);
        Assert.Equal(on, d.WithAutoFraming(on));
        Assert.Equal(d, on.WithAutoFraming(d));
        Assert.Equal(d, d.WithPanel(on).WithAutoFraming(d)); // the Picture panel does not carry auto framing
    }

    [Theory]
    [InlineData(-1, 50, 200)]
    [InlineData(101, 50, 200)]
    [InlineData(50, -1, 200)]
    [InlineData(50, 101, 200)]
    [InlineData(50, 50, 110)]
    [InlineData(50, 50, 310)]
    public void OutOfRangeValuesAreInvalid(int tightness, int speed, int maxZoom) =>
        Assert.False((Preferences.Defaults with { FramingTightness = tightness, FramingSpeed = speed, FramingMaxZoom = maxZoom }).IsValid());

    [Fact]
    public void AnOlderSettingsFileLoadsWithAutoFramingOffAndTheNewValuesRoundTrip()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ac-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, "{\"Rate\":10,\"BackgroundBlur\":true}");
            var store = new JsonPreferencesStore(path, null, NullLogger<JsonPreferencesStore>.Instance);
            var legacy = store.Load();
            Assert.False(legacy.AutoFraming);
            Assert.Equal(200, legacy.FramingMaxZoom);
            var changed = legacy with { AutoFraming = true, FramingTightness = 70, FramingSpeed = 30, FramingMaxZoom = 250 };
            store.Save(changed);
            Assert.Equal(changed, store.Load());
        }
        finally { Directory.Delete(dir, true); }
    }
}

public class AutoFramingControllerTests
{
    private sealed class CentreFace(bool fail) : IFaceDetector
    {
        public void Detect(float[] input, float[] scores, float[] boxes)
        {
            if (fail) throw new InvalidOperationException("detector crashed");
            Array.Clear(scores);
            scores[1] = 0.99f;
            boxes[0] = 0.45f; boxes[1] = 0.30f; boxes[2] = 0.55f; boxes[3] = 0.50f;
        }
        public void Dispose() { }
    }

    [Fact]
    public async Task TogglingAutoFramingKeepsTheSourceAndVirtualCameraOpen()
    {
        await using var rig = new CameraRig(Preferences.Defaults, null, CameraRig.StreamFor(-1, null));
        rig.Camera.CreateFaceDetector = () => new CentreFace(false);
        rig.Camera.RequestStart();
        await rig.WaitStateAsync(StreamState.Streaming);
        foreach (var enable in new[] { true, false, true })
        {
            await rig.Camera.UpdateAsync(p => p with { AutoFraming = enable, FramingTightness = 80 });
            var frames = rig.Sink.Frames;
            await rig.WaitForAsync(() => rig.Sink.Frames > frames + 2, "frames after toggle");
            if (enable) await rig.WaitForAsync(() => rig.Camera.AutoFramingStatus.Active, "auto framing running");
            Assert.Equal(1, rig.Calls);
            Assert.Equal(1, rig.Sink.Opens);
            Assert.Equal(0, rig.Sink.Closed);
        }
        await rig.WaitForAsync(() => rig.Camera.AutoFramingStatus.Faces == 1, "a face framed");
    }

    [Fact]
    public async Task AFailureTurnsTheSettingOffAndTheStreamContinues()
    {
        await using var rig = new CameraRig(Preferences.Defaults, null, CameraRig.StreamFor(-1, null));
        rig.Camera.CreateFaceDetector = () => new CentreFace(true);
        string? reason = null;
        rig.Camera.AutoFramingFailed += r => reason = r;
        rig.Camera.RequestStart();
        await rig.WaitStateAsync(StreamState.Streaming);
        await rig.Camera.UpdateAsync(p => p with { AutoFraming = true });
        await rig.WaitForAsync(() => !rig.Camera.Current.AutoFraming, "auto framing turned off");
        Assert.Equal("detector crashed", reason);
        Assert.False(rig.Saved[^1].AutoFraming);
        var frames = rig.Sink.Frames;
        await rig.WaitForAsync(() => rig.Sink.Frames > frames + 2, "frames after the failure");
        Assert.Equal(StreamState.Streaming, rig.Camera.Status.State);
        Assert.Equal(1, rig.Calls);
    }
}
