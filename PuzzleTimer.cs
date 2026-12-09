using OpenCvSharp;

// 허풍선 판의 "남은시간 N초" 숫자를 읽는다(12월 7일).
//
// 12/7 01:27 판은 남은시간이 60초가 아니라 15초로 시작했다(같은 계정의 00:52 판까지는 60초).
// 봇은 15초 동안 글자를 읽다가 넣었는데 이미 0초라 서버 연결이 끊겼다.
// 판의 진짜 남은시간을 읽어 몇 초 안 남았으면 읽던 답을 바로 넣는다.
//
// 글자는 깨끗한 픽셀 글꼴이고 "초" 바로 앞에 오른쪽 정렬된다. 십의 자리와 일의 자리 칸이 늘 같은 곳이라
// 칸마다 숫자 틀(Templates/puzzle-timer-digits.png, 12x28 열 개)과 겹쳐 보고 가장 덜 다른 숫자를 고른다.
// 틀은 01:27 판의 15→0초 영상에서 만들었고, 60초 판 다섯 개(59→26초)로 확인했다.
sealed class PuzzleTimer
{
    private const int CellWidth = 12;
    private const int CellHeight = 28;
    private const int Top = 876;
    private const int TensX = 1087;
    private const int OnesX = 1099;
    private const int Dark = 90;
    private const int MinInk = 15;
    // 1등과 2등 틀의 다른 칸 수 차이가 이보다 작으면 못 읽은 것으로 본다(60초 판 첫 장의 6/8 혼동이 1~2).
    private const int MinMargin = 8;

    private readonly bool[][,] digits = new bool[10][,];
    private readonly Mat gray = new();

    public PuzzleTimer()
    {
        string path = Path.Combine(BundledFiles.TemplateDirectory, "puzzle-timer-digits.png");
        using Mat strip = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Grayscale);
        if (strip.Width != CellWidth * 10 || strip.Height != CellHeight)
            throw new InvalidDataException("puzzle-timer-digits.png 크기가 12x28 열 칸이 아닙니다.");
        for (int d = 0; d < 10; d++)
        {
            var mask = new bool[CellHeight, CellWidth];
            for (int y = 0; y < CellHeight; y++)
                for (int x = 0; x < CellWidth; x++)
                    mask[y, x] = strip.At<byte>(y, d * CellWidth + x) < 128;
            digits[d] = mask;
        }
    }

    // 판이 보이는 화면(1920x1080)에서 남은 초를 읽는다. 못 읽으면 false.
    public bool TryRead(Mat frame, out int seconds)
    {
        seconds = -1;
        if (frame.Width != 1920 || frame.Height != 1080)
            return false;
        using var area = new Mat(frame, new Rect(TensX, Top, CellWidth * 2, CellHeight));
        if (area.Channels() == 3)
            Cv2.CvtColor(area, gray, ColorConversionCodes.BGR2GRAY);
        else
            area.CopyTo(gray);

        bool[,] tens = Cell(0);
        bool[,] ones = Cell(CellWidth);
        if (!ReadCell(ones, out int one))
            return false;
        int ten = 0;
        if (Ink(tens) >= MinInk && !ReadCell(tens, out ten))
            return false;
        seconds = ten * 10 + one;
        return seconds <= 60;
    }

    private bool[,] Cell(int offsetX)
    {
        var cell = new bool[CellHeight, CellWidth];
        for (int y = 0; y < CellHeight; y++)
            for (int x = 0; x < CellWidth; x++)
                cell[y, x] = gray.At<byte>(y, offsetX + x) < Dark;
        return cell;
    }

    private static int Ink(bool[,] cell)
    {
        int n = 0;
        foreach (bool v in cell)
            if (v)
                n++;
        return n;
    }

    private bool ReadCell(bool[,] cell, out int digit)
    {
        digit = -1;
        if (Ink(cell) < MinInk)
            return false;
        int best = int.MaxValue, second = int.MaxValue;
        for (int d = 0; d < 10; d++)
        {
            int distance = Distance(cell, digits[d]);
            if (distance < best)
            {
                second = best;
                best = distance;
                digit = d;
            }
            else if (distance < second)
            {
                second = distance;
            }
        }
        return second - best >= MinMargin;
    }

    // 틀을 위아래·좌우로 한 칸씩 밀어 보며 다른 칸 수가 가장 적은 값(영상 압축으로 한 칸쯤 어긋난다).
    private static int Distance(bool[,] cell, bool[,] template)
    {
        int best = int.MaxValue;
        for (int dy = -1; dy <= 1; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                int diff = 0;
                for (int y = 0; y < CellHeight; y++)
                {
                    for (int x = 0; x < CellWidth; x++)
                    {
                        int ty = y - dy;
                        int tx = x - dx;
                        bool t = ty >= 0 && ty < CellHeight && tx >= 0 && tx < CellWidth && template[ty, tx];
                        if (t != cell[y, x])
                            diff++;
                    }
                }
                best = Math.Min(best, diff);
            }
        }
        return best;
    }

    // 점검: 실제 판 영상에서 잘라 둔 남은시간 표본(Templates/puzzle-timer-samples.png, 100x40씩, 화면 (1030,870) 자리)을 읽는다.
    private static readonly int[] SampleLabels =
        [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 26, 27, 28, 29, 30, 31, 33, 34, 35, 36, 37, 38, 39,
         40, 41, 42, 43, 44, 45, 46, 47, 48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58, 59];

    public static void Check(List<string> failures)
    {
        string path = Path.Combine(BundledFiles.TemplateDirectory, "puzzle-timer-samples.png");
        if (!File.Exists(path))
        {
            failures.Add("허풍선 남은시간 표본 이미지가 없습니다.");
            return;
        }
        var timer = new PuzzleTimer();
        using Mat samples = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color);
        if (samples.Width != SampleLabels.Length * 100 || samples.Height != 40)
        {
            failures.Add("허풍선 남은시간 표본 이미지 크기가 표본 수와 다릅니다.");
            return;
        }
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(40, 130, 200));
        var wrong = new List<string>();
        for (int i = 0; i < SampleLabels.Length; i++)
        {
            using (var tile = new Mat(samples, new Rect(i * 100, 0, 100, 40)))
            using (var roi = new Mat(frame, new Rect(1030, 870, 100, 40)))
                tile.CopyTo(roi);
            if (!timer.TryRead(frame, out int read) || read != SampleLabels[i])
                wrong.Add($"{SampleLabels[i]}→{(read < 0 ? "못 읽음" : read)}");
        }
        if (wrong.Count > 0)
            failures.Add($"허풍선 남은시간을 잘못 읽었습니다: {string.Join(", ", wrong)}");

        // 판이 없는 화면(빈 바탕)에서는 숫자를 읽으면 안 된다.
        frame.SetTo(new Scalar(40, 130, 200));
        if (timer.TryRead(frame, out int blank))
            failures.Add($"판이 없는 화면에서 남은시간을 {blank}초로 읽었습니다.");
    }
}

// 허풍선 판의 남은시간으로 언제 넣을지 정한다(12월 7일, 15초 판 대응).
//
// - 남은시간을 두 번 이어 읽어(같거나 1초 줄어듦) SubmitSecondsLeft 이하면 Late.
// - 판이 ShortBoardSeconds 이하로 시작하면(15초 판) 첫 값을 본 순간부터 (첫 값 - SubmitSecondsLeft)초 뒤를 마감으로 잡는다.
//   그 뒤 숫자를 못 읽어도(수리 창, 화면 흔들림) 마감이 지나면 Urgent.
// - 숫자가 3초 넘게 늘면 판 시계가 새로 시작한 것으로 보고 다시 잡는다(틀린 뒤 새 문제가 새 시간으로 뜰 때).
// - 남은시간 0초가 10초 넘게 그대로면 Frozen(게임이 멈췄거나 접속이 끊김).
// 넣고 OK까지 보통 3초 걸린다(12/7 00:00·00:14·00:28·00:52 판: 입력 로그 → OK 뒤 화면 3초).
sealed class PuzzleClock
{
    public const int SubmitSecondsLeft = 5;
    // 짧은 판은 남은 3초까지 읽는다(12/9 19:30 판: 제출 한 번에 3초가 걸려 5초를 남겼더니 두 번밖에 못 넣었다.
    // 제출 대기를 줄여 약 1.5초로 만들고 남기는 시간도 3초로 줄였다). 60초 판은 예전처럼 5초.
    public const int ShortSubmitSecondsLeft = 3;
    public const int ShortBoardSeconds = 20;
    // 짧은 판은 판 전체 시계가 이어서 흐른다. 12/8 22:40 판은 남은 5초에 첫 답을 넣어 틀렸고,
    // 결과(약 3초 뒤)가 나왔을 때 남은 3~4초라 두 번째 글자를 넣지 못하고 끊겼다.
    // 맥에 남은 판 12개를 다시 읽어 보면 답은 열린 뒤 1~2초, 늦어도 4.1초(20261207-002840 끝 글자)에 정해졌다.
    // 그래서 첫 답은 확정이 안 나도 열린 뒤 4.5초에, 틀려서 새 글자가 뜨면 2.5초 읽고 넣어 15초 안에 세 번 넣는다.
    // 12/9: 합성 판독을 뒤에서 돌려 4초 안에 합성 판독이 서너 번 나온다. 세 번째 글자 읽을 시간을 남기려고 4.5초에서 4초로.
    public static readonly TimeSpan ShortFirstRead = TimeSpan.FromSeconds(4.0);
    public static readonly TimeSpan ShortRoundRead = TimeSpan.FromSeconds(2.5);
    // 남은시간이 거의 없어도 새 글자는 최소 0.8초(네댓 장) 읽고 넣는다. 12/9 20:09 판 3회차는 남은 3초에 0초 읽고
    // '가가가가가가'를 넣었는데, 어차피 시간이 다 돼 끊겼다. 읽은 만큼이라도 넣어야 맞힐 수 있다.
    public static readonly TimeSpan ShortMinRoundRead = TimeSpan.FromSeconds(0.8);
    private static readonly TimeSpan FrozenAfter = TimeSpan.FromSeconds(10);

    private int last = -1;
    private TimeSpan deadline = TimeSpan.MinValue;
    private TimeSpan zeroSince = TimeSpan.MinValue;
    // 새 글자를 최소한 읽을 때까지는 남은시간 마감(Late)으로도 넣지 않는다.
    private TimeSpan minReadUntil = TimeSpan.MinValue;

    public int First { get; private set; } = -1;
    public int Current { get; private set; } = -1;
    public bool Late { get; private set; }
    public bool JustStarted { get; private set; }
    public bool Short => First >= 0 && First <= ShortBoardSeconds;

    public void Reset()
    {
        last = -1;
        First = -1;
        Current = -1;
        Late = false;
        JustStarted = false;
        deadline = TimeSpan.MinValue;
        zeroSince = TimeSpan.MinValue;
        minReadUntil = TimeSpan.MinValue;
    }

    // 프레임마다 부른다. 이번 프레임에 숫자를 못 읽었으면 seconds는 null.
    public void Update(TimeSpan now, int? seconds)
    {
        JustStarted = false;
        Late = false;
        Current = -1;
        if (seconds is not int s)
            return;

        Current = s;
        if (First < 0 || s >= last + 3)
        {
            First = s;
            JustStarted = true;
            deadline = s <= ShortBoardSeconds ? now + Min(ShortFirstRead, TimeSpan.FromSeconds(Math.Max(0, s - ShortSubmitSecondsLeft))) : TimeSpan.MinValue;
        }
        else
        {
            Late = s <= (Short ? ShortSubmitSecondsLeft : SubmitSecondsLeft) && last >= s && last - s <= 1;
        }
        last = s;

        if (s > 0)
            zeroSince = TimeSpan.MinValue;
        else if (zeroSince == TimeSpan.MinValue)
            zeroSince = now;
    }

    // 짧은 판에서 틀려 새 글자가 떴다(시계는 이어서 흐른다). 2.5초 읽고 넣는다. 남은시간이 그보다 적으면 남은 3초에 넣는다.
    public void NewRound(TimeSpan now)
    {
        if (!Short)
            return;
        minReadUntil = now + ShortMinRoundRead;
        deadline = last >= 0
            ? now + Min(ShortRoundRead, TimeSpan.FromSeconds(Math.Max(ShortMinRoundRead.TotalSeconds, last - ShortSubmitSecondsLeft)))
            : now + ShortRoundRead;
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a <= b ? a : b;

    // 지금 바로 넣어야 하는지(읽은 남은시간이 마감이거나, 짧은 판의 마감 시각이 지남).
    public bool Urgent(TimeSpan now) => (Late && now >= minReadUntil) || (deadline != TimeSpan.MinValue && now >= deadline);

    public bool Frozen(TimeSpan now) => zeroSince != TimeSpan.MinValue && now - zeroSince >= FrozenAfter;

    public static void Check(List<string> failures)
    {
        static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

        // 15초 판: 0.15초마다 한 장, 남은시간은 1초마다 준다. 첫 답은 확정이 안 나도 열린 뒤 약 4초에 넣는다.
        var clock = new PuzzleClock();
        double urgentAt = -1;
        for (double t = 0; t <= 15; t += 0.15)
        {
            clock.Update(S(t), (int)Math.Ceiling(15 - t));
            if (urgentAt < 0 && clock.Urgent(S(t)))
                urgentAt = t;
        }
        if (!clock.Short || urgentAt < 3.5 || urgentAt > 4.5)
            failures.Add($"허풍선 15초 판 첫 답은 열린 뒤 약 4초에 넣어야 합니다(지금 {urgentAt:0.0}초).");

        // 15초 판인데 첫 장 뒤로 숫자가 안 보임(수리 창 등): 그래도 4초에 넣는다.
        clock.Reset();
        clock.Update(S(0), 15);
        bool early = false;
        for (double t = 0.15; t < 3.9; t += 0.15)
        {
            clock.Update(S(t), null);
            early |= clock.Urgent(S(t));
        }
        clock.Update(S(4.05), null);
        if (early || !clock.Urgent(S(4.05)))
            failures.Add("허풍선 15초 판에서 숫자를 더 못 읽어도 열린 뒤 4초에는 넣어야 합니다(그 전에는 아님).");

        // 15초 판 첫 답이 틀려 새 글자가 떴다(남은 9초). 곧바로 넣지 말고 2.5초 읽고 넣는다.
        clock.Reset();
        clock.Update(S(0), 15);
        clock.Update(S(4.6), 11);
        clock.Update(S(6), 9);
        clock.NewRound(S(6));
        bool round2Early = clock.Urgent(S(6.1)) || clock.Urgent(S(8.4));
        clock.Update(S(7), 8);
        bool round2Due = clock.Urgent(S(8.55));
        if (round2Early || !round2Due)
            failures.Add("허풍선 15초 판에서 틀린 뒤 새 글자는 2.5초 읽고 넣어야 합니다(곧바로도, 너무 늦게도 아님).");

        // 세 번째 글자가 남은 5초에 떴으면 남은 3초까지(2초) 읽고 넣는다.
        clock.Update(S(10.4), 5);
        clock.NewRound(S(10.5));
        if (clock.Urgent(S(10.6)) || !clock.Urgent(S(12.55)))
            failures.Add("허풍선 15초 판에서 남은 5초에 새 글자가 뜨면 2초 읽고 넣어야 합니다.");
        // 남은 3초에 떴으면 0.8초만 읽고 넣는다(0초 읽고 '가'로 채우지 않는다).
        clock.Update(S(12.4), 3);
        clock.NewRound(S(12.5));
        clock.Update(S(12.6), 3);
        bool lateTooSoon = clock.Urgent(S(12.6));
        clock.Update(S(12.8), 3);
        lateTooSoon |= clock.Urgent(S(12.8));
        if (lateTooSoon || !clock.Urgent(S(13.35)))
            failures.Add("허풍선 15초 판에서 남은 3초에 새 글자가 뜨면 0.8초 읽고 넣어야 합니다.");

        // 60초 판에서는 새 글자가 떠도 짧은 판 마감을 만들지 않는다.
        clock.Reset();
        clock.Update(S(0), 60);
        clock.Update(S(20), 40);
        clock.NewRound(S(20));
        if (clock.Urgent(S(30)))
            failures.Add("허풍선 60초 판에서 틀린 뒤 새 글자에 짧은 판 마감을 걸면 안 됩니다.");

        // 60초 판: 남은 6초까지는 넣지 않고, 5초를 두 번 이어 읽으면 넣는다. 짧은 판 마감은 없다.
        clock.Reset();
        bool late60 = false;
        for (double t = 0; t <= 54.9; t += 0.15)
        {
            clock.Update(S(t), (int)Math.Ceiling(60 - t));
            late60 |= clock.Urgent(S(t));
        }
        if (clock.Short || late60)
            failures.Add("허풍선 60초 판을 남은 5초 전에 마감으로 보면 안 됩니다.");
        clock.Update(S(55.1), 5);
        clock.Update(S(55.25), 5);
        if (!clock.Urgent(S(55.25)))
            failures.Add("허풍선 60초 판에서 남은 5초를 두 번 읽으면 넣어야 합니다.");

        // 숫자 하나를 잘못 읽어 5초로 튀어도 한 번으로는 넣지 않는다(직전 값과 1초 넘게 차이).
        clock.Reset();
        clock.Update(S(0), 30);
        clock.Update(S(0.15), 5);
        if (clock.Urgent(S(0.15)))
            failures.Add("허풍선 남은시간을 한 번 5초로 잘못 읽었다고 넣으면 안 됩니다.");

        // 틀린 뒤 시계가 15초로 새로 시작하면 마감도 새로 잡는다(옛 마감으로 곧바로 넣지 않음, 5초 뒤).
        clock.Reset();
        clock.Update(S(0), 15);
        clock.Update(S(8), 7);
        clock.Update(S(9), 15);
        if (!clock.JustStarted || clock.Urgent(S(12)) || !clock.Urgent(S(19.1)))
            failures.Add("허풍선 시계가 15초로 새로 시작하면 그때부터 마감을 다시 잡아야 합니다.");

        // 0초가 10초 넘게 그대로면 멈춘 판이다.
        clock.Reset();
        clock.Update(S(0), 1);
        clock.Update(S(1), 0);
        clock.Update(S(10.9), 0);
        bool frozenEarly = clock.Frozen(S(10.9));
        clock.Update(S(11.1), 0);
        if (frozenEarly || !clock.Frozen(S(11.1)))
            failures.Add("허풍선 남은시간 0초가 10초 넘게 그대로일 때만 멈춘 판으로 봐야 합니다.");
    }
}
