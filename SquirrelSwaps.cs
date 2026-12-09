using System.Runtime.InteropServices;
using OpenCvSharp;

// 다람쥐 자리 바꿈 판독(궤적 합 방식). 12월 6일 10:01 판 실패 뒤에 넣었다.
//
// 10:01 판은 캡처가 초당 14프레임으로 느려, 네 마리를 프레임마다 이어 붙이는 추적(SquirrelTracker.Assign)이
// 뛰는 다람쥐를 놓쳤다(불확실 18프레임). 그래서 처음 자리(3번)를 그대로 눌렀고 정답은 1번이었다.
//
// 이 판독은 마리를 따라가지 않는다. 자리 바꿈은 언제나 두 마리가 맞바꾸는 것이고,
// 한 마리는 줄 뒤쪽(화면 위)으로 작은 호를, 다른 한 마리는 줄 앞쪽(화면 아래)으로 큰 호를 그리며 동시에 뛴다.
// 두 마리는 같은 속도로 반대 방향으로 가므로 어느 프레임에서든 "위쪽 x + 아래쪽 x = 두 자리 x의 합"이다.
// 그래서 뛰는 도중 한 프레임만 보여도 어느 두 자리가 바뀌었는지 안다. 합이 같은 1↔4와 2↔3은 호의 높이와 x 범위로 가른다.
// 두 쌍이 동시에 바뀌는 판(1↔2+3↔4 등)도 있어 쌍 두 개 후보도 같이 채점한다.
//
// 판 영역(1번 자리 x-78, 자리 y-212, 790x470)을 반으로 줄여 프레임마다 저장하고, 결정할 때
// 전체 프레임의 중앙값(앉아 있는 판)과 다른 픽셀을 줄 위·아래 띠에서 덩어리로 찾는다.
// 오프라인 채점(스크래치 swap3.py): 실전 녹화 4판 모든 프레임 4/4, 2~4프레임마다 솎아도 38/40
// (틀린 2번은 10:01 녹화를 4프레임마다 솎은 초당 약 3.5프레임), 허풍선영상 두 판 1~7프레임 간격·무작위 2~7 간격 96/96.
sealed class SquirrelSwaps
{
    private const int W = 395;
    private const int H = 235;
    private const int Left = 78;
    private const int Up = 212;
    private const int MaxFrames = 900;
    private const int MedianFrames = 96;
    private static readonly double[] SeatX = [39, 144, 249, 354];
    private const int HighY = 80;
    private const int LowY = 138;
    private const int DiffMin = 45;
    private const double YHigh = 76;
    private const double YLow = 141;
    private static readonly double[] DepthHigh = [0, 9, 26, 36];
    private static readonly double[] DepthLow = [0, 9, 18, 31];
    private const double PenaltyExtra = 40;
    private const double PenaltyMiss = 12;

    private static readonly (int A, int B)[][] Candidates = BuildCandidates();

    // 실전에서는 미리캡처 스레드가 Add를 부르고(SquirrelTracker.TapFrame), 메인 루프가 Solve를 부른다.
    private readonly object gate = new();
    private readonly List<byte[]> frames = [];
    private readonly Mat small = new();

    public int Count
    {
        get
        {
            lock (gate)
                return frames.Count;
        }
    }

    public void Clear()
    {
        lock (gate)
            frames.Clear();
    }

    public void Add(Mat frame, int seat0X, int seatY)
    {
        lock (gate)
        {
            if (frames.Count >= MaxFrames)
                return;
            var rect = new Rect(seat0X - Left, seatY - Up, W * 2, H * 2);
            if (rect.X < 0 || rect.Y < 0 || rect.Right > frame.Width || rect.Bottom > frame.Height)
                return;
            using var view = new Mat(frame, rect);
            Cv2.Resize(view, small, new Size(W, H), 0, 0, InterpolationFlags.Area);
            var buffer = new byte[W * H * 3];
            if (small.IsContinuous())
            {
                Marshal.Copy(small.Data, buffer, 0, buffer.Length);
            }
            else
            {
                for (int y = 0; y < H; y++)
                    Marshal.Copy(small.Ptr(y), buffer, y * W * 3, W * 3);
            }
            frames.Add(buffer);
        }
    }

    public sealed record Swap(int First, int Last, (int A, int B)[] Pairs, double Cost, double Next, int Before, int After);

    public sealed record Result(int Seat, List<Swap> Swaps)
    {
        public double MinMargin => Swaps.Count == 0 ? 0 : Swaps.Min(s => s.Next - s.Cost);
        // 지금까지 본 판은 모두 자리 바꿈이 6번이었다. 6번이 아니면 사건이 합쳐졌거나 빠진 것이다.
        public bool Certain => Swaps.Count == 6 && MinMargin >= 2;

        public string Describe() =>
            $"궤적 {Seat + 1}번 사건 {Swaps.Count}개 최소차 {MinMargin:0.0} | "
            + string.Join(" ", Swaps.Select(s => $"{string.Join("+", s.Pairs.Select(p => $"{p.A + 1}↔{p.B + 1}"))}({s.Before + 1}→{s.After + 1} f{s.First}-{s.Last} {s.Cost:0}/{s.Next:0})"));
    }

    // startSeat: 도토리가 들어간 처음 자리(0~3). 자리 바꿈이 하나도 안 보이면 null.
    public Result? Solve(int startSeat)
    {
        List<byte[]> frames;
        lock (gate)
            frames = [.. this.frames];
        if (frames.Count < 8 || startSeat is < 0 or > 3)
            return null;
        byte[] reference = Median(frames);
        int n = frames.Count;
        var raw = new List<(double X, double Y, int Area)>[n][];
        // 미리캡처로 초당 30장을 모으면 판 하나가 250장 안팎이라 프레임마다 나눠 푼다.
        Parallel.For(0, n, f =>
        {
            using var high = new Mat(H, W, MatType.CV_8UC1);
            using var low = new Mat(H, W, MatType.CV_8UC1);
            var highBytes = new byte[W * H];
            var lowBytes = new byte[W * H];
            byte[] px = frames[f];
            for (int y = 12; y < H - 12; y++)
            {
                bool isHigh = y < HighY;
                bool isLow = y >= LowY;
                if (!isHigh && !isLow)
                    continue;
                byte[] target = isHigh ? highBytes : lowBytes;
                int row = y * W;
                for (int x = 8; x < W - 8; x++)
                {
                    int i = (row + x) * 3;
                    int d = Math.Max(Math.Abs(px[i] - reference[i]), Math.Max(Math.Abs(px[i + 1] - reference[i + 1]), Math.Abs(px[i + 2] - reference[i + 2])));
                    if (d > DiffMin)
                        target[row + x] = 255;
                }
            }
            Marshal.Copy(highBytes, 0, high.Data, highBytes.Length);
            Marshal.Copy(lowBytes, 0, low.Data, lowBytes.Length);
            // 판이 열리며 밝아지는 첫 프레임들은 판 전체가 한 덩어리(넓이 9000~19000)로 잡힌다. 뛰는 다람쥐는 위 700, 아래 2200 안팎이다.
            raw[f] = [Components(high, 60, 1500), Components(low, 90, 4000)];
        });

        // 여러 프레임 같은 칸에 머무는 덩어리(도토리 빛, 커서, 판 장식)는 뛰는 다람쥐가 아니다.
        var cellCount = new Dictionary<(long, long), int>();
        foreach (var bands in raw)
        {
            foreach (var band in bands)
            {
                foreach (var c in band)
                {
                    var key = Cell(c.X, c.Y);
                    cellCount[key] = cellCount.GetValueOrDefault(key) + 1;
                }
            }
        }
        int stillMin = Math.Max(6, n / 4);
        var still = cellCount.Where(kv => kv.Value >= stillMin).Select(kv => kv.Key).ToHashSet();
        var clean = new (List<(double X, double Y, int Area)> High, List<(double X, double Y, int Area)> Low)[n];
        for (int f = 0; f < n; f++)
        {
            clean[f] = (Merge(raw[f][0]).Where(c => !still.Contains(Cell(c.X, c.Y))).ToList(),
                        Merge(raw[f][1]).Where(c => !still.Contains(Cell(c.X, c.Y))).ToList());
        }

        if (Environment.GetEnvironmentVariable("SQUIRREL_SWAPDUMP") == "1")
        {
            for (int f = 0; f < n; f++)
            {
                if (clean[f].High.Count + clean[f].Low.Count > 0)
                    Console.WriteLine($"궤적덩어리 f{f} H {string.Join(" ", clean[f].High.Select(c => $"({c.X:0},{c.Y:0})a{c.Area}"))} L {string.Join(" ", clean[f].Low.Select(c => $"({c.X:0},{c.Y:0})a{c.Area}"))}");
            }
        }

        // 덩어리가 보이는 프레임이 이어진 구간 하나가 자리 바꿈 한 번이다. 위·아래 덩어리가 같이 보인 적 없는 구간(도토리 빛)은 버린다.
        var segments = new List<(int First, int Last)>();
        int start = -1;
        for (int f = 0; f <= n; f++)
        {
            bool any = f < n && (clean[f].High.Count > 0 || clean[f].Low.Count > 0);
            if (any && start < 0)
                start = f;
            if (!any && start >= 0)
            {
                segments.Add((start, f - 1));
                start = -1;
            }
        }

        int seat = startSeat;
        var swaps = new List<Swap>();
        foreach (var (first, last) in segments)
        {
            bool both = false;
            for (int f = first; f <= last; f++)
                both |= clean[f].High.Count > 0 && clean[f].Low.Count > 0;
            if (!both)
                continue;
            // 3프레임 넘게 보이면서 위·아래 덩어리가 x로 20픽셀도 안 움직인 구간은 자리 바꿈이 아니다
            // (판이 열릴 때 도토리 빛이 한 자리 위에서 깜박이는 동안. 040315 녹화에서 사건 하나로 잡혔다).
            // 단, 위·아래가 서로 반대로 움직였으면 자리 바꿈이다. 12월 8일 00:35 Windows 판(초당 15장)에서 이웃 자리 바꿈(3↔4, 1↔2)은
            // 뛰는 한가운데 4~5프레임만 찍혀 x가 15~19픽셀밖에 안 움직였고, 이 조건에 걸려 두 번 다 버려져 2번(정답 1번)을 눌렀다.
            if (last - first + 1 >= 3 && Spread(clean, first, last, true) <= 20 && Spread(clean, first, last, false) <= 20
                && !Opposite(clean, first, last))
                continue;
            double best = double.MaxValue, next = double.MaxValue;
            (int A, int B)[] bestPairs = Candidates[0];
            foreach (var pairs in Candidates)
            {
                double cost = 0;
                for (int f = first; f <= last; f++)
                    cost += FrameCost(Top(clean[f].High), Top(clean[f].Low), pairs);
                cost /= last - first + 1;
                if (cost < best)
                {
                    next = best;
                    best = cost;
                    bestPairs = pairs;
                }
                else if (cost < next)
                {
                    next = cost;
                }
            }
            int before = seat;
            foreach (var (a, b) in bestPairs)
            {
                if (seat == a)
                {
                    seat = b;
                    break;
                }
                if (seat == b)
                {
                    seat = a;
                    break;
                }
            }
            swaps.Add(new Swap(first, last, bestPairs, best, next, before, seat));
        }
        return swaps.Count == 0 ? null : new Result(seat, swaps);
    }

    // 위 덩어리와 아래 덩어리가 구간 처음에서 끝까지 x로 반대 방향으로 6픽셀 넘게 갔는지(뛰는 두 마리). 도토리 빛은 제자리에 있다.
    private static bool Opposite((List<(double X, double Y, int Area)> High, List<(double X, double Y, int Area)> Low)[] clean, int first, int last)
    {
        static double? Shift(IEnumerable<List<(double X, double Y, int Area)>> bands)
        {
            var xs = bands.Where(b => b.Count > 0).Select(b => b.MaxBy(c => c.Area).X).ToList();
            return xs.Count >= 2 ? xs[^1] - xs[0] : null;
        }
        var range = Enumerable.Range(first, last - first + 1);
        double? high = Shift(range.Select(f => clean[f].High));
        double? low = Shift(range.Select(f => clean[f].Low));
        return high is double h && low is double l && h * l < 0 && Math.Abs(h) >= 6 && Math.Abs(l) >= 6;
    }

    private static double Spread((List<(double X, double Y, int Area)> High, List<(double X, double Y, int Area)> Low)[] clean, int first, int last, bool high)
    {
        double lo = double.MaxValue, hi = double.MinValue;
        for (int f = first; f <= last; f++)
        {
            foreach (var c in high ? clean[f].High : clean[f].Low)
            {
                lo = Math.Min(lo, c.X);
                hi = Math.Max(hi, c.X);
            }
        }
        return hi < lo ? 0 : hi - lo;
    }

    private static byte[] Median(List<byte[]> frames)
    {
        int n = frames.Count;
        int m = Math.Min(n, MedianFrames);
        var pick = new byte[m][];
        for (int k = 0; k < m; k++)
            pick[k] = frames[(int)((long)k * n / m)];
        var result = new byte[W * H * 3];
        int half = m / 2;
        Parallel.For(0, H, y =>
        {
            Span<int> hist = stackalloc int[256];
            for (int i = y * W * 3; i < (y + 1) * W * 3; i++)
            {
                hist.Clear();
                for (int k = 0; k < m; k++)
                    hist[pick[k][i]]++;
                int seen = 0, v = 0;
                for (; v < 256; v++)
                {
                    seen += hist[v];
                    if (seen > half)
                        break;
                }
                result[i] = (byte)Math.Min(v, 255);
            }
        });
        return result;
    }

    private static List<(double X, double Y, int Area)> Components(Mat mask, int minArea, int maxArea)
    {
        var list = new List<(double X, double Y, int Area)>();
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        int count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids, PixelConnectivity.Connectivity4);
        for (int i = 1; i < count; i++)
        {
            int area = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
            if (area >= minArea && area <= maxArea)
                list.Add((centroids.At<double>(i, 0), centroids.At<double>(i, 1), area));
        }
        return list;
    }

    private static (long, long) Cell(double x, double y) =>
        ((long)Math.Round(x / 6, MidpointRounding.ToEven), (long)Math.Round(y / 6, MidpointRounding.ToEven));

    // 한 마리가 몇 조각으로 갈라져 잡히면 x로 45픽셀 안의 조각을 합친다.
    private static List<(double X, double Y, int Area)> Merge(List<(double X, double Y, int Area)> blobs)
    {
        var sorted = blobs.OrderBy(b => b.X).ThenBy(b => b.Y).ToList();
        var merged = new List<(double X, double Y, int Area)>();
        foreach (var c in sorted)
        {
            if (merged.Count > 0 && Math.Abs(merged[^1].X - c.X) < 45)
            {
                var p = merged[^1];
                int area = p.Area + c.Area;
                merged[^1] = (((p.X * p.Area) + (c.X * c.Area)) / area, ((p.Y * p.Area) + (c.Y * c.Area)) / area, area);
            }
            else
            {
                merged.Add(c);
            }
        }
        return merged;
    }

    private static List<(double X, double Y)> Top(List<(double X, double Y, int Area)> blobs) =>
        blobs.OrderByDescending(b => b.Area).Take(4).Select(b => (b.X, b.Y)).ToList();

    private static double CurveCost(double x, double y, (int A, int B) pair, bool high)
    {
        double a = SeatX[pair.A], b = SeatX[pair.B];
        double lo = Math.Min(a, b), hi = Math.Max(a, b);
        int d = Math.Abs(pair.B - pair.A);
        double outside = Math.Max(0, Math.Max(lo - 20 - x, x - hi - 20));
        double u = Math.Clamp((x - lo) / (hi - lo), 0, 1);
        double predicted = high ? YHigh - (DepthHigh[d] * 4 * u * (1 - u)) : YLow + (DepthLow[d] * 4 * u * (1 - u));
        return outside + Math.Abs(y - predicted);
    }

    // 한 프레임을 후보 쌍(들)로 설명하는 비용. 쌍마다 위 덩어리 하나·아래 덩어리 하나를 맡기거나 비워 두고, 가장 싼 배정을 고른다.
    private static double FrameCost(List<(double X, double Y)> high, List<(double X, double Y)> low, (int A, int B)[] pairs)
    {
        double best = double.MaxValue;
        int nh = high.Count + 1, nl = low.Count + 1;
        int hCombos = pairs.Length == 1 ? nh : nh * nh;
        int lCombos = pairs.Length == 1 ? nl : nl * nl;
        Span<int> hs = stackalloc int[2];
        Span<int> ls = stackalloc int[2];
        for (int hc = 0; hc < hCombos; hc++)
        {
            hs[0] = (hc % nh) - 1;
            hs[1] = pairs.Length == 1 ? -1 : (hc / nh) - 1;
            if (pairs.Length == 2 && hs[0] >= 0 && hs[0] == hs[1])
                continue;
            for (int lc = 0; lc < lCombos; lc++)
            {
                ls[0] = (lc % nl) - 1;
                ls[1] = pairs.Length == 1 ? -1 : (lc / nl) - 1;
                if (pairs.Length == 2 && ls[0] >= 0 && ls[0] == ls[1])
                    continue;
                double cost = 0;
                int usedH = 0, usedL = 0;
                for (int p = 0; p < pairs.Length; p++)
                {
                    int hi = hs[p], li = ls[p];
                    if (hi < 0)
                    {
                        cost += PenaltyMiss;
                    }
                    else
                    {
                        cost += CurveCost(high[hi].X, high[hi].Y, pairs[p], true);
                        usedH++;
                    }
                    if (li < 0)
                    {
                        cost += PenaltyMiss;
                    }
                    else
                    {
                        cost += CurveCost(low[li].X, low[li].Y, pairs[p], false);
                        usedL++;
                    }
                    if (hi >= 0 && li >= 0)
                        cost += Math.Abs(high[hi].X + low[li].X - SeatX[pairs[p].A] - SeatX[pairs[p].B]);
                }
                cost += PenaltyExtra * (high.Count - usedH);
                cost += PenaltyExtra * (low.Count - usedL);
                if (cost < best)
                    best = cost;
            }
        }
        return best;
    }

    private static (int A, int B)[][] BuildCandidates()
    {
        var list = new List<(int A, int B)[]>();
        for (int a = 0; a < 4; a++)
        {
            for (int b = a + 1; b < 4; b++)
                list.Add([(a, b)]);
        }
        list.Add([(0, 1), (2, 3)]);
        list.Add([(0, 2), (1, 3)]);
        list.Add([(0, 3), (1, 2)]);
        return list.ToArray();
    }
}
