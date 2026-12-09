using OpenCvSharp;

// 다람쥐 판을 영상이나 정지화면으로 한 장씩 풀어 보는 분석 도구.
// --squirrel-study 경로 [간격] 로 실행한다. 간격 1은 모든 프레임, 7은 약 8.5fps(실전 루프와 비슷)다.
static class SquirrelStudy
{
    public static int Run(string path, int step)
    {
        if (path.Contains(','))
            return RunStills(path.Split(','));
        path = Path.GetFullPath(path);
        if (!File.Exists(path))
        {
            Console.WriteLine("파일 없음 " + path);
            return 2;
        }
        if (int.TryParse(Environment.GetEnvironmentVariable("SQUIRREL_DIFF"), out int diff))
            SquirrelTracker.BackgroundDiff = diff;
        if (double.TryParse(Environment.GetEnvironmentVariable("SQUIRREL_SAME"), out double same))
            SquirrelTracker.SeatSame = same;
        if (Environment.GetEnvironmentVariable("SQUIRREL_INSEAT") is string inSeat)
            SquirrelTracker.InSeatShape = inSeat == "1";
        if (Environment.GetEnvironmentVariable("SQUIRREL_MODEL") == "1")
            SquirrelTracker.ForceModel = true;
        using var tracker = new SquirrelTracker();
        tracker.Trace = Console.WriteLine;
        tracker.DumpBlobs = Environment.GetEnvironmentVariable("SQUIRREL_BLOBS") == "1";
        tracker.KeepCursor = Environment.GetEnvironmentVariable("SQUIRREL_KEEPCURSOR") == "1";
        if (path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            using var still = Cv2.ImRead(path, ImreadModes.Color);
            Console.WriteLine($"정지화면 {still.Width}x{still.Height}");
            tracker.Observe(still, TimeSpan.Zero);
            Console.WriteLine(tracker.DescribeFrame(still));
            return 0;
        }

        using var video = File.OpenRead(path);
        using var capture = new VideoCapture(video, VideoCaptureAPIs.FFMPEG, []);
        using var frame = new Mat();
        double fps = capture.Fps;
        int index = 0;
        string? last = null;
        long observeTicks = 0;
        int observed = 0;
        int nextIndex = int.TryParse(Environment.GetEnvironmentVariable("SQUIRREL_OFFSET"), out int offset) ? offset : 0;
        int jitterMin = 0, jitterMax = 0;
        string? jitter = Environment.GetEnvironmentVariable("SQUIRREL_JITTER");
        if (jitter is not null && jitter.Split('-') is [string lo, string hi])
        {
            jitterMin = int.Parse(lo);
            jitterMax = int.Parse(hi);
        }
        var random = new Random(int.TryParse(Environment.GetEnvironmentVariable("SQUIRREL_SEED"), out int seed) ? seed : 1);
        string? dumpDir = Environment.GetEnvironmentVariable("SQUIRREL_DUMP");
        double dumpFrom = double.TryParse(Environment.GetEnvironmentVariable("SQUIRREL_FROM"), out double f) ? f : 0;
        double dumpTo = double.TryParse(Environment.GetEnvironmentVariable("SQUIRREL_TO"), out double t) ? t : 0;
        if (dumpDir is not null)
            Directory.CreateDirectory(dumpDir);
        // SQUIRREL_BG=바닥그림 이면 판 안을 그 바닥으로 바꾸고 영상의 다람쥐(털색 ±1픽셀), 커서, 흰 빛만 옮겨 붙인다.
        // 흙·모래 판 영상이 없어서 만든 합성 시험이다. 실제 흙판 영상과 같다는 근거는 아니다.
        string? bgPath = Environment.GetEnvironmentVariable("SQUIRREL_BG");
        using Mat? background = bgPath is null ? null : Cv2.ImRead(bgPath, ImreadModes.Color);
        while (capture.Read(frame) && !frame.Empty())
        {
            if (index < nextIndex)
            {
                index++;
                continue;
            }
            // 실전 루프는 프레임 간격이 일정하지 않다. JITTER=a-b 이면 a~b 프레임마다 하나씩 무작위로 본다.
            nextIndex = index + (jitterMax > 0 ? random.Next(jitterMin, jitterMax + 1) : step);
            double seconds = capture.Get(VideoCaptureProperties.PosMsec) / 1000;
            if (!double.IsFinite(seconds) || seconds < 0 || (seconds == 0 && index > 0))
                seconds = fps > 1 ? index / fps : index / 30.0;
            var now = TimeSpan.FromSeconds(seconds);
            if (background is not null)
                Composite(frame, background);
            long before = System.Diagnostics.Stopwatch.GetTimestamp();
            tracker.Observe(frame, now);
            if (tracker.IsOpen)
            {
                observeTicks += System.Diagnostics.Stopwatch.GetTimestamp() - before;
                observed++;
            }
            if (dumpDir is not null && seconds >= dumpFrom && seconds <= dumpTo)
            {
                using var shot = new Mat(frame, new Rect(340, 200, 790, 470)).Clone();
                tracker.Draw(shot, -340, -200);
                Cv2.PutText(shot, $"{seconds:0.000}", new Point(8, 24), HersheyFonts.HersheySimplex, 0.8, Scalar.White, 2);
                Cv2.ImWrite(Path.Combine(dumpDir, $"{seconds:000.000}.jpg"), shot);
            }
            if (tracker.IsOpen && tracker.Status != last)
            {
                last = tracker.Status;
                Console.WriteLine($"{seconds,7:0.000} {tracker.Status}");
            }
            if (tracker.TryGetClick(out int x, out int y, out string detail))
            {
                Console.WriteLine($"{seconds,7:0.000} 클릭 ({x},{y}) {detail}");
                tracker.ConfirmClick();
            }
            index++;
        }
        if (observed > 0)
            Console.WriteLine($"판 열린 프레임 {observed}개 평균 판독 {observeTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / observed:0.0}ms");
        return 0;
    }

    private static readonly Rect CompositeBoard = new(348, 215, 765, 448);

    public static void Composite(Mat frame, Mat background)
    {
        if (frame.Width != 1920 || frame.Height != 1080)
            return;
        using var view = new Mat(frame, CompositeBoard);
        view.GetArray(out Vec3b[] pixels);
        var keep = new byte[pixels.Length];
        for (int i = 0; i < pixels.Length; i++)
        {
            Vec3b p = pixels[i];
            byte b = p.Item0, g = p.Item1, r = p.Item2;
            bool fur = r >= 60 && r <= 235 && g >= 30 && r - g >= 14 && r - g <= 90 && g - b >= 12 && g - b <= 90 && b <= 140;
            bool cursor = r >= 236 && g >= 140 && g <= 240 && b <= 160 && r - b >= 80;
            bool white = Math.Min(b, Math.Min(g, r)) >= 225;
            keep[i] = fur || cursor || white ? (byte)255 : (byte)0;
        }
        using var keepMat = new Mat(CompositeBoard.Height, CompositeBoard.Width, MatType.CV_8UC1);
        keepMat.SetArray(keep);
        using var grown = new Mat();
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        Cv2.Dilate(keepMat, grown, kernel);
        using var inverse = new Mat();
        Cv2.BitwiseNot(grown, inverse);
        using var floorPart = new Mat(background, CompositeBoard);
        floorPart.CopyTo(view, inverse);
    }

    public readonly record struct ReplayClick(double Seconds, int X, int Y, bool Certain, string Detail);

    // 리허설용: 영상을 간격(또는 무작위 간격)으로 보며 클릭만 모은다. 건너뛰는 프레임은 Grab만 해서 빠르다.
    public static List<ReplayClick> Replay(string path, int gapMin, int gapMax, int seed, Mat? background, out bool everOpen)
    {
        var clicks = new List<ReplayClick>();
        everOpen = false;
        using var tracker = new SquirrelTracker();
        using var video = File.OpenRead(path);
        using var capture = new VideoCapture(video, VideoCaptureAPIs.FFMPEG, []);
        using var frame = new Mat();
        var random = new Random(seed);
        int index = 0;
        int next = 0;
        double fps = capture.Fps;
        while (capture.Grab())
        {
            if (index < next)
            {
                index++;
                continue;
            }
            next = index + random.Next(gapMin, gapMax + 1);
            if (!capture.Retrieve(frame) || frame.Empty())
                break;
            double seconds = capture.Get(VideoCaptureProperties.PosMsec) / 1000;
            if (!double.IsFinite(seconds) || seconds < 0 || (seconds == 0 && index > 0))
                seconds = fps > 1 ? index / fps : index / 30.0;
            if (background is not null)
                Composite(frame, background);
            tracker.Observe(frame, TimeSpan.FromSeconds(seconds));
            everOpen |= tracker.IsOpen;
            if (tracker.TryGetClick(out int x, out int y, out string detail))
            {
                clicks.Add(new ReplayClick(seconds, x, y, detail.Contains("| 확실"), detail));
                tracker.ConfirmClick();
            }
            index++;
        }
        return clicks;
    }

    // 실전 녹화 한 판을 다시 본다. clip.avi는 30fps로 적혀 있지만 실제 시각은 times.json의 "시각"이다.
    // step>1 이면 그만큼 솎아 캡처가 더 느렸던 경우를 본다. 클릭이 안 나오면 마지막 프레임에서 마지막 클릭을 받는다(실전과 같이 멈추지 않는다).
    public static List<ReplayClick> ReplayRecording(string folder, int step, Action<string>? trace = null, double gapSeconds = 0.07)
    {
        var clicks = new List<ReplayClick>();
        double[]? times = null;
        string timesPath = Path.Combine(folder, "times.json");
        if (File.Exists(timesPath))
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(timesPath));
            if (doc.RootElement.TryGetProperty("시각", out var array))
                times = array.EnumerateArray().Select(e => e.GetDouble()).ToArray();
        }
        using var tracker = new SquirrelTracker();
        tracker.Trace = trace;
        using var video = File.OpenRead(Path.Combine(folder, "clip.avi"));
        using var capture = new VideoCapture(video, VideoCaptureAPIs.FFMPEG, []);
        using var frame = new Mat();
        int index = 0;
        double lastSeconds = 0;
        while (capture.Read(frame) && !frame.Empty())
        {
            if (index % step != 0)
            {
                index++;
                continue;
            }
            // times.json이 없는 녹화(10:01 판은 기록 정리 전에 멈췄다)는 실제 평균 간격 70ms로 매긴다.
            double seconds = times is not null && index < times.Length ? times[index] - times[0] : index * gapSeconds;
            lastSeconds = seconds;
            tracker.Observe(frame, TimeSpan.FromSeconds(seconds));
            if (tracker.TryGetClick(out int x, out int y, out string detail))
            {
                clicks.Add(new ReplayClick(seconds, x, y, detail.Contains("| 확실"), detail));
                tracker.ConfirmClick();
                break;
            }
            index++;
        }
        if (clicks.Count == 0 && tracker.TryGetFallbackClick(out int fx, out int fy, out string fallback))
            clicks.Add(new ReplayClick(lastSeconds, fx, fy, false, "마지막 클릭 " + fallback));
        return clicks;
    }

    // 정지화면 여러 장을 차례로 본다(쉼표로 구분). 파일 이름의 시각(yyyyMMdd-HHmmss)으로 시간을 매긴다.
    private static int RunStills(string[] paths)
    {
        using var tracker = new SquirrelTracker();
        tracker.Trace = Console.WriteLine;
        tracker.DumpBlobs = true;
        DateTime? first = null;
        foreach (string raw in paths)
        {
            string path = Path.GetFullPath(raw);
            using var still = Cv2.ImRead(path, ImreadModes.Color);
            DateTime at = DateTime.ParseExact(Path.GetFileNameWithoutExtension(path), "yyyyMMdd-HHmmss", null);
            first ??= at;
            tracker.Observe(still, at - first.Value);
            Console.WriteLine($"{Path.GetFileName(path)} {tracker.Status}");
        }
        return 0;
    }
}
