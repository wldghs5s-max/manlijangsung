using System.Runtime.InteropServices;
using OpenCvSharp;

// 다람쥐 야바위.
// 판이 열리면 도토리가 다람쥐 한 마리의 머리 위 하늘에서 흰 빛으로 깜박이다가 그 다람쥐 안으로 들어간다.
// 그 뒤 네 마리가 뛰어다니며 섞이고, 섞이는 동안 도토리는 보이지 않는다.
// 끝나면 네 마리가 처음과 같은 네 자리에 다시 앉는다. 도토리를 가져간 다람쥐를 한 번 누른다.
//
// 12월 5일까지의 판독기는 "움직이다 멈추는 밝은 주황 점"을 도토리로 보고 따라갔다.
// 그 점은 게임이 판 위에 그리는 마우스 커서(노란 손)였다. 그래서 이 판독기는 커서를 보지 않는다.
// 다람쥐 털색 덩어리 네 개를 처음부터 끝까지 자리 바꿈으로 추적하고, 도토리는 처음 깜박임으로만 정한다.
// 흙·모래 판은 바닥도 털색이라, 판이 열릴 때의 판을 바닥 그림으로 저장해 "털색이면서 바닥과 다른 픽셀"만 본다(BuildModel).
sealed class SquirrelTracker : IDisposable
{
    private const double PromptThreshold = 0.82;
    private static readonly Rect SearchBand = new(400, 120, 720, 130);

    // 판 안쪽과 다람쥐 네 자리는 안내 문구 위치에서 고정 거리다. 실전 정지화면과 표본 영상이 같은 배치다.
    private const int BoardDX = -152;
    private const int BoardDY = 65;
    private const int BoardW = 765;
    private const int BoardH = 448;
    private const int SlotDX0 = -84;
    private const int SlotGap = 210;
    private const int SlotDY = 262;

    // 털색 덩어리 크기. 커서(손)와 도토리 알맹이는 이보다 작다. 수리 양피지는 이보다 크다.
    private const int MinSquirrelArea = 280;
    private const int MaxSquirrelArea = 9000;
    private const int CursorHot = 12;
    // 멀리 뛰는 다람쥐(판 위쪽)는 어둡게 그려진다. 빨강 60, 빨강-초록 14, 초록-파랑 12까지 털로 본다.
    // 이보다 낮추면(55/12/10) 풀밭 판의 꽃 자리와 흙이 털로 잡힌다.
    private const int FurMinR = 60;
    private const int FurMinRG = 14;
    private const int FurMinGB = 12;
    // 흙·모래 판은 바닥이 털과 같은 색이라 털색 규칙이 판 전체를 한 덩어리로 잡는다.
    // 다람쥐 색과 바닥 색이 너무 겹쳐 색만으로는 가를 수 없다(흙판에서 털 픽셀의 약 20%만 남는다).
    // 그런 판에서는 판이 열린 순간(네 마리가 제자리에 앉아 있을 때)의 판을 바닥 그림으로 저장하고,
    // 자리 밖에서는 "털색이면서 바닥 그림과 다른 픽셀"을 다람쥐로 본다. 판 바닥은 한 판 동안 움직이지 않는다.
    // 자리 안쪽은 바닥이 다람쥐에 가려 모르므로, 처음 앉은 모습과 거의 같으면 그 자리에 앉아 있다고만 본다.
    public static int BackgroundDiff = 40;
    public static double SeatSame = 0.6;
    public static int SpriteSame = 30;
    public static bool ForceModel;
    public static bool InSeatShape = false;
    private static readonly TimeSpan StillToFloor = TimeSpan.FromSeconds(1);
    private const int SeatHalfW = 44;
    private const int SeatUp = 50;
    private const int SeatDown = 42;
    private const int DialogLeft = 40;
    private const int DialogTop = 22;

    private readonly Mat promptGray;
    // 도토리 그림(검은 테두리 + 갈색). 모래판(12/9 00:47)에서는 도토리가 흰색으로 깜박이지 않아 흰 점으로 못 찾았다.
    // 그림은 판마다 같다(눈판 00:27, 모래판 00:47 픽셀이 같음). 바탕은 가리고 도토리 픽셀만 비교한다.
    private readonly Mat acornTemplate;
    private readonly Mat acornMask;
    private readonly Mat acornScore = new();
    private const double AcornMaxMeanSq = 500; // 채널당 평균 제곱 차이(약 22단계)
    private double acornX = double.NaN;
    private int acornHits;
    private readonly int acornMaskPixels;
    private readonly Mat gray = new();
    private readonly Mat match = new();
    private readonly Mat mask = new();
    private readonly Mat closed = new();
    private readonly Mat labels = new();
    private readonly Mat stats = new();
    private readonly Mat centroids = new();
    private readonly Mat kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(9, 9));
    private readonly Mat parch = new();
    private readonly Mat parchOpen = new();
    private readonly Mat openKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(15, 15));
    private bool useModel;
    private bool modelReady;
    private bool modelFromCover;
    private Vec3b[]? floor;
    private bool[]? floorKnown;
    private readonly bool[] seatKnown = new bool[4];
    private bool[]? sprite;
    private Vec3b[]? seated;
    private readonly bool[] seatFloor = new bool[4];
    private Vec3b[]? lastPixels;
    private Vec3b[]? previousPixels;
    private readonly double[] seatSameRatio = new double[4];
    private readonly bool[] ringQuiet = new bool[4];
    private int[]? spriteSeatOf;
    private readonly TimeSpan[] seatEmptySince = new TimeSpan[4];
    private TimeSpan[]? stillSince;
    private bool[]? offSeat;
    private TimeSpan frameTime;
    private readonly string[] seatSameText = ["-", "-", "-", "-"];
    private Rect lastBoard;
    private const int SeatW = (2 * SeatHalfW) + 1;
    private const int SeatH = SeatUp + SeatDown + 1;

    private readonly Track[] tracks = [new(), new(), new(), new()];
    private readonly List<WhiteSpot> whiteSpots = [];
    private readonly int[] seatMissing = new int[4];
    private readonly List<SeatMove> moves = [];
    // 궤적 합 판독(SquirrelSwaps.cs). 판이 열린 뒤 클릭 전까지 판을 반 크기로 모아 두고, 고를 때 한 번 푼다.
    private readonly SquirrelSwaps swapReader = new();
    private SquirrelSwaps.Result? swapResult;
    private int swapSolvedAt = -1;

    // 미리캡처 스레드가 찍는 프레임을 궤적 판독에 바로 넣는다(TapFrame). 12월 8일 00:35 Windows 판은 캡처가 405장(18ms)이었는데
    // 메인 루프가 한 장에 60ms 넘게 걸려 238장을 버렸고, 궤적 판독은 초당 15장만 받아 이웃 자리 바꿈을 짧게만 봤다.
    // 맥 녹화(초당 약 28장)로 맞춰 둔 판독이라 33ms보다 촘촘한 프레임은 건너뛴다.
    public bool ExternalSwapFeed { get; set; }
    private const long TapGapMs = 33;
    private readonly object tapGate = new();
    private volatile bool tapArmed;
    private int tapX, tapY;
    private long lastTapTicks;
    private long armedTicks;
    private int tapped;
    private bool decided;
    public int TappedFrames => tapped;

    // 미리캡처 스레드에서 부른다. frame은 1920x1080 BGR이어야 한다(아니면 버린다). 건드리지 않고 읽기만 한다.
    public void TapFrame(Mat frame)
    {
        if (!tapArmed || frame.Width != 1920 || frame.Height != 1080 || frame.Type() != MatType.CV_8UC3)
            return;
        long nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (tapGate)
        {
            if (!tapArmed)
                return;
            if (lastTapTicks != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(lastTapTicks, nowTicks).TotalMilliseconds < TapGapMs)
                return;
            lastTapTicks = nowTicks;
            swapReader.Add(frame, tapX, tapY);
            tapped++;
        }
    }

    private void ArmTap(bool armed)
    {
        lock (tapGate)
        {
            if (armed && !tapArmed)
            {
                tapX = SlotX(0);
                tapY = SlotY();
                armedTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            }
            tapArmed = armed;
        }
    }

    private double TapSilentMs()
    {
        lock (tapGate)
            return System.Diagnostics.Stopwatch.GetElapsedTime(Math.Max(lastTapTicks, armedTicks)).TotalMilliseconds;
    }

    private bool wasOpen;
    private TimeSpan missingSince = TimeSpan.MinValue;
    private TimeSpan openedAt;
    // 판 글귀가 잠깐(0.4초 넘게) 가려져 닫힌 것으로 본 뒤 3초 안에 다시 보이면 같은 판이다.
    // 처음 열린 시각을 이어 써야 20초 마지막 클릭 기한이 늦춰지지 않는다(판은 약 30초에 끝난다).
    private TimeSpan closedAt = TimeSpan.MinValue;
    private TimeSpan closedOpenedAt;
    private int closedClicks;
    private int promptX;
    private int promptY;
    private int clicks;
    private bool clickReady;
    private int clickX;
    private int clickY;

    private int thief = -1;
    private TimeSpan thiefSeenAt = TimeSpan.MinValue;
    private bool shuffling;
    private TimeSpan shuffleStart;
    private TimeSpan lastFrameAt;
    private TimeSpan settledSince = TimeSpan.MinValue;
    private int ambiguousFrames;
    private int occludedFrames;
    private int trackedFrames;
    private string lastBlobs = "";

    public Action<string>? Trace { get; set; }
    public bool DumpBlobs { get; set; }
    public bool KeepCursor { get; set; }

    public SquirrelTracker()
    {
        using var color = Cv2.ImRead(Path.Combine(BundledFiles.TemplateDirectory, "squirrel-prompt.png"), ImreadModes.Color);
        if (color.Empty())
            throw new FileNotFoundException("다람쥐 허풍선 안내 문구 템플릿이 없습니다.", "squirrel-prompt.png");
        promptGray = new Mat();
        Cv2.CvtColor(color, promptGray, ColorConversionCodes.BGR2GRAY);

        acornTemplate = Cv2.ImRead(Path.Combine(BundledFiles.TemplateDirectory, "squirrel-acorn.png"), ImreadModes.Color);
        if (acornTemplate.Empty())
            throw new FileNotFoundException("다람쥐 도토리 템플릿이 없습니다.", "squirrel-acorn.png");
        acornMask = new Mat(acornTemplate.Size(), MatType.CV_8UC3, Scalar.All(0));
        for (int y = 0; y < acornTemplate.Rows; y++)
        {
            for (int x = 0; x < acornTemplate.Cols; x++)
            {
                Vec3b p = acornTemplate.At<Vec3b>(y, x);
                if (p.Item0 + p.Item1 + p.Item2 < 330)
                {
                    acornMask.Set(y, x, new Vec3b(255, 255, 255));
                    acornMaskPixels++;
                }
            }
        }
    }

    public bool ShowsPrompt(Mat frame)
    {
        if (frame.Width != 1920 || frame.Height != 1080 || frame.Type() != MatType.CV_8UC3)
            return false;
        Cv2.CvtColor(frame, gray, ColorConversionCodes.BGR2GRAY);
        return MatchPrompt(out _, out _);
    }

    public int ClickCount => clicks;
    public bool IsOpen { get; private set; }
    public bool JustOpened { get; private set; }
    public string Status { get; private set; } = "";
    public bool ThiefKnown => thief >= 0;
    public bool Shuffling => shuffling;
    public TimeSpan OpenedAt => openedAt;
    public TimeSpan ShuffleStartedAt => shuffling ? shuffleStart : TimeSpan.MinValue;

    // 섞이는 동안은 실전 루프가 다른 판독을 건너뛰고 캡처만 빠르게 돌려야 자리 바꿈을 놓치지 않는다.
    public bool WantsFastFrames => IsOpen && clicks == 0;

    public void Observe(Mat frame, TimeSpan now, bool boardCovered = false)
    {
        frameTime = now;
        JustOpened = false;
        clickReady = false;
        if (frame.Width != 1920 || frame.Height != 1080 || frame.Type() != MatType.CV_8UC3)
        {
            Close();
            return;
        }

        Cv2.CvtColor(frame, gray, ColorConversionCodes.BGR2GRAY);
        if (!MatchPrompt(out int px, out int py))
        {
            ArmTap(false); // 판 글귀가 안 보이는 동안(가림 등)은 메인 루프와 같이 궤적 판독에 넣지 않는다
            if (wasOpen && missingSince == TimeSpan.MinValue)
                missingSince = now;
            if (!wasOpen || missingSince == TimeSpan.MinValue || now - missingSince >= TimeSpan.FromMilliseconds(400))
                Close();
            IsOpen = wasOpen && missingSince != TimeSpan.MinValue && now - missingSince < TimeSpan.FromMilliseconds(400);
            return;
        }

        missingSince = TimeSpan.MinValue;
        IsOpen = true;
        promptX = px;
        promptY = py;
        if (!wasOpen)
        {
            wasOpen = true;
            JustOpened = true;
            Reset();
            bool sameBoard = closedAt != TimeSpan.MinValue && now - closedAt <= TimeSpan.FromSeconds(3) && closedClicks == 0;
            openedAt = sameBoard ? closedOpenedAt : now;
            closedAt = TimeSpan.MinValue;
            lastFrameAt = now;
            for (int i = 0; i < tracks.Length; i++)
            {
                tracks[i].Place(SlotX(i), SlotY(), now);
                tracks[i].HomeSeat = i;
                tracks[i].FromSeat = -1;
            }
            Status = "다람쥐 야바위 시작";
        }

        if (clicks >= 1)
        {
            ArmTap(false);
            Status = "도토리 다람쥐를 한 번 클릭한 뒤 결과를 기다림";
            return;
        }

        if (ExternalSwapFeed)
        {
            ArmTap(!decided);
            // 미리캡처가 0.2초 넘게 안 들어오면(캡처 실패로 직접 찍는 중) 이 프레임이라도 넣는다.
            if (!decided && TapSilentMs() > 200)
                TapFrame(frame);
        }
        else
            swapReader.Add(frame, SlotX(0), SlotY());
        Rect board = BoardRect();
        List<Blob> blobs = FindSquirrels(frame, board, out Rect? cover);
        lastBlobs = string.Join(" ", blobs.Select(b => $"({b.X:0},{b.Y:0})a{b.Area}"));
        if (DumpBlobs && useModel)
            Trace?.Invoke($"자리같음 {Seconds(now)} {string.Join(" ", seatSameText)}");
        if (DumpBlobs)
            Trace?.Invoke($"덩어리 {Seconds(now)} {string.Join(" ", blobs.Select(b => $"({b.X:0},{b.Y:0})a{b.Area} {b.Width}x{b.Height} h{b.Hot}"))}");
        if (cover is null && boardCovered)
            cover = new Rect(board.X + (board.Width / 2) - 60, board.Y, (board.Width / 2) + 60, board.Height);

        if (!shuffling)
        {
            ObserveAcorn(frame, board, now);
            if (StartsShuffle(blobs, cover))
            {
                shuffling = true;
                shuffleStart = now;
                Trace?.Invoke($"섞임 시작 {Seconds(now)} 도토리={DescribeThief()} 덩어리={lastBlobs}");
            }
        }
        else
        {
            KeepSky(skyAfter);
        }

        // 판이 열린 순간부터 네 마리를 따라간다. 섞임 시작을 늦게 알아채면 첫 자리 바꿈을 놓친다.
        Assign(blobs, cover, now);
        if (useModel && shuffling)
            LearnSeatFloors(now);
        if (shuffling)
            CheckSettled(blobs, now);
        lastFrameAt = now;

        if (clickReady)
            return;
        Status = !shuffling
            ? $"도토리 {DescribeThief()} | 섞임 대기"
            : $"섞이는 중 도토리={DescribeThief()} 도토리다람쥐=({tracks[Math.Max(thief, 0)].X:0},{tracks[Math.Max(thief, 0)].Y:0}) 불확실={ambiguousFrames} 가림={occludedFrames}";
    }

    public bool TryGetClick(out int x, out int y, out string detail)
    {
        x = clickX;
        y = clickY;
        detail = Status;
        return clickReady;
    }

    // 확실한 클릭이 끝내 나오지 않을 때 쓰는 마지막 클릭. 멈추면 시간 초과로 계정이 막히므로 어디든 누른다.
    // 도토리 다람쥐를 따라가고 있었으면 그 위치에서 가장 가까운 자리, 모르면 가운데 두 자리 중 하나를 누른다.
    // leftOnly: 수리 창이 판 오른쪽(2~4번 자리)을 덮고 있을 때. 가려진 자리를 누르면 수리 창 몸통에 맞아 버려지므로 1번 자리를 누른다.
    public bool TryGetFallbackClick(out int x, out int y, out string detail, bool leftOnly = false)
    {
        x = 0;
        y = 0;
        detail = "";
        if (!IsOpen || clicks >= 1)
            return false;
        int seat;
        string why;
        if (thief < 0 && shuffling && acornFromSky is null && SkyAcornSeat(out string skyWhy) is int skySeat)
        {
            thief = skySeat;
            acornFromSky = skyWhy;
            Trace?.Invoke($"마지막 클릭 전 도토리 깜박임을 못 봐 자리 위 하늘로 판정: {skySeat + 1}번 | {skyWhy}");
        }
        if (leftOnly)
        {
            seat = 0;
            why = "수리 창이 오른쪽 자리를 가려 1번 자리";
        }
        else if (thief >= 0 && SolveSwaps() is SquirrelSwaps.Result swap)
        {
            seat = swap.Seat;
            why = swap.Describe();
        }
        else if (thief >= 0)
        {
            double tx = tracks[thief].X;
            seat = Enumerable.Range(0, 4).OrderBy(i => Math.Abs(SlotX(i) - tx)).First();
            why = $"도토리 다람쥐 추적 위치({tracks[thief].X:0},{tracks[thief].Y:0})에서 가장 가까운 자리";
        }
        else
        {
            seat = Random.Shared.Next(1, 3);
            why = "도토리 다람쥐를 못 찾아 가운데 자리 중 임의";
        }
        x = SlotX(seat);
        y = SlotY();
        detail = $"마지막 클릭 자리{seat + 1} | {why}{(acornFromSky is null ? "" : $" | 처음 {thief + 1}번(깜박임 못 봄, {acornFromSky})")} | {Status}";
        return true;
    }

    // 멈춘 동안 판이 바뀌었을 수 있다. 재개할 때 열린 판 기록(클릭 수·추적)을 버리고 다음 프레임부터 새로 본다.
    public void ForceClose()
    {
        if (IsOpen)
            Close();
    }

    public void ConfirmClick()
    {
        clicks++;
        clickReady = false;
        Status = $"도토리 다람쥐 클릭 {clicks}회";
    }

    // 분석용: 추적 중인 네 마리와 도토리 다람쥐를 그린다.
    public void Draw(Mat image, int dx, int dy)
    {
        Scalar[] colors = [new(0, 200, 0), new(255, 255, 255), new(0, 140, 255), new(220, 0, 200)];
        if (!mask.Empty() && IsOpen)
        {
            // 마지막 판독의 다람쥐 픽셀을 노랗게 칠한다(분석용).
            Rect board = BoardRect();
            var at = new Rect(board.X + dx, board.Y + dy, mask.Width, mask.Height) & new Rect(0, 0, image.Width, image.Height);
            if (at.Width > 0 && at.Height > 0)
            {
                using var target = new Mat(image, at);
                using var part = new Mat(mask, new Rect(at.X - board.X - dx, at.Y - board.Y - dy, at.Width, at.Height));
                target.SetTo(new Scalar(0, 255, 255), part);
            }
        }
        for (int i = 0; i < 4; i++)
        {
            var at = new Point((int)tracks[i].X + dx, (int)tracks[i].Y + dy);
            Cv2.Circle(image, at, i == thief ? 14 : 8, colors[i], i == thief ? 3 : 2);
            Cv2.PutText(image, (i + 1).ToString(), at + new Point(10, -10), HersheyFonts.HersheySimplex, 0.6, colors[i], 2);
        }
    }

    public string DescribeFrame(Mat frame)
    {
        if (frame.Width != 1920 || frame.Height != 1080)
            return "1920x1080 화면이 아님";
        Cv2.CvtColor(frame, gray, ColorConversionCodes.BGR2GRAY);
        if (!MatchPrompt(out int px, out int py))
            return "안내 문구 없음";
        promptX = px;
        promptY = py;
        Rect board = BoardRect();
        List<Blob> blobs = FindSquirrels(frame, board, out Rect? cover);
        List<(double X, double Y, int Area)> whites = FindWhites(frame, board);
        string slots = string.Join(" ", Enumerable.Range(0, 4).Select(i => $"({SlotX(i)},{SlotY()})"));
        return $"안내 ({px},{py}) 판 {board} 자리 {slots}\n" +
               $"다람쥐 덩어리 {blobs.Count}: " + string.Join(" ", blobs.Select(b => $"({b.X:0},{b.Y:0}) a{b.Area} {b.Width}x{b.Height} h{b.Hot}")) +
               (cover is null ? "" : $"\n가림 {cover}") +
               "\n흰 점: " + string.Join(" ", whites.Select(w => $"({w.X:0},{w.Y:0}) a{w.Area}"));
    }

    public void Dispose()
    {
        promptGray.Dispose();
        acornTemplate.Dispose();
        acornMask.Dispose();
        acornScore.Dispose();
        gray.Dispose();
        match.Dispose();
        mask.Dispose();
        closed.Dispose();
        labels.Dispose();
        stats.Dispose();
        centroids.Dispose();
        kernel.Dispose();
        parch.Dispose();
        parchOpen.Dispose();
        openKernel.Dispose();
    }

    private int SlotX(int i) => promptX + SlotDX0 + (SlotGap * i);
    private int SlotY() => promptY + SlotDY;
    private Rect BoardRect()
    {
        var rect = new Rect(promptX + BoardDX, promptY + BoardDY, BoardW, BoardH);
        rect.X = Math.Clamp(rect.X, 0, 1919);
        rect.Y = Math.Clamp(rect.Y, 0, 1079);
        rect.Width = Math.Min(rect.Width, 1920 - rect.X);
        rect.Height = Math.Min(rect.Height, 1080 - rect.Y);
        return rect;
    }

    private bool MatchPrompt(out int x, out int y)
    {
        x = 0;
        y = 0;
        using var band = new Mat(gray, SearchBand);
        if (band.Width < promptGray.Width || band.Height < promptGray.Height)
            return false;
        Cv2.MatchTemplate(band, promptGray, match, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(match, out _, out double score, out _, out Point loc);
        if (score < PromptThreshold)
            return false;
        x = SearchBand.X + loc.X;
        y = SearchBand.Y + loc.Y;
        return true;
    }

    // 다람쥐 털은 갈색과 황갈색이다. 돌길(파랑), 풀(초록), 동굴(남색), 얼음(연보라), 올리브 풀밭(초록이 빨강 이상)은 걸리지 않는다.
    // 게임 커서(노란 손)도 일부 걸리지만 덩어리가 작아 MinSquirrelArea에서 빠진다.
    private static bool IsFur(byte b, byte g, byte r) =>
        r >= FurMinR && r <= 235 && g >= 30 && r - g >= FurMinRG && r - g <= 90 && g - b >= FurMinGB && g - b <= 90 && b <= 140;

    // 커서 손의 주황은 빨강 235 이상이다. 다람쥐 털은 그보다 어둡다.
    private static bool IsCursorOrange(byte b, byte g, byte r) =>
        r >= 236 && g >= 140 && g <= 240 && b <= 160 && r - b >= 80;

    // 수리 양피지는 털보다 밝고 노랗다(빨강 200 이상, 초록-파랑 75 이상). 모래(초록-파랑 40)와 흙(빨강 190 이하)과 다르다.
    private static bool IsParchment(byte b, byte g, byte r) =>
        r >= 198 && g - b >= 75 && b <= 110;

    private static int Diff(Vec3b a, Vec3b b) =>
        Math.Abs(a.Item0 - b.Item0) + Math.Abs(a.Item1 - b.Item1) + Math.Abs(a.Item2 - b.Item2);

    private List<Blob> FindSquirrels(Mat frame, Rect board, out Rect? cover)
    {
        cover = null;
        using var view = new Mat(frame, board);
        using var dense = view.Clone();
        dense.GetArray(out Vec3b[] pixels);
        int w = board.Width;
        var parchBytes = new byte[pixels.Length];
        var hot = new bool[pixels.Length];
        for (int i = 0; i < pixels.Length; i++)
        {
            Vec3b p = pixels[i];
            parchBytes[i] = IsParchment(p.Item0, p.Item1, p.Item2) ? (byte)255 : (byte)0;
            hot[i] = IsCursorOrange(p.Item0, p.Item1, p.Item2);
        }

        // 양피지가 크게 덮은 곳은 가려진 곳이다. 가는 금테와 흙의 밝은 점은 열림(15x15)으로 지운다.
        parch.Create(board.Height, w, MatType.CV_8UC1);
        parch.SetArray(parchBytes);
        Cv2.MorphologyEx(parch, parchOpen, MorphTypes.Open, openKernel);
        int parchCount = Cv2.ConnectedComponentsWithStats(parchOpen, labels, stats, centroids);
        for (int i = 1; i < parchCount; i++)
        {
            if (stats.At<int>(i, 4) < MaxSquirrelArea)
                continue;
            // 수리 창은 양피지 위에 나무 머리띠(약 20픽셀)와 왼쪽 나무 테두리(약 40픽셀)가 있다. 그만큼 넓혀 가린 곳으로 본다.
            var rect = new Rect(board.X + stats.At<int>(i, 0) - DialogLeft, board.Y + stats.At<int>(i, 1) - DialogTop,
                stats.At<int>(i, 2) + DialogLeft, stats.At<int>(i, 3) + DialogTop) & board;
            cover = cover is null ? rect : cover.Value | rect;
        }

        if (useModel && !shuffling && (!modelReady || (modelFromCover && cover is null)))
            BuildModel(pixels, board, cover);
        if (useModel && modelReady)
        {
            MeasureSeats(pixels, board);
            AbsorbStill(pixels);
        }

        var bytes = new byte[pixels.Length];
        for (int i = 0; i < pixels.Length; i++)
        {
            Vec3b p = pixels[i];
            bool squirrel = useModel ? modelReady && IsModelSquirrel(i, p) : parchBytes[i] == 0 && IsFur(p.Item0, p.Item1, p.Item2);
            bool cursor = hot[i] && (!useModel || (modelReady && (floorKnown![i] || spriteSeatOf![i] >= 0)));
            bytes[i] = squirrel || cursor ? (byte)255 : (byte)0;
        }
        if (cover is Rect covered)
        {
            // 가린 곳은 덩어리를 찾지 않는다. 다람쥐가 창 가장자리와 붙어 큰 덩어리가 되는 것을 막는다.
            Rect local = new Rect(covered.X - board.X, covered.Y - board.Y, covered.Width, covered.Height);
            for (int y = local.Top; y < local.Bottom; y++)
                Array.Clear(bytes, (y * w) + local.Left, local.Width);
        }
        mask.Create(board.Height, w, MatType.CV_8UC1);
        mask.SetArray(bytes);
        Cv2.MorphologyEx(mask, closed, MorphTypes.Close, kernel);
        int count = Cv2.ConnectedComponentsWithStats(closed, labels, stats, centroids);
        labels.GetArray(out int[] labelOf);
        var hotCount = new int[count];
        for (int i = 0; i < hot.Length; i++)
        {
            if (hot[i])
                hotCount[labelOf[i]]++;
        }
        var blobs = new List<Blob>();
        Rect? furCover = null;
        for (int i = 1; i < count; i++)
        {
            int area = stats.At<int>(i, 4);
            int left = stats.At<int>(i, 0);
            int top = stats.At<int>(i, 1);
            int width = stats.At<int>(i, 2);
            int height = stats.At<int>(i, 3);
            // 다람쥐보다 큰 털색 덩어리는 양피지나 털색 바닥이다. 그 영역은 가려진 곳으로 본다.
            if (area > MaxSquirrelArea || width > 260 || height > 220)
            {
                var rect = new Rect(board.X + left, board.Y + top, width, height);
                furCover = furCover is null ? rect : furCover.Value | rect;
                continue;
            }
            if (area < MinSquirrelArea || width < 18 || height < 18)
                continue;
            // 게임 커서(노란 손)는 털보다 밝은 주황이 많다. 다람쥐와 겹치지 않은 커서 덩어리는 버린다.
            if (hotCount[i] >= CursorHot && area < 1300 && !KeepCursor)
                continue;
            blobs.Add(new Blob(board.X + centroids.At<double>(i, 0), board.Y + centroids.At<double>(i, 1), area, width, height, hotCount[i]));
        }

        if (useModel && modelReady)
        {
            AddSeatedFromFloor(pixels, board, blobs);
            previousPixels = lastPixels;
            lastPixels = pixels;
            lastBoard = board;
        }

        // 털색 규칙으로 판이 열렸는데 양피지 밖까지 큰 털색 덩어리가 있으면 흙·모래 판이다. 색 구분표로 바꾼다.
        if (!useModel && !shuffling && furCover is Rect fc && !Inside(fc, cover, 40))
        {
            useModel = true;
            Trace?.Invoke($"털색 바닥 {fc} → 바닥 그림 방식으로 전환");
            return FindSquirrels(frame, board, out cover);
        }
        if (furCover is Rect f)
            cover = cover is null ? f : cover.Value | f;
        if (cover is not null)
        {
            Rect c = cover.Value;
            blobs.RemoveAll(b => c.Contains(new Point((int)b.X, (int)b.Y)));
        }
        return blobs;
    }

    private bool NearSeat(int x, int y, int seatY, int pad)
    {
        int dy = y - seatY;
        if (dy < -SeatUp - pad || dy > SeatDown + pad)
            return false;
        for (int k = 0; k < 4; k++)
        {
            if (Math.Abs(x - SlotX(k)) <= SeatHalfW + pad)
                return true;
        }
        return false;
    }

    private static bool Inside(Rect inner, Rect? outer, int slack) =>
        outer is Rect o && inner.X >= o.X - slack && inner.Y >= o.Y - slack && inner.Right <= o.Right + slack && inner.Bottom <= o.Bottom + slack;

    // 판이 열려 네 마리가 앉아 있을 때만 부른다. 가려진 곳은 바닥 그림에 넣지 않는다.
    // 가림이 있을 때 만든 바닥 그림은 가림이 걷힌 뒤(섞이기 전) 한 번 더 만든다.
    private void BuildModel(Vec3b[] pixels, Rect board, Rect? cover)
    {
        int w = board.Width;
        int seatY = SlotY();
        for (int k = 0; k < 4; k++)
        {
            var seat = new Rect(SlotX(k) - SeatHalfW, seatY - SeatUp, SeatW, SeatH);
            seatKnown[k] = (seat & board) == seat && (cover is not Rect c || (seat & c).Width == 0);
        }

        // 앉은 다람쥐 그림은 네 자리에서 같다. 자리끼리 같은 픽셀을 다람쥐 모양으로 보고, 나머지는 바닥으로 본다.
        // 보이는 자리가 하나뿐이면 자리 전체를 모양으로 둔다(바닥을 모르는 곳).
        sprite = new bool[SeatW * SeatH];
        int knownSeats = seatKnown.Count(v => v);
        using (var shape = new Mat(SeatH, SeatW, MatType.CV_8UC1, Scalar.All(0)))
        {
            var shapeBytes = new byte[SeatW * SeatH];
            for (int o = 0; o < shapeBytes.Length; o++)
            {
                if (knownSeats < 2)
                {
                    shapeBytes[o] = 255;
                    continue;
                }
                int ox = (o % SeatW) - SeatHalfW;
                int oy = (o / SeatW) - SeatUp;
                // 보이는 모든 자리에서 같아야 다람쥐 모양이다. 두 자리만 비교하면 바닥이 우연히 같은 곳(20~50%)이 섞인다.
                Vec3b? firstPixel = null;
                bool agree = true;
                for (int k = 0; k < 4 && agree; k++)
                {
                    if (!seatKnown[k])
                        continue;
                    Vec3b pk = pixels[((seatY + oy - board.Y) * w) + (SlotX(k) + ox - board.X)];
                    if (firstPixel is Vec3b f0)
                        agree = Diff(pk, f0) <= SpriteSame;
                    else
                        firstPixel = pk;
                }
                shapeBytes[o] = agree ? (byte)255 : (byte)0;
            }
            shape.SetArray(shapeBytes);
            // 우연히 같은 바닥 점은 지우고(열림), 테두리 한두 픽셀은 넓힌다.
            using var cleaned = new Mat();
            using var small = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
            using var grow = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
            Cv2.MorphologyEx(shape, cleaned, MorphTypes.Open, small);
            Cv2.Dilate(cleaned, cleaned, grow);
            cleaned.GetArray(out byte[] grown);
            for (int o = 0; o < grown.Length; o++)
                sprite[o] = grown[o] != 0;
        }

        floor = (Vec3b[])pixels.Clone();
        seated = floor;
        Array.Clear(seatFloor);
        floorKnown = new bool[pixels.Length];
        spriteSeatOf = new int[pixels.Length];
        Array.Fill(spriteSeatOf, -1);
        stillSince = new TimeSpan[pixels.Length];
        Array.Fill(stillSince, frameTime);
        offSeat = new bool[pixels.Length];
        for (int i = 0; i < pixels.Length; i++)
            offSeat[i] = !NearSeat(board.X + (i % w), board.Y + (i / w), seatY, 20);
        int known = 0;
        for (int i = 0; i < pixels.Length; i++)
        {
            int x = board.X + (i % w);
            int y = board.Y + (i / w);
            if (cover is Rect c && c.Contains(x, y))
                continue;
            int spriteSeat = SpriteSeat(x, y, seatY);
            spriteSeatOf![i] = spriteSeat;
            if (spriteSeat >= 0)
                continue;
            Vec3b p = pixels[i];
            // 커서와 도토리 흰 빛은 바닥이 아니다. 그 자리는 모르는 곳으로 둔다.
            if (IsCursorOrange(p.Item0, p.Item1, p.Item2) || Math.Min(p.Item0, Math.Min(p.Item1, p.Item2)) >= 225)
                continue;
            floorKnown[i] = true;
            known++;
        }
        modelReady = true;
        modelFromCover = cover is not null;
        Trace?.Invoke($"바닥 그림 저장 {known}픽셀 자리 {string.Join("", seatKnown.Select(v => v ? "O" : "X"))} 다람쥐 모양 {sprite.Count(v => v)}픽셀{(modelFromCover ? " (가림 있음)" : "")}");
    }

    private int SpriteSeat(int x, int y, int seatY)
    {
        int oy = y - seatY + SeatUp;
        if (oy < 0 || oy >= SeatH)
            return -1;
        for (int k = 0; k < 4; k++)
        {
            int ox = x - SlotX(k) + SeatHalfW;
            if (ox >= 0 && ox < SeatW)
                return sprite![(oy * SeatW) + ox] && seatKnown[k] ? k : -1;
        }
        return -1;
    }

    // 바닥을 아는 곳: 털색이면서 바닥 그림과 다르면 다람쥐.
    // 자리 안 다람쥐 모양(바닥을 아직 모르는 곳): 그 자리가 앉은 모습이 아니고 둘레에 털색 변화가 있을 때만,
    // 털색이면서 앉은 모습과 다르면 다람쥐. 옆으로 선 다람쥐는 앉은 모양보다 넓어 둘레에 걸린다.
    // 둘레가 조용하면 빈자리다. 흙·모래 판에서 빈자리의 털색 바닥이 유령 다람쥐로 잡히는 것을 막는다.
    private bool IsModelSquirrel(int i, Vec3b p)
    {
        if (!IsFur(p.Item0, p.Item1, p.Item2))
            return false;
        if (floorKnown![i])
            return Diff(p, floor![i]) > BackgroundDiff;
        int k = spriteSeatOf![i];
        return InSeatShape && k >= 0 && !seatFloor[k] && !ringQuiet[k] && seatSameRatio[k] < SeatSame && Diff(p, seated![i]) > BackgroundDiff;
    }

    // 섞이는 동안 네 마리가 모두 방금 보였고 모두 이 자리에서 멀면, 자리 안 다람쥐 모양 아래 바닥이 드러나 있다.
    // 그때 그 바닥을 저장하면 그 자리도 다른 바닥처럼 "털색이면서 바닥과 다른 픽셀"로 볼 수 있다.
    private bool RingQuiet(int k, int w, int seatY) => RingQuiet(k, lastPixels!, lastBoard, seatY);

    private bool RingQuiet(int k, Vec3b[] pixels, Rect board, int seatY)
    {
        int w = board.Width;
        const int pad = 14;
        int changed = 0, total = 0;
        for (int y = seatY - SeatUp - pad; y <= seatY + SeatDown + pad; y++)
        {
            int ly = y - board.Y;
            if (ly < 0 || ly >= board.Height)
                continue;
            for (int x = SlotX(k) - SeatHalfW - pad; x <= SlotX(k) + SeatHalfW + pad; x++)
            {
                int lx = x - board.X;
                if (lx < 0 || lx >= w)
                    continue;
                int i = (ly * w) + lx;
                if (!floorKnown![i])
                    continue;
                total++;
                Vec3b p = pixels[i];
                if (IsFur(p.Item0, p.Item1, p.Item2) && Diff(p, floor![i]) > BackgroundDiff)
                    changed++;
            }
        }
        return total > 0 && changed <= total / 100;
    }

    private void LearnSeatFloors(TimeSpan now)
    {
        if (lastPixels is null || floor is null || floorKnown is null || sprite is null || seated is null)
            return;
        if (ReferenceEquals(floor, seated))
            floor = (Vec3b[])seated.Clone();
        int w = lastBoard.Width;
        int seatY = SlotY();
        for (int k = 0; k < 4; k++)
        {
            if (!seatKnown[k] || seatFloor[k])
                continue;
            // 앉은 모습이 아니고, 앞 프레임과 같고(멈춰 있음), 다람쥐 모양 둘레 바닥에 털색 변화가 없으면 빈자리다.
            // 옆으로 선 다람쥐는 앉은 모양보다 넓어 둘레에 걸리고, 지나가는 다람쥐는 앞 프레임과 달라진다.
            // 추적도 확인한다: 0.15초 안에 보인 다람쥐가 이 자리 70픽셀 안에 있으면 빈자리가 아니다.
            bool clear = seatSameRatio[k] < SeatSame && SeatSteady(k, w, seatY) && ringQuiet[k] &&
                         !tracks.Any(t => now - t.Seen <= TimeSpan.FromMilliseconds(150) && Distance(t.X, t.Y, SlotX(k), seatY) <= 70);
            if (!clear)
            {
                seatEmptySince[k] = TimeSpan.MinValue;
                continue;
            }
            if (seatEmptySince[k] == TimeSpan.MinValue)
                seatEmptySince[k] = now;
            // 두 프레임 이상, 50ms 넘게 빈자리로 보여야 저장한다.
            if (now - seatEmptySince[k] < TimeSpan.FromMilliseconds(50))
                continue;
            for (int o = 0; o < sprite.Length; o++)
            {
                if (!sprite[o])
                    continue;
                int i = ((seatY + (o / SeatW) - SeatUp - lastBoard.Y) * w) + (SlotX(k) + (o % SeatW) - SeatHalfW - lastBoard.X);
                floor[i] = lastPixels[i];
                floorKnown[i] = true;
            }
            seatFloor[k] = true;
            Trace?.Invoke($"{k + 1}번 자리 바닥 저장 {Seconds(now)}");
        }
    }

    // 이 자리 다람쥐 모양 픽셀이 앞 프레임과 거의 같아야 바닥이다. 지나가는 다람쥐가 있으면 바뀐다.
    private bool SeatSteady(int k, int w, int seatY)
    {
        if (previousPixels is null || previousPixels.Length != lastPixels!.Length)
            return false;
        int same = 0, total = 0;
        for (int o = 0; o < sprite!.Length; o++)
        {
            if (!sprite[o])
                continue;
            int i = ((seatY + (o / SeatW) - SeatUp - lastBoard.Y) * w) + (SlotX(k) + (o % SeatW) - SeatHalfW - lastBoard.X);
            total++;
            if (Diff(lastPixels[i], previousPixels[i]) <= BackgroundDiff)
                same++;
        }
        return total > 0 && same >= 0.97 * total;
    }

    // 다람쥐 모양 픽셀이 처음 앉은 모습과 SeatSame 이상 같으면 그 자리에 앉아 있다. 털색 규칙의 앉은 덩어리 크기로 넣는다.
    // 모양 안쪽의 바닥은 모르므로, 앉아 있지 않으면 그 안은 보지 않는다(빈자리 유령 덩어리를 막는다).
    // 자리 밖에서 1초 넘게 그대로인 픽셀은 바닥으로 넣는다. 자리 밖 다람쥐는 늘 움직이고,
    // 판이 열린 뒤 생긴 작은 물건(커서 조각, 하늘의 도토리 알맹이)은 멈춰 있어 다람쥐로 오래 남는 것을 막는다.
    private void AbsorbStill(Vec3b[] pixels)
    {
        if (lastPixels is null || lastPixels.Length != pixels.Length || stillSince is null || offSeat is null)
            return;
        for (int i = 0; i < pixels.Length; i++)
        {
            if (!floorKnown![i] || !offSeat[i])
                continue;
            if (Diff(pixels[i], lastPixels[i]) > 12)
            {
                stillSince[i] = frameTime;
                continue;
            }
            if (frameTime - stillSince[i] >= StillToFloor && Diff(pixels[i], floor![i]) > BackgroundDiff)
            {
                if (ReferenceEquals(floor, seated))
                    floor = (Vec3b[])seated!.Clone();
                floor![i] = pixels[i];
            }
        }
    }

    private void MeasureSeats(Vec3b[] pixels, Rect board)
    {
        int w = board.Width;
        int seatY = SlotY();
        for (int k = 0; k < 4; k++)
        {
            seatSameRatio[k] = 1;
            if (!seatKnown[k])
                continue;
            int same = 0, total = 0;
            for (int o = 0; o < sprite!.Length; o++)
            {
                if (!sprite[o])
                    continue;
                int i = ((seatY + (o / SeatW) - SeatUp - board.Y) * w) + (SlotX(k) + (o % SeatW) - SeatHalfW - board.X);
                total++;
                if (Diff(pixels[i], seated![i]) <= BackgroundDiff)
                    same++;
            }
            seatSameRatio[k] = total > 0 ? (double)same / total : 1;
            ringQuiet[k] = RingQuiet(k, pixels, board, seatY);
            if (DumpBlobs)
                seatSameText[k] = (total > 0 ? $"{same * 100 / total}" : "-") + (ringQuiet[k] ? "q" : "");
        }
    }

    private void AddSeatedFromFloor(Vec3b[] pixels, Rect board, List<Blob> blobs)
    {
        for (int k = 0; k < 4; k++)
        {
            // 바닥을 저장한 자리는 앉은 다람쥐도 바닥과의 차이로 그대로 보인다. 겹쳐 넣지 않는다.
            if (seatKnown[k] && !seatFloor[k] && seatSameRatio[k] >= SeatSame)
                blobs.Add(new Blob(SlotX(k) + 2, SlotY(), 2770, 57, 79, 0));
        }
    }

    // 도토리가 나타날 때 하늘에서 하얗게 깜박인다. 풀꽃처럼 늘 흰 점은 깜박이지 않으므로 고르지 않는다.
    private List<(double X, double Y, int Area)> FindWhites(Mat frame, Rect board)
    {
        int bottom = Math.Min(SlotY() - 45, board.Y + board.Height);
        var sky = new Rect(board.X, board.Y, board.Width, Math.Max(1, bottom - board.Y));
        using var view = new Mat(frame, sky);
        Cv2.InRange(view, new Scalar(225, 225, 225), new Scalar(255, 255, 255), mask);
        int count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids);
        var found = new List<(double X, double Y, int Area)>();
        for (int i = 1; i < count; i++)
        {
            int area = stats.At<int>(i, 4);
            int width = stats.At<int>(i, 2);
            int height = stats.At<int>(i, 3);
            if (area is < 60 or > 1600 || width > 60 || height > 60)
                continue;
            found.Add((sky.X + centroids.At<double>(i, 0), sky.Y + centroids.At<double>(i, 1), area));
        }
        return found;
    }

    // 도토리 깜박임을 못 봤을 때의 대신 판정. 12월 9일 00:47 맥 판은 판이 열리는 순간 대장장이 대화창이 판을 덮어
    // 흰 깜박임을 놓쳤고(도토리=미확인) 임의로 눌러 실패했다. 그런데 도토리는 깜박인 뒤에도 0.5초 넘게 그 자리 위에 떠 있다가
    // 먼지와 함께 사라진다. 그래서 섞이기 전 프레임마다 네 자리 위 하늘을 잘라 두었다가, 다 섞이고 앉은 뒤(하늘이 비어 있을 때)와
    // 비교해 혼자만 달라진 프레임이 가장 많은 자리를 도토리 자리로 본다. 여러 자리가 함께 달라진 프레임(창 가림)은 세지 않는다.
    private const int SkyHalfW = 35, SkyTop = 145, SkyBottom = 55, SkyPixelDiff = 40, SkyChanged = 60, SkyMaxFrames = 150;
    private readonly List<byte[][]> skyFrames = [];
    // 섞이는 동안의 하늘. 뛰는 다람쥐는 잠깐만 지나가므로 자리별 중앙값이 빈 하늘이 된다(앉았는지 몰라도 기준을 만들 수 있다).
    private readonly List<byte[][]> skyAfter = [];
    private string? acornFromSky;

    private byte[]? SkyPatch(int k)
    {
        var rect = new Rect(SlotX(k) - SkyHalfW, SlotY() - SkyTop, SkyHalfW * 2, SkyTop - SkyBottom);
        if (rect.X < 0 || rect.Y < 0 || rect.Right > gray.Width || rect.Bottom > gray.Height)
            return null;
        using var view = new Mat(gray, rect);
        var bytes = new byte[rect.Width * rect.Height];
        for (int y = 0; y < rect.Height; y++)
            Marshal.Copy(view.Ptr(y), bytes, y * rect.Width, rect.Width);
        return bytes;
    }

    private void KeepSky(List<byte[][]> list)
    {
        if (list.Count >= SkyMaxFrames)
            return;
        var patches = new byte[4][];
        for (int k = 0; k < 4; k++)
        {
            if (SkyPatch(k) is not byte[] p)
                return;
            patches[k] = p;
        }
        list.Add(patches);
    }

    // 기준 하늘: 섞이는 동안 모은 하늘의 자리별 중앙값(10장 이상일 때), 아니면 지금 프레임.
    private int? SkyAcornSeat(out string why)
    {
        why = "";
        var reference = new byte[4][];
        for (int k = 0; k < 4; k++)
        {
            if (skyAfter.Count >= 10)
            {
                int len = skyAfter[0][k].Length;
                var median = new byte[len];
                var column = new byte[skyAfter.Count];
                for (int i = 0; i < len; i++)
                {
                    for (int f = 0; f < skyAfter.Count; f++)
                        column[f] = skyAfter[f][k][i];
                    Array.Sort(column);
                    median[i] = column[column.Length / 2];
                }
                reference[k] = median;
            }
            else if (SkyPatch(k) is byte[] p)
            {
                reference[k] = p;
            }
            else
            {
                return null;
            }
        }
        var counts = new int[4];
        int alone = 0, crowded = 0;
        foreach (byte[][] patches in skyFrames)
        {
            int changedSeat = -1, changed = 0;
            for (int k = 0; k < 4; k++)
            {
                int n = 0;
                byte[] a = patches[k], b = reference[k];
                for (int i = 0; i < a.Length; i++)
                    n += Math.Abs(a[i] - b[i]) > SkyPixelDiff ? 1 : 0;
                if (n >= SkyChanged)
                {
                    changed++;
                    changedSeat = k;
                }
            }
            if (changed == 1)
            {
                counts[changedSeat]++;
                alone++;
            }
            else if (changed > 1)
            {
                crowded++;
            }
        }
        int best = Enumerable.Range(0, 4).OrderByDescending(k => counts[k]).First();
        int second = Enumerable.Range(0, 4).Where(k => k != best).Max(k => counts[k]);
        why = $"하늘 혼자 달라진 프레임 {string.Join("/", counts)} (섞이기 전 {skyFrames.Count}장, 여럿 달라짐 {crowded}장)";
        return counts[best] >= 3 && counts[best] >= 2 * Math.Max(1, second) ? best : null;
    }

    private void ObserveAcorn(Mat frame, Rect board, TimeSpan now)
    {
        KeepSky(skyFrames);
        List<(double X, double Y, int Area)> whites = FindWhites(frame, board);
        foreach (WhiteSpot spot in whiteSpots)
            spot.SeenNow = false;
        foreach ((double x, double y, int _) in whites)
        {
            WhiteSpot? spot = whiteSpots.FirstOrDefault(s => Math.Abs(s.X - x) <= 18 && Math.Abs(s.Y - y) <= 18);
            if (spot is null)
            {
                spot = new WhiteSpot { X = x, Y = y };
                // 판이 열린 뒤 처음 보인 프레임에 이미 있던 흰 점은 배경일 수 있다. 사라진 적이 있어야 깜박임이다.
                spot.Absent = now > openedAt ? 1 : 0;
                whiteSpots.Add(spot);
            }
            if (!spot.SeenNow)
                spot.Present++;
            spot.SeenNow = true;
            spot.LastSeen = now;
        }
        foreach (WhiteSpot spot in whiteSpots)
        {
            if (!spot.SeenNow)
                spot.Absent++;
        }

        WhiteSpot? best = null;
        foreach (WhiteSpot spot in whiteSpots)
        {
            if (spot.Present < 1 || spot.Absent < 1)
                continue;
            if (best is null || spot.LastSeen > best.LastSeen)
                best = spot;
        }
        if (best is null)
        {
            ObserveBrownAcorn(frame, board, now);
            return;
        }
        int nearest = -1;
        double nearestDx = double.MaxValue;
        for (int i = 0; i < 4; i++)
        {
            double dx = Math.Abs(best.X - SlotX(i));
            if (dx < nearestDx)
            {
                nearestDx = dx;
                nearest = i;
            }
        }
        if (nearestDx > 80)
            return;
        if (thief != nearest)
            Trace?.Invoke($"도토리 깜박임 {Seconds(now)} ({best.X:0},{best.Y:0}) -> {nearest + 1}번 자리 ({SlotX(nearest)},{SlotY()})");
        thief = nearest;
        thiefSeenAt = best.LastSeen;
    }

    // 흰 깜박임을 못 봤을 때: 하늘에 뜬 갈색 도토리 그림을 찾는다. 같은 자리(±8px)에서 두 장 이어 보이면 그 아래 자리를 도토리 다람쥐로 본다.
    private void ObserveBrownAcorn(Mat frame, Rect board, TimeSpan now)
    {
        int bottom = Math.Min(SlotY() - 45, board.Y + board.Height);
        var sky = new Rect(board.X, board.Y, board.Width, Math.Max(1, bottom - board.Y));
        if (sky.Width < acornTemplate.Width || sky.Height < acornTemplate.Height)
        {
            acornHits = 0;
            return;
        }
        if (!TryFindBrownAcorn(frame, sky, out double x, out double y, out double meanSq))
        {
            acornHits = 0;
            return;
        }
        acornHits = !double.IsNaN(acornX) && Math.Abs(acornX - x) <= 8 ? acornHits + 1 : 1;
        acornX = x;
        if (acornHits < 2)
            return;
        int nearest = -1;
        double nearestDx = double.MaxValue;
        for (int i = 0; i < 4; i++)
        {
            double dx = Math.Abs(x - SlotX(i));
            if (dx < nearestDx)
            {
                nearestDx = dx;
                nearest = i;
            }
        }
        if (nearestDx > 80)
            return;
        if (thief != nearest)
            Trace?.Invoke($"도토리 갈색 그림 {Seconds(now)} ({x:0},{y:0}) 차이 {meanSq:0} -> {nearest + 1}번 자리 ({SlotX(nearest)},{SlotY()})");
        thief = nearest;
        thiefSeenAt = now;
    }

    private bool TryFindBrownAcorn(Mat frame, Rect sky, out double x, out double y, out double meanSq)
    {
        x = y = meanSq = 0;
        using var view = new Mat(frame, sky);
        Cv2.MatchTemplate(view, acornTemplate, acornScore, TemplateMatchModes.SqDiff, acornMask);
        Cv2.MinMaxLoc(acornScore, out double min, out _, out Point at, out _);
        meanSq = min / Math.Max(1, acornMaskPixels * 3);
        if (double.IsNaN(meanSq) || meanSq > AcornMaxMeanSq)
            return false;
        x = sky.X + at.X + (acornTemplate.Width / 2.0);
        y = sky.Y + at.Y + (acornTemplate.Height / 2.0);
        return true;
    }

    // 이 판의 섞임은 언제나 두 마리가 자리를 맞바꾸는 것이다(표본 두 판의 자리 바꿈 열네 번이 모두 그랬다).
    // 추적이 a->b 로 옮겼는데 같은 때에 b->a 로 간 다람쥐가 없으면, 어딘가에서 두 마리를 바꿔 따라간 것이다.
    private void NoteSeats(TimeSpan now)
    {
        for (int t = 0; t < 4; t++)
        {
            Track track = tracks[t];
            int seat = -1;
            double nearest = double.MaxValue;
            for (int i = 0; i < 4; i++)
            {
                double d = Distance(track.X, track.Y, SlotX(i), SlotY());
                if (d < nearest)
                {
                    nearest = d;
                    seat = i;
                }
            }
            if (track.HomeSeat >= 0)
            {
                if (Distance(track.X, track.Y, SlotX(track.HomeSeat), SlotY()) > 40)
                {
                    track.FromSeat = track.HomeSeat;
                    track.LeftAt = now;
                    track.HomeSeat = -1;
                }
            }
            else if (nearest <= 22)
            {
                track.HomeSeat = seat;
                if (track.FromSeat >= 0 && track.FromSeat != seat)
                    moves.Add(new SeatMove(t, track.FromSeat, seat, track.LeftAt, now));
            }
        }
    }

    private int UnpairedMoves()
    {
        int unpaired = 0;
        foreach (SeatMove move in moves)
        {
            bool paired = moves.Any(other => other.Track != move.Track
                && other.From == move.To
                && other.To == move.From
                && other.Left <= move.Arrived + TimeSpan.FromMilliseconds(250)
                && move.Left <= other.Arrived + TimeSpan.FromMilliseconds(250));
            if (!paired)
                unpaired++;
        }
        return unpaired;
    }

    private string DescribeMoves() =>
        string.Join(" ", moves.Select(m => $"{m.Track + 1}:{m.From + 1}->{m.To + 1}@{m.Left.TotalSeconds:0.0}"));

    private static bool TwoFit(Blob blob) =>
        blob.Area >= 2850 || blob.Width >= 72 || blob.Height >= 92;

    private bool StartsShuffle(List<Blob> blobs, Rect? cover)
    {
        // 앉아 있던 다람쥐가 자기 자리에서 사라지거나, 다람쥐만 한 털 덩어리가 네 자리 밖에 보이면 섞이기 시작한 것이다.
        // 하늘의 도토리 알맹이(18x18)는 다람쥐보다 작아서 이 판정에 쓰지 않는다.
        bool moved = false;
        for (int i = 0; i < 4; i++)
        {
            var slot = new Point(SlotX(i), SlotY());
            if (cover is { } c && c.Contains(slot))
            {
                seatMissing[i] = 0;
                continue;
            }
            bool seated = blobs.Any(b => Distance(b.X, b.Y, slot.X, slot.Y) <= 22 && b.Area >= 1500);
            seatMissing[i] = seated ? 0 : seatMissing[i] + 1;
            if (seatMissing[i] >= 2)
                moved = true;
        }
        // 바닥 그림 판(흙·모래)에서는 자리 이탈로만 판정한다. 판 위의 작은 물건이나 커서 조각이 털색으로 잡혀 일찍 시작하는 것을 막는다.
        foreach (Blob blob in useModel ? [] : blobs)
        {
            if (blob.Area < 450)
                continue;
            double nearest = double.MaxValue;
            for (int i = 0; i < 4; i++)
                nearest = Math.Min(nearest, Distance(blob.X, blob.Y, SlotX(i), SlotY()));
            if (nearest > 40)
                moved = true;
        }
        return moved;
    }

    private void Assign(List<Blob> blobs, Rect? cover, TimeSpan now)
    {
        trackedFrames++;
        double dt = Math.Max(0.016, (now - lastFrameAt).TotalSeconds);
        // 한 프레임 사이 예측에서 벗어날 수 있는 거리. 실전 루프는 프레임 간격이 들쭉날쭉하다.
        double gate = Math.Clamp(60 + (dt * 500), 70, 240);
        int n = blobs.Count;
        var choice = new int[4];
        var best = new int[4];
        double bestCost = double.MaxValue;
        int thiefIndex = Math.Max(thief, 0);
        int bestThiefBlob = -2;
        double bestOtherThiefCost = double.MaxValue;

        var predicted = new (double X, double Y)[4];
        Rect area = BoardRect();
        for (int t = 0; t < 4; t++)
        {
            (double px, double py) = tracks[t].Predict(now);
            predicted[t] = (Math.Clamp(px, area.Left + 20, area.Right - 20), Math.Clamp(py, area.Top + 20, area.Bottom - 20));
        }
        // 다람쥐는 털 덩어리 안 어디에 있어도 된다. 두 마리가 겹친 덩어리는 중심이 둘 사이에 생긴다.
        var pairCost = new double[4, Math.Max(1, n)];
        for (int t = 0; t < 4; t++)
        {
            for (int k = 0; k < n; k++)
            {
                Blob blob = blobs[k];
                double dx = Math.Max(0, Math.Abs(predicted[t].X - blob.X) - (blob.Width / 2.0));
                double dy = Math.Max(0, Math.Abs(predicted[t].Y - blob.Y) - (blob.Height / 2.0));
                pairCost[t, k] = Math.Sqrt((dx * dx) + (dy * dy)) + (0.3 * Distance(predicted[t].X, predicted[t].Y, blob.X, blob.Y));
                // 0.5초 넘게 못 본 다람쥐는 어디서 다시 나올지 모른다. 남는 덩어리를 거리와 거의 상관없이 받을 수 있게 한다.
                if (now - tracks[t].Seen > TimeSpan.FromMilliseconds(500))
                    pairCost[t, k] = Math.Min(pairCost[t, k], 70 + (0.15 * Distance(predicted[t].X, predicted[t].Y, blob.X, blob.Y)));
            }
        }

        void Search(int t)
        {
            if (t == 4)
            {
                double cost = 0;
                var use = new int[n];
                for (int k = 0; k < 4; k++)
                {
                    int b = choice[k];
                    if (b < 0)
                    {
                        // 보이지 않는 다람쥐: 양피지 밑이거나 다른 다람쥐 뒤에 숨은 것이다.
                        bool hidden = cover is { } c && c.Contains(new Point((int)predicted[k].X, (int)predicted[k].Y));
                        cost += hidden ? 20 : 90;
                        continue;
                    }
                    cost += pairCost[k, b];
                    use[b]++;
                }
                for (int b = 0; b < n; b++)
                {
                    // 다람쥐만 한 덩어리를 아무도 맡지 않으면 그 다람쥐를 놓친 것이다.
                    if (use[b] == 0)
                        cost += blobs[b].Area >= 450 ? 160 : 15;
                    // 두 마리가 겹친 덩어리는 한 마리보다 크다. 앉은 한 마리(2400)에 두 추적을 붙여 두지 않는다.
                    else if (use[b] == 2)
                        cost += TwoFit(blobs[b]) ? 20 : 220;
                    else if (use[b] > 2)
                        cost += 400;
                }
                int thiefBlob = choice[thiefIndex];
                if (cost < bestCost)
                {
                    if (bestThiefBlob != -2 && bestThiefBlob != thiefBlob)
                        bestOtherThiefCost = Math.Min(bestOtherThiefCost, bestCost);
                    bestCost = cost;
                    Array.Copy(choice, best, 4);
                    bestThiefBlob = thiefBlob;
                }
                else if (thiefBlob != bestThiefBlob)
                {
                    bestOtherThiefCost = Math.Min(bestOtherThiefCost, cost);
                }
                return;
            }
            for (int b = -1; b < n; b++)
            {
                // 다른 다람쥐 뒤에 숨었다 나온 다람쥐는 그동안 더 멀리 갔을 수 있다.
                double hiddenFor = (now - tracks[t].Seen).TotalSeconds;
                if (b >= 0 && hiddenFor <= 0.5 && pairCost[t, b] > gate + (hiddenFor * 700))
                    continue;
                choice[t] = b;
                Search(t + 1);
            }
        }

        Search(0);

        // 도토리 다람쥐를 다른 덩어리에 붙여도 비용 차이가 작으면 그 프레임은 자리 바꿈이 불확실하다.
        double margin = bestOtherThiefCost - bestCost;
        bool ambiguous = thief >= 0 && margin < 25 && best[thiefIndex] >= 0;
        if (ambiguous)
        {
            ambiguousFrames++;
            Trace?.Invoke($"불확실 {Seconds(now)} 차이={margin:0} 덩어리={lastBlobs} 추적={DescribeTracks()}");
        }
        if (cover is not null)
            occludedFrames++;

        var shared = new int[n];
        for (int t = 0; t < 4; t++)
        {
            if (best[t] >= 0)
                shared[best[t]]++;
        }
        for (int t = 0; t < 4; t++)
        {
            int b = best[t];
            if (b < 0)
            {
                tracks[t].Coast(predicted[t], now);
                continue;
            }
            Blob blob = blobs[b];
            // 세로 150px 넘거나 6500px 넘는 덩어리는 한 마리가 아니다(앉은 다람쥐 앞을 다른 다람쥐가 지나감).
            // 이런 덩어리 하나만 맡았더라도 그 중심으로 옮기지 않는다. 옮기면 앉아 있던 다람쥐가 지나가던 길로 딸려 간다.
            if (shared[b] >= 2 || blob.Height >= 150 || blob.Area >= 6500)
            {
                // 겹친 덩어리의 중심은 어느 다람쥐도 아니다. 예측한 자리를 덩어리 안으로만 당긴다.
                double x = Math.Clamp(predicted[t].X, blob.X - (blob.Width / 2.0), blob.X + (blob.Width / 2.0));
                double y = Math.Clamp(predicted[t].Y, blob.Y - (blob.Height / 2.0), blob.Y + (blob.Height / 2.0));
                tracks[t].Coast((x, y), now);
                continue;
            }
            tracks[t].Move(blob.X, blob.Y, now, blob.Area);
        }
        NoteSeats(now);
        if (DumpBlobs)
            Trace?.Invoke($"추적 {Seconds(now)} {DescribeTracks()} 배정={string.Join(",", best)}");
    }

    private void CheckSettled(List<Blob> blobs, TimeSpan now)
    {
        // 네 마리가 처음 네 자리에 한 마리씩 다시 앉아 0.45초 움직이지 않으면 섞임이 끝난 것이다.
        bool allHome = true;
        var taken = new bool[4];
        for (int t = 0; t < 4; t++)
        {
            int slot = -1;
            for (int i = 0; i < 4; i++)
            {
                if (Distance(tracks[t].X, tracks[t].Y, SlotX(i), SlotY()) <= 34)
                    slot = i;
            }
            if (slot < 0 || taken[slot] || now - tracks[t].Seen > TimeSpan.FromMilliseconds(250))
            {
                allHome = false;
                break;
            }
            taken[slot] = true;
        }
        if (!allHome || blobs.Count < 4 || now - shuffleStart < TimeSpan.FromSeconds(1.5))
        {
            settledSince = TimeSpan.MinValue;
            return;
        }
        if (settledSince == TimeSpan.MinValue)
            settledSince = now;
        if (now - settledSince < TimeSpan.FromMilliseconds(450))
            return;

        if (thief < 0 && !decided && SkyAcornSeat(out string skyWhy) is int skySeat)
        {
            thief = skySeat;
            acornFromSky = skyWhy;
            Trace?.Invoke($"도토리 깜박임을 못 봐 자리 위 하늘로 판정: {skySeat + 1}번 | {skyWhy}");
        }
        else if (thief >= 0 && !decided && Trace is not null)
        {
            int? check = SkyAcornSeat(out string checkWhy);
            Trace($"하늘 판정 점검: 깜박임 {thief + 1}번, 하늘 {(check is int c ? $"{c + 1}번" : "모름")} | {checkWhy}");
        }
        if (thief < 0)
        {
            Status = "섞임은 끝났지만 도토리 깜박임을 보지 못해 고르지 않음";
            return;
        }
        Track carrier = tracks[thief];
        int home = 0;
        for (int i = 1; i < 4; i++)
        {
            if (Distance(carrier.X, carrier.Y, SlotX(i), SlotY()) < Distance(carrier.X, carrier.Y, SlotX(home), SlotY()))
                home = i;
        }
        int unpaired = UnpairedMoves();
        bool trackSure = ambiguousFrames == 0 && unpaired == 0;
        // 고르는 순서: 궤적 판독이 확실(자리 바꿈 6번, 후보 차 2 이상)하면 궤적, 아니면 기존 추적이 확실할 때 기존 추적,
        // 둘 다 아니면 궤적(10:01 판처럼 기존 추적이 뛰는 다람쥐를 놓친 판에서 궤적이 맞았다), 궤적이 없으면 기존 추적.
        // 처음 고를 때만 그때까지 모은 프레임으로 새로 푼다. 클릭이 나갈 때까지 프레임마다 다시 고르므로 그 뒤로는 이전 풀이를 쓴다.
        ArmTap(false);
        SquirrelSwaps.Result? swap = SolveSwaps(force: !decided);
        decided = true;
        int pick = swap is not null && (swap.Certain || !trackSure) ? swap.Seat : home;
        string source = swap is null ? "궤적없음 기존추적" : pick == swap.Seat ? "궤적" : "기존추적";
        clickReady = true;
        clickX = SlotX(pick);
        clickY = SlotY() + 6;
        string sure = swap is not null && swap.Certain && swap.Seat == home
            ? "확실"
            : $"불확실 궤적{(swap is null ? "없음" : swap.Certain ? "확실" : "불확실")} 기존추적{home + 1}번 비용차{ambiguousFrames}프레임 짝없는이동{unpaired}";
        Trace?.Invoke($"자리 바꿈 {DescribeMoves()}");
        Trace?.Invoke($"궤적 판독 {(swap is null ? "자리 바꿈 못 봄" : swap.Describe())} | 판 프레임 {swapReader.Count}개");
        Status = $"도토리 다람쥐 {pick + 1}번 자리 ({clickX},{clickY}) | {source} | 처음 {thief + 1}번{(acornFromSky is null ? "" : $"(깜박임 못 봄, {acornFromSky})")} | 섞임 {(now - shuffleStart).TotalSeconds:0.0}초 {trackedFrames}프레임 | {sure} | {(swap is null ? "궤적 없음" : swap.Describe())} | 기존추적 {home + 1}번 | 가림 {occludedFrames} | {(useModel ? "바닥그림(흙·모래)" : "털색")} | 궤적 프레임 {swapReader.Count}장{(ExternalSwapFeed ? "(미리캡처)" : "")}";
        Trace?.Invoke($"정지{Seconds(now)} {Status} 추적={DescribeTracks()}");
    }

    private string DescribeThief() => thief < 0 ? "미확인" : $"{thief + 1}번";

    // 한 번 푸는 데 수백 ms 걸릴 수 있어, 처음 푼 뒤에는 프레임이 30개 넘게 늘었을 때만 다시 푼다.
    private SquirrelSwaps.Result? SolveSwaps(bool force = false)
    {
        if (thief < 0)
            return null;
        if (swapSolvedAt < 0 || swapReader.Count - swapSolvedAt >= 30 || (force && swapReader.Count != swapSolvedAt))
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            swapResult = swapReader.Solve(thief);
            swapSolvedAt = swapReader.Count;
            Trace?.Invoke($"궤적 풀이 {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:0}ms 프레임 {swapReader.Count}개");
        }
        return swapResult;
    }

    private string DescribeTracks() =>
        string.Join(" ", tracks.Select((t, i) => $"{i + 1}({t.X:0},{t.Y:0})"));

    private static string Seconds(TimeSpan time) => $"{time.TotalSeconds:0.000}s";

    private static double Distance(double x1, double y1, double x2, double y2)
    {
        double dx = x1 - x2;
        double dy = y1 - y2;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    private void Reset()
    {
        clicks = 0;
        clickReady = false;
        thief = -1;
        thiefSeenAt = TimeSpan.MinValue;
        shuffling = false;
        settledSince = TimeSpan.MinValue;
        ambiguousFrames = 0;
        occludedFrames = 0;
        trackedFrames = 0;
        whiteSpots.Clear();
        acornX = double.NaN;
        acornHits = 0;
        Array.Clear(seatMissing);
        moves.Clear();
        ArmTap(false);
        skyFrames.Clear();
        skyAfter.Clear();
        acornFromSky = null;
        swapReader.Clear();
        lock (tapGate)
        {
            lastTapTicks = 0;
            tapped = 0;
        }
        decided = false;
        swapResult = null;
        swapSolvedAt = -1;
        useModel = ForceModel;
        modelReady = false;
        modelFromCover = false;
        floor = null;
        floorKnown = null;
        sprite = null;
        seated = null;
        lastPixels = null;
        previousPixels = null;
        spriteSeatOf = null;
        stillSince = null;
        offSeat = null;
        Array.Fill(seatEmptySince, TimeSpan.MinValue);
        Array.Clear(seatKnown);
        Array.Clear(seatFloor);
    }

    private void Close()
    {
        if (wasOpen)
        {
            closedAt = frameTime;
            closedOpenedAt = openedAt;
            closedClicks = clicks;
        }
        IsOpen = false;
        wasOpen = false;
        missingSince = TimeSpan.MinValue;
        Reset();
        Status = "";
    }

    private sealed class Track
    {
        public double X;
        public double Y;
        public double VX;
        public double VY;
        public TimeSpan Seen;
        public TimeSpan Updated;
        public int Area;
        public int HomeSeat = -1;
        public int FromSeat = -1;
        public TimeSpan LeftAt;
        private readonly List<(TimeSpan Time, double X, double Y)> history = [];

        public void Place(double x, double y, TimeSpan now)
        {
            X = x;
            Y = y;
            VX = 0;
            VY = 0;
            Seen = now;
            Updated = now;
            history.Clear();
            history.Add((now, x, y));
        }

        public (double X, double Y) Predict(TimeSpan now)
        {
            // 다람쥐는 활 모양으로 뛰어 옆 자리로 간다. 가로 속도는 끝까지 같은 쪽이지만 세로는 중간에 뒤집힌다.
            double ahead = Math.Min(0.35, (now - Updated).TotalSeconds);
            return (X + (VX * ahead), Y + (VY * Math.Min(ahead, 0.06)));
        }

        public void Move(double x, double y, TimeSpan now, int area)
        {
            X = x;
            Y = y;
            Seen = now;
            Updated = now;
            Area = area;
            history.Add((now, x, y));
            while (history.Count > 2 && now - history[0].Time > TimeSpan.FromMilliseconds(180))
                history.RemoveAt(0);
            // 게임은 다람쥐 그림을 30Hz로 옮긴다. 0.18초 안의 처음과 끝으로 속도를 잡아야 멈춘 프레임에 흔들리지 않는다.
            (TimeSpan t0, double x0, double y0) = history[0];
            double span = (now - t0).TotalSeconds;
            if (span >= 0.05)
            {
                VX = (x - x0) / span;
                VY = (y - y0) / span;
            }
        }

        public void Coast((double X, double Y) at, TimeSpan now)
        {
            X = at.X;
            Y = at.Y;
            Updated = now;
            // 가려진 채로 오래 가면 속도를 줄인다. 다람쥐는 자리에 앉으며 멈춘다.
            if (now - Seen > TimeSpan.FromMilliseconds(350))
            {
                VX *= 0.3;
                VY *= 0.3;
            }
            history.Clear();
            history.Add((now, X, Y));
        }
    }

    private sealed class WhiteSpot
    {
        public double X;
        public double Y;
        public int Present;
        public int Absent;
        public bool SeenNow;
        public TimeSpan LastSeen;
    }

    private readonly record struct SeatMove(int Track, int From, int To, TimeSpan Left, TimeSpan Arrived);

    private readonly record struct Blob(double X, double Y, int Area, int Width, int Height, int Hot);

    // 리허설. videos=false 이면 영상 없이 빠른 검사만 한다(--verify 쪽).
    // 영상 검사의 정답은 허풍선영상.mp4의 두 판(1판 4번 자리 1046, 2판 1번 자리 416)이다.
    // 흙·모래 검사는 그 영상의 다람쥐를 흙·모래 바닥 그림에 옮겨 붙인 합성이다. 실제 흙판 영상으로 확인한 것이 아니다.
    public static void Check(List<string> failures, bool videos = true)
    {
        CheckCursorNeverStartsShuffle(failures);
        CheckSavedStillsNeverClick(failures);
        if (!videos)
            return;

        string video = Path.GetFullPath("public/허풍선영상.mp4");
        if (!File.Exists(video))
        {
            failures.Add("다람쥐 리허설 영상 없음 " + video);
            return;
        }
        var runs = new List<(string Name, string? Floor, int Min, int Max, int Seed, bool Strict)>
        {
            ("돌판 2프레임 간격", null, 2, 2, 1, true),
            ("돌판 4프레임 간격", null, 4, 4, 1, true),
            ("돌판 2~6 무작위", null, 2, 6, 3, true),
            ("돌판 3~7 무작위", null, 3, 7, 5, true),
            ("흙판 합성 3프레임 간격", "Verification/squirrel-dirt-floor.png", 3, 3, 1, false),
            ("흙판 합성 2~6 무작위", "Verification/squirrel-dirt-floor.png", 2, 6, 3, false),
            ("모래판 합성 3프레임 간격", "Verification/squirrel-sand-floor.png", 3, 3, 1, false),
            ("모래판 합성 2~6 무작위", "Verification/squirrel-sand-floor.png", 2, 6, 3, false),
        };
        var results = new (string Name, List<SquirrelStudy.ReplayClick> Clicks, string? Error)[runs.Count];
        Parallel.For(0, runs.Count, i =>
        {
            var run = runs[i];
            try
            {
                using Mat? floor = run.Floor is null ? null : Cv2.ImRead(Path.GetFullPath(run.Floor), ImreadModes.Color);
                if (floor is not null && floor.Empty())
                {
                    results[i] = (run.Name, [], "바닥 그림 없음 " + run.Floor);
                    return;
                }
                results[i] = (run.Name, SquirrelStudy.Replay(video, run.Min, run.Max, run.Seed, floor, out _), null);
            }
            catch (Exception ex)
            {
                results[i] = (run.Name, [], ex.Message);
            }
        });
        for (int i = 0; i < runs.Count; i++)
        {
            var (name, clicks, error) = results[i];
            bool strict = runs[i].Strict;
            Console.WriteLine($"다람쥐 {name}: " + (clicks.Count == 0 ? "클릭 없음" : string.Join(", ", clicks.Select(c => $"{c.Seconds:0.0}초 ({c.X},{c.Y}) {(c.Certain ? "확실" : "불확실")}"))));
            if (error is not null)
            {
                failures.Add($"다람쥐 {name}: {error}");
                continue;
            }
            int correct = 0;
            foreach (var c in clicks)
            {
                int round = c.Seconds is >= 28 and <= 37 ? 1 : c.Seconds is >= 48 and <= 56 ? 2 : 0;
                int answer = round == 1 ? 1046 : round == 2 ? 416 : -1;
                if (c.Y < 400)
                    failures.Add($"다람쥐 {name}: 판 위쪽({c.X},{c.Y})을 눌렀습니다.");
                if (round == 0)
                    failures.Add($"다람쥐 {name}: 섞이는 중이거나 판 밖 시간({c.Seconds:0.0}초)에 눌렀습니다.");
                else if (Math.Abs(c.X - answer) <= 20)
                    correct++;
                else if (strict || c.Certain)
                    failures.Add($"다람쥐 {name}: {round}판에 {(c.Certain ? "확실하다며 " : "")}틀린 자리({c.X},{c.Y})를 눌렀습니다. 정답 x={answer}");
            }
            if (clicks.Count(c => c.Seconds is >= 28 and <= 37) > 1 || clicks.Count(c => c.Seconds is >= 48 and <= 56) > 1)
                failures.Add($"다람쥐 {name}: 한 판에 두 번 눌렀습니다.");
            if (strict && correct < 2)
                failures.Add($"다람쥐 {name}: 두 판 중 {correct}판만 맞혔습니다.");
            if (!strict && correct < 1)
                failures.Add($"다람쥐 {name}: 합성 두 판을 모두 못 맞혔습니다.");
        }

        // 실전 녹화(봉황기록/다람쥐/<시각>/clip.avi + times.json). 정답은 클릭 뒤 결과와 프레임을 직접 보고 정했다.
        // 10:01 판은 기존 추적이 3번을 눌러 틀린 판이다(정답 1번). 녹화가 없는 컴퓨터에서는 건너뛴다.
        var recordings = new (string Id, int Seat)[]
        {
            ("20261205-233652", 2), ("20261206-022131", 4), ("20261206-040315", 1), ("20261206-100100", 1),
            // 11:15, 12:04 판은 궤적 판독으로 눌러 통과했다(클릭 뒤 1.5초 화면에 "통과했습니다"). 12:04 판은 기존 추적이 3번이었다.
            ("20261206-111532", 3), ("20261206-120434", 2),
        };
        foreach (var (id, seat) in recordings)
        {
            // 리허설은 RunData.Prepare를 부르지 않는다(폴더를 만들지 않게). 실전과 같은 규칙(실행 파일 폴더/봉황기록)으로 찾는다.
            string root = RunData.Root.Length > 0 ? RunData.Root
                : Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory, RunData.FolderName);
            string dir = Path.Combine(root, "다람쥐", id);
            if (!File.Exists(Path.Combine(dir, "clip.avi")))
                continue;
            for (int step = 1; step <= 2; step++)
            {
                var clicks = SquirrelStudy.ReplayRecording(dir, step);
                int answer = 418 + (210 * (seat - 1));
                string name = $"실전 녹화 {id} {(step == 1 ? "모든 프레임" : $"{step}프레임마다")}";
                Console.WriteLine($"다람쥐 {name}: " + (clicks.Count == 0 ? "클릭 없음" : string.Join(", ", clicks.Select(c => $"({c.X},{c.Y}) {c.Detail}"))));
                if (clicks.Count == 0)
                    failures.Add($"다람쥐 {name}: 클릭이 없습니다. 정답 {seat}번");
                else if (Math.Abs(clicks[0].X - answer) > 20)
                    failures.Add($"다람쥐 {name}: 틀린 자리({clicks[0].X},{clicks[0].Y})를 눌렀습니다. 정답 {seat}번 x={answer}");
            }
        }

        string repair = Path.GetFullPath("public/만리장성수리.mp4");
        if (File.Exists(repair))
        {
            var none = SquirrelStudy.Replay(repair, 5, 5, 1, null, out bool opened);
            if (opened || none.Count > 0)
                failures.Add("다람쥐 판이 없는 수리 영상에서 다람쥐 판이 열렸습니다.");
        }
    }

    // 판이 열려 네 마리가 앉아 있는 화면 위로 커서(밝은 주황 손 모양)만 8초 동안 돌아다닌다. 섞임이 시작되거나 클릭이 나오면 안 된다.
    private static void CheckCursorNeverStartsShuffle(List<string> failures)
    {
        string video = Path.GetFullPath("public/허풍선영상.mp4");
        if (!File.Exists(video))
            return;
        using var seatedFrame = ReadFrameAt(video, 24.2);
        if (seatedFrame is null)
        {
            failures.Add("다람쥐 커서 검사: 24.2초 화면을 읽지 못했습니다.");
            return;
        }
        string?[] floors = [null, "Verification/squirrel-dirt-floor.png"];
        foreach (string? floorPath in floors)
        {
            using Mat? floor = floorPath is null ? null : Cv2.ImRead(Path.GetFullPath(floorPath), ImreadModes.Color);
            using var tracker = new SquirrelTracker();
            using var work = new Mat();
            for (int step = 0; step < 160; step++)
            {
                seatedFrame.CopyTo(work);
                if (floor is not null && !floor.Empty())
                    SquirrelStudy.Composite(work, floor);
                double t = step * 0.05;
                int cx = 380 + (int)(690 * (0.5 + (0.5 * Math.Sin(t * 1.3))));
                int cy = 260 + (int)(360 * (0.5 + (0.5 * Math.Sin(t * 2.1))));
                Point[] hand = [new(cx, cy), new(cx + 22, cy + 8), new(cx + 14, cy + 30), new(cx + 2, cy + 26)];
                Cv2.FillConvexPoly(work, hand, new Scalar(60, 190, 250));
                Cv2.Polylines(work, [hand], true, new Scalar(20, 60, 120), 2);
                tracker.Observe(work, TimeSpan.FromSeconds(t));
                if (tracker.Shuffling || tracker.TryGetClick(out _, out _, out _))
                {
                    failures.Add($"다람쥐 커서 검사({(floor is null ? "돌판" : "흙판 합성")}): 커서만 움직였는데 {t:0.00}초에 섞임으로 봤습니다.");
                    break;
                }
            }
        }
    }

    // 실전에서 저장한 다람쥐 정지화면(봉황기록/다람쥐)을 시각 순서로 보여 줘도 클릭이 나오면 안 된다(한 장씩은 섞임을 볼 수 없다).
    private static void CheckSavedStillsNeverClick(List<string> failures)
    {
        // 기록 폴더는 실행 파일 옆 봉황기록이다(RunData.Prepare와 같은 규칙). 리허설은 폴더를 만들지 않고 읽기만 한다.
        string root = RunData.Root;
        if (string.IsNullOrEmpty(root))
        {
            string? exeDir = string.IsNullOrEmpty(Environment.ProcessPath) ? null : Path.GetDirectoryName(Environment.ProcessPath);
            root = Path.Combine(string.IsNullOrEmpty(exeDir) ? AppContext.BaseDirectory : exeDir, RunData.FolderName);
        }
        string dir = Path.Combine(root, "다람쥐");
        if (!Directory.Exists(dir))
            return;
        using var tracker = new SquirrelTracker();
        DateTime? first = null;
        int seen = 0;
        foreach (string path in Directory.GetFiles(dir, "*.jpg").OrderBy(p => p, StringComparer.Ordinal))
        {
            if (!DateTime.TryParseExact(Path.GetFileNameWithoutExtension(path), "yyyyMMdd-HHmmss", null, System.Globalization.DateTimeStyles.None, out DateTime at))
                continue;
            using var still = Cv2.ImRead(path, ImreadModes.Color);
            if (still.Empty())
                continue;
            first ??= at;
            tracker.Observe(still, at - first.Value);
            seen++;
            if (tracker.TryGetClick(out int x, out int y, out _))
            {
                failures.Add($"다람쥐 정지화면 {Path.GetFileName(path)}에서 클릭({x},{y})이 나왔습니다.");
                tracker.ConfirmClick();
            }
        }
        Console.WriteLine($"다람쥐 실전 정지화면 {seen}장: 클릭 없음 검사");
    }

    private static Mat? ReadFrameAt(string path, double seconds)
    {
        using var video = File.OpenRead(path);
        using var capture = new VideoCapture(video, VideoCaptureAPIs.FFMPEG, []);
        var frame = new Mat();
        while (capture.Grab())
        {
            if (capture.Get(VideoCaptureProperties.PosMsec) / 1000 < seconds)
                continue;
            if (capture.Retrieve(frame) && !frame.Empty())
                return frame;
            break;
        }
        frame.Dispose();
        return null;
    }
}
