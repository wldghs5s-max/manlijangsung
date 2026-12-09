using System.Runtime.InteropServices;
using OpenCvSharp;

// 허풍선 첫 자음 ㅅ/ㅈ을 모양으로 따로 가린다(12/9 01:34 판: 화면은 '삭'인데 판독기가 '작'으로 읽어 오답).
// 이 글꼴의 ㅈ은 위에 곧은 가로획이 있고 ㅅ은 위가 뾰족하거나 둥근 아치다.
// 프레임마다 칸의 자음 덩어리(붉은 성분 150 미만, 3x3 열기로 잡음 점 제거)를 찾아
// - 덩어리 위 20% 줄이 덩어리 폭의 75% 이상을 덮거나, 바로 위 8줄에 폭의 60% 이상 가로획이 있으면 ㅈ 표
// - 위 20% 줄이 폭의 50% 이하이고 바로 위 가로획이 25% 이하이면 ㅅ 표
// 를 준다. 회차 동안 쌓은 표가 한쪽으로 2배 넘게 기울고 3표 이상일 때만 판정한다(그 밖에는 판독기 답을 그대로 둔다).
// 저장 영상 14개(통과한 판 11회차 + 눈으로 확인한 칸)의 ㅅ/ㅈ 23칸: 21칸 맞음, 2칸 판정 보류, 틀림 0.
// 모음이 오른쪽에 붙는 글자(ㅏ ㅓ ㅣ 등)와 아래에 붙는 글자(ㅗ ㅜ ㅡ 등)는 자음 위치가 달라 두 가지로 따로 센다.
sealed class ConsonantShape
{
    private const int Width = 382;
    private const int Height = 92;
    private const int RedInk = 150;
    private const int Half = 30;
    private static readonly double[] SlotX = [0.078, 0.205, 0.328, 0.455, 0.582, 0.735];

    private readonly int[,,] votes = new int[6, 2, 2]; // [자리, 0=옆모음 1=아래모음, 0=ㅅ 1=ㅈ]
    private readonly byte[] pixels = new byte[Width * Height * 3];

    public int Frames { get; private set; }

    public void Clear()
    {
        Array.Clear(votes);
        Frames = 0;
    }

    // crop은 글자 영역(BGR, 382x92)이다.
    public void Add(Mat crop)
    {
        if (crop.Width != Width || crop.Height != Height || crop.Type() != MatType.CV_8UC3)
            return;
        using Mat copy = crop.Clone();
        Marshal.Copy(copy.Data, pixels, 0, pixels.Length);
        Frames++;
        for (int slot = 0; slot < 6; slot++)
        {
            int cx = (int)(SlotX[slot] * Width);
            int x0 = Math.Max(0, cx - Half);
            int x1 = Math.Min(Width, cx + Half);
            bool[,] opened = Open(x0, x1);
            for (int layout = 0; layout < 2; layout++)
            {
                int vote = Vote(opened, layout == 0);
                if (vote >= 0)
                    votes[slot, layout, vote]++;
            }
        }
    }

    // 'ㅅ' 또는 'ㅈ', 표가 모자라거나 갈리면 null.
    public char? Verdict(int slot, bool vowelBeside, out string note)
    {
        int layout = vowelBeside ? 0 : 1;
        int s = votes[slot, layout, 0];
        int j = votes[slot, layout, 1];
        note = $"ㅅ{s}/ㅈ{j}";
        if (j > 2 * s && j >= 3)
            return 'ㅈ';
        if (s > 2 * j && s >= 3)
            return 'ㅅ';
        return null;
    }

    private bool[,] Open(int x0, int x1)
    {
        int w = x1 - x0;
        var ink = new bool[Height, w];
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < w; x++)
                ink[y, x] = pixels[((y * Width) + x0 + x) * 3 + 2] < RedInk;
        }
        var eroded = new bool[Height, w];
        for (int y = 1; y < Height - 1; y++)
        {
            for (int x = 1; x < w - 1; x++)
            {
                bool all = true;
                for (int dy = -1; dy <= 1 && all; dy++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (!ink[y + dy, x + dx])
                        {
                            all = false;
                            break;
                        }
                    }
                }
                eroded[y, x] = all;
            }
        }
        var opened = new bool[Height, w];
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < w; x++)
            {
                bool any = false;
                for (int dy = -1; dy <= 1 && !any; dy++)
                {
                    int yy = y + dy;
                    if (yy < 0 || yy >= Height)
                        continue;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int xx = x + dx;
                        if (xx >= 0 && xx < w && eroded[yy, xx])
                        {
                            any = true;
                            break;
                        }
                    }
                }
                opened[y, x] = any;
            }
        }
        return opened;
    }

    private const int MinHole = 8;

    // 덩어리 상자 안에서 상자 테두리와 이어지지 않은 빈 칸 수(구멍 넓이).
    private static int Holes(int[,] label, int id, int y0, int y1, int x0, int x1)
    {
        int h = y1 - y0 + 1;
        int w = x1 - x0 + 1;
        var seen = new bool[h, w];
        var queue = new Queue<(int Y, int X)>();
        void Seed(int y, int x)
        {
            if (label[y0 + y, x0 + x] == id || seen[y, x])
                return;
            seen[y, x] = true;
            queue.Enqueue((y, x));
        }
        for (int y = 0; y < h; y++)
        {
            Seed(y, 0);
            Seed(y, w - 1);
        }
        for (int x = 0; x < w; x++)
        {
            Seed(0, x);
            Seed(h - 1, x);
        }
        while (queue.Count > 0)
        {
            (int y, int x) = queue.Dequeue();
            if (y > 0) Seed(y - 1, x);
            if (y < h - 1) Seed(y + 1, x);
            if (x > 0) Seed(y, x - 1);
            if (x < w - 1) Seed(y, x + 1);
        }
        int holes = 0;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                if (label[y0 + y, x0 + x] != id && !seen[y, x])
                    holes++;
            }
        }
        return holes;
    }

    // 0=ㅅ 표, 1=ㅈ 표, -1=판정 없음.
    private static int Vote(bool[,] m, bool vowelBeside)
    {
        int h = m.GetLength(0);
        int w = m.GetLength(1);
        var label = new int[h, w];
        var queue = new Queue<(int Y, int X)>();
        int next = 0;
        int bestSize = 0, bestLabel = 0, bestY0 = 0, bestY1 = 0, bestX0 = 0, bestX1 = 0;
        for (int sy = 0; sy < h; sy++)
        {
            for (int sx = 0; sx < w; sx++)
            {
                if (!m[sy, sx] || label[sy, sx] != 0)
                    continue;
                next++;
                label[sy, sx] = next;
                queue.Enqueue((sy, sx));
                int size = 0, y0 = sy, y1 = sy, x0 = sx, x1 = sx;
                long sumY = 0, sumX = 0;
                while (queue.Count > 0)
                {
                    (int y, int x) = queue.Dequeue();
                    size++;
                    sumY += y;
                    sumX += x;
                    y0 = Math.Min(y0, y);
                    y1 = Math.Max(y1, y);
                    x0 = Math.Min(x0, x);
                    x1 = Math.Max(x1, x);
                    Visit(y + 1, x);
                    Visit(y - 1, x);
                    Visit(y, x + 1);
                    Visit(y, x - 1);
                }
                if (size < 40)
                    continue;
                double meanY = (double)sumY / size;
                double meanX = (double)sumX / size;
                int bh = y1 - y0 + 1;
                int bw = x1 - x0 + 1;
                if (meanY > 55 || (vowelBeside && meanX > w * 0.62))
                    continue;
                if (bh > 40 || bh < 10 || bw < 14 || bw > 50)
                    continue;
                // 구멍이 있는 덩어리(ㅇ 고리 등)는 ㅅ·ㅈ이 아니다. 12/10 01:32 3회차 '송'은 아래 ㅇ 고리의 윗변을 가로획으로 세어 ㅈ14/ㅅ3이 됐다.
                // 구멍 8칸 이상인 덩어리를 빼면 저장 영상 27칸이 맞음 25·보류 2·틀림 0(빼기 전 24·2·1)이고 다른 칸 판정은 그대로였다.
                if (Holes(label, next, y0, y1, x0, x1) >= MinHole)
                    continue;
                if (size > bestSize)
                {
                    bestSize = size;
                    bestLabel = next;
                    bestY0 = y0;
                    bestY1 = y1;
                    bestX0 = x0;
                    bestX1 = x1;
                }
            }
        }
        if (bestLabel == 0)
            return -1;

        int height = bestY1 - bestY0 + 1;
        int width = bestX1 - bestX0 + 1;
        int band = Math.Max(2, (int)Math.Round(0.2 * height, MidpointRounding.ToEven));
        int covered = 0;
        for (int x = bestX0; x <= bestX1; x++)
        {
            for (int y = bestY0; y < Math.Min(bestY0 + band, bestY1 + 1); y++)
            {
                if (label[y, x] == bestLabel)
                {
                    covered++;
                    break;
                }
            }
        }
        double top = (double)covered / width;

        double above = 0;
        if (bestY0 >= 3)
        {
            int from = Math.Max(0, bestY0 - 8);
            int to = Math.Max(0, bestY0 - 1);
            int hits = 0;
            for (int x = bestX0; x <= bestX1; x++)
            {
                for (int y = from; y < to; y++)
                {
                    if (m[y, x])
                    {
                        hits++;
                        break;
                    }
                }
            }
            above = (double)hits / width;
        }

        if (top >= 0.75 || above >= 0.6)
            return 1;
        if (top <= 0.5 && above <= 0.25)
            return 0;
        return -1;

        void Visit(int y, int x)
        {
            if (y < 0 || y >= h || x < 0 || x >= w || !m[y, x] || label[y, x] != 0)
                return;
            label[y, x] = next;
            queue.Enqueue((y, x));
        }
    }

    // 저장한 글자 영역 프레임 띠(382x92 프레임을 세로로 이어 붙임)로 판정을 확인한다.
    // 12/9 01:34 1회차 넷째 자리 '삭'(판독기가 '작'으로 읽어 오답), 12/8 20:43 둘째 자리 '장'(통과한 판), 12/10 01:32 3회차 여섯째 '송'.
    public static void Check(List<string> failures)
    {
        Expect(failures, "Verification/consonant-siot-sak-0134.png", 3, true, 'ㅅ');
        Expect(failures, "Verification/consonant-jieut-jang-2043.png", 1, true, 'ㅈ');
        // 12/10 01:32 3회차 여섯째 '송'(모음 아래). 아래 ㅇ 고리를 ㅈ 가로획으로 세지 않아야 한다.
        Expect(failures, "Verification/consonant-siot-song-0132.png", 5, false, 'ㅅ');
    }

    private static void Expect(List<string> failures, string path, int slot, bool vowelBeside, char want)
    {
        string full = Path.GetFullPath(path);
        if (!File.Exists(full))
        {
            failures.Add("ㅅ/ㅈ 점검 그림 없음 " + full);
            return;
        }
        using Mat strip = Cv2.ImRead(full, ImreadModes.Color);
        if (strip.Width != Width || strip.Height % Height != 0)
        {
            failures.Add($"ㅅ/ㅈ 점검 그림 크기가 {Width}x{Height}의 배수가 아닙니다 {full}");
            return;
        }
        var shape = new ConsonantShape();
        for (int y = 0; y < strip.Height; y += Height)
        {
            using var frame = new Mat(strip, new Rect(0, y, Width, Height));
            shape.Add(frame);
        }
        char? got = shape.Verdict(slot, vowelBeside, out string note);
        if (got != want)
            failures.Add($"ㅅ/ㅈ 모양 판정이 {Path.GetFileName(path)} 자리{slot + 1}에서 {want}가 아니라 {(got?.ToString() ?? "보류")}입니다({note}).");
        else
            Console.WriteLine($"ㅅ/ㅈ 모양 {Path.GetFileName(path)} 자리{slot + 1} {want} ({note})");
    }
}
