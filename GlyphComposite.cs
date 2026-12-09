using System.Runtime.InteropServices;
using OpenCvSharp;

// 허풍선 글자는 진짜 글자와 색이 다른 가짜 글자가 번갈아 깜박이고, 잔상과 검은 점 잡음이 섞인다.
// 한 프레임씩 읽으면 가짜 글자나 잡음 낀 모양을 진짜로 읽는 일이 생긴다(200310 1회차, 162442 등).
// 그래서 여러 프레임에서 칸마다 잉크가 찍힌 빈도를 쌓아, 자주 남는 획만 그린 그림을 따로 판독한다.
// 잉크 기준은 두 가지다: 붉은 성분이 130 미만인 점, 그 프레임 밝기 70% 지점보다 55 이상 어두운 점.
// 12/6 04:42 세 판 연속 실패(계정 잠김): 사라지는 중인 가짜 글자의 점무늬 획과 검은 점 잡음이 빈도에 섞여
// 상→장, 정→청, 슴→습처럼 획이 하나 더 붙은 글자로 읽혔다. 그래서 붉은 잉크를 프레임마다 다듬은 두 가지를 더 쌓는다.
// - 열기: 상하좌우 이웃이 다 잉크인 점만 남긴 뒤(침식) 다시 넓힌다(팽창). 1~2픽셀 점과 점무늬가 빠진다.
// - 속찬: 둘레 3x3 아홉 칸 중 7칸 이상이 잉크인 잉크 점만 센다. 점무늬(반쯤 빈 칸)가 빠진다.
sealed class GlyphComposite
{
    private const int RedInk = 130;
    private const double LumaDrop = 55;
    private const int Scale = 3;
    private const int Border = 24;

    private readonly int width;
    private readonly int height;
    private readonly int[] red;
    private readonly int[] luma;
    private readonly int[] opened;
    private readonly int[] solid;
    private readonly bool[] redMask;
    private readonly bool[] eroded;
    private readonly byte[] pixels;
    private readonly double[] lumaValues;
    private readonly double[] sorted;

    public GlyphComposite(int width, int height)
    {
        this.width = width;
        this.height = height;
        red = new int[width * height];
        luma = new int[width * height];
        opened = new int[width * height];
        solid = new int[width * height];
        redMask = new bool[width * height];
        eroded = new bool[width * height];
        pixels = new byte[width * height * 3];
        lumaValues = new double[width * height];
        sorted = new double[width * height];
    }

    public int Frames { get; private set; }

    public void Clear()
    {
        Array.Clear(red);
        Array.Clear(luma);
        Array.Clear(opened);
        Array.Clear(solid);
        Frames = 0;
    }

    // crop은 글자 영역(BGR)이다.
    public void Add(Mat crop)
    {
        if (crop.Width != width || crop.Height != height || crop.Type() != MatType.CV_8UC3)
            return;
        using Mat copy = crop.Clone();
        Marshal.Copy(copy.Data, pixels, 0, pixels.Length);
        int count = width * height;
        for (int i = 0; i < count; i++)
        {
            int b = pixels[i * 3];
            int g = pixels[(i * 3) + 1];
            int r = pixels[(i * 3) + 2];
            lumaValues[i] = (0.299 * r) + (0.587 * g) + (0.114 * b);
            redMask[i] = r < RedInk;
            if (redMask[i])
                red[i]++;
        }
        AddCleanedInk();

        Array.Copy(lumaValues, sorted, count);
        Array.Sort(sorted);
        double position = (count - 1) * 0.70;
        int lower = (int)Math.Floor(position);
        int upper = Math.Min(lower + 1, count - 1);
        double p70 = sorted[lower] + ((sorted[upper] - sorted[lower]) * (position - lower));
        double dark = p70 - LumaDrop;
        for (int i = 0; i < count; i++)
        {
            if (lumaValues[i] < dark)
                luma[i]++;
        }
        Frames++;
    }

    // 열기(침식 뒤 팽창, 상하좌우 이웃)와 속찬 잉크(3x3 중 7칸 이상)를 이 프레임 붉은 잉크에서 만들어 센다.
    private void AddCleanedInk()
    {
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width) + x;
                bool keep = redMask[i]
                    && (y == 0 || redMask[i - width])
                    && (y == height - 1 || redMask[i + width])
                    && (x == 0 || redMask[i - 1])
                    && (x == width - 1 || redMask[i + 1]);
                eroded[i] = keep;
            }
        }
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width) + x;
                bool grown = eroded[i]
                    || (y > 0 && eroded[i - width])
                    || (y < height - 1 && eroded[i + width])
                    || (x > 0 && eroded[i - 1])
                    || (x < width - 1 && eroded[i + 1]);
                if (grown)
                    opened[i]++;
                if (!redMask[i])
                    continue;
                int around = 0;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int yy = y + dy;
                    if (yy < 0 || yy >= height)
                        continue;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int xx = x + dx;
                        if (xx >= 0 && xx < width && redMask[(yy * width) + xx])
                            around++;
                    }
                }
                if (around >= 7)
                    solid[i]++;
            }
        }
    }

    // 판독에 넘길 그림 열한 장(아홉 장 + 둥근 그림 두 장). 흰 바탕 검은 글씨, 3배 확대, 사방 24픽셀 흰 테두리(기존 한 장 판독과 같은 배치).
    public List<Mat> Variants() =>
    [
        Binary(red, 0.25),
        Binary(red, 0.30),
        Binary(red, 0.35),
        Binary(luma, 0.35),
        Gray(luma, 2.5),
        Binary(opened, 0.20),
        Binary(opened, 0.30),
        Binary(solid, 0.20),
        Binary(solid, 0.30),
        Rounded(red, 0.30, 3),
        Rounded(red, 0.35, 4)
    ];

    // 앞 아홉 장이 일반 표(9표 만점), 뒤 둥근 그림 두 장은 ㅇ/ㅁ 가리기에만 쓴다.
    public const int FirstRoundedVariant = 9;

    public static string VariantName(int index) => index switch
    {
        0 => "붉은잉크25",
        1 => "붉은잉크30",
        2 => "붉은잉크35",
        3 => "어두움35",
        4 => "어두움농담",
        5 => "열기20",
        6 => "열기30",
        7 => "속찬20",
        8 => "속찬30",
        9 => "둥근30",
        _ => "둥근35"
    };

    private Mat Binary(int[] counts, double threshold)
    {
        var image = new byte[counts.Length];
        for (int i = 0; i < counts.Length; i++)
            image[i] = (double)counts[i] / Frames >= threshold ? (byte)0 : (byte)255;
        return Finish(image, InterpolationFlags.Nearest);
    }

    // 12/9 01:34 판: 이 글꼴의 ㅇ은 모서리를 깎은 팔각형이라 판독기가 '옥'을 '목'으로 읽었다.
    // 3배 확대한 흑백 그림을 가우스 흐림(시그마 3~4픽셀) 뒤 다시 반으로 끊으면 모서리가 둥글어져 ㅇ으로 읽힌다.
    // 저장 영상 15회차 실험(Vision): 흐림 없는 30% 44칸, 흐림 3 → 45칸 / 35% 흐림 없음 37칸, 흐림 4 → 47칸(72칸 중).
    // 01:34 3회차 '옥'은 흐림 그림 여섯 장 중 여섯 장이 맞게 읽었다(흐림 없는 그림은 세 장 모두 '목').
    private Mat Rounded(int[] counts, double threshold, double sigma)
    {
        var image = new byte[counts.Length];
        for (int i = 0; i < counts.Length; i++)
            image[i] = (double)counts[i] / Frames >= threshold ? (byte)0 : (byte)255;
        using var small = new Mat(height, width, MatType.CV_8UC1);
        Marshal.Copy(image, 0, small.Data, image.Length);
        using var large = new Mat();
        Cv2.Resize(small, large, new Size(width * Scale, height * Scale), 0, 0, InterpolationFlags.Nearest);
        using var blurred = new Mat();
        Cv2.GaussianBlur(large, blurred, new Size(0, 0), sigma);
        using var cut = new Mat();
        Cv2.Threshold(blurred, cut, 127, 255, ThresholdTypes.Binary);
        var bordered = new Mat();
        Cv2.CopyMakeBorder(cut, bordered, Border, Border, Border, Border, BorderTypes.Constant, Scalar.All(255));
        return bordered;
    }

    private Mat Gray(int[] counts, double gain)
    {
        var image = new byte[counts.Length];
        for (int i = 0; i < counts.Length; i++)
        {
            double ink = Math.Clamp((double)counts[i] / Frames * gain, 0, 1);
            image[i] = (byte)(255 * (1 - ink));
        }
        return Finish(image, InterpolationFlags.Lanczos4);
    }

    private Mat Finish(byte[] image, InterpolationFlags interpolation)
    {
        using var small = new Mat(height, width, MatType.CV_8UC1);
        Marshal.Copy(image, 0, small.Data, image.Length);
        using var large = new Mat();
        Cv2.Resize(small, large, new Size(width * Scale, height * Scale), 0, 0, interpolation);
        var bordered = new Mat();
        Cv2.CopyMakeBorder(large, bordered, Border, Border, Border, Border, BorderTypes.Constant, Scalar.All(255));
        return bordered;
    }
}
