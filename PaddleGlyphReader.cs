using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

// PaddleOCR PP-OCRv5 한국어 인식 모델(ONNX, Apache-2.0)로 허풍선 글자를 읽는다.
// 모델: rec.onnx + dict.txt. 실행 파일 옆 Models/paddle-korean 또는 작업 폴더 .work/paddle-korean 에서 찾는다.
// 인식 모델만 쓰고 글자 위치 찾기는 하지 않는다. 허풍선 글자 영역은 위치가 고정이라 기존 칸 계산을 그대로 쓴다.
sealed class PaddleGlyphReader : IDisposable
{
    private readonly InferenceSession session;
    private readonly string inputName;
    private readonly string[] labels;
    private readonly int height;

    private PaddleGlyphReader(string folder)
    {
        var options = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
        options.IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
        session = new InferenceSession(Path.Combine(folder, "rec.onnx"), options);
        inputName = session.InputMetadata.Keys.First();
        int[] dims = session.InputMetadata[inputName].Dimensions;
        height = dims.Length == 4 && dims[2] > 0 ? dims[2] : 48;

        // CTC 클래스: 0은 빈칸(blank), 1..N은 사전 줄 순서, 마지막은 띄어쓰기.
        string[] dict = File.ReadAllLines(Path.Combine(folder, "dict.txt"), System.Text.Encoding.UTF8);
        labels = new string[dict.Length + 2];
        labels[0] = "";
        for (int i = 0; i < dict.Length; i++)
            labels[i + 1] = dict[i];
        labels[^1] = " ";
    }

    public static string? FindModel()
    {
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "Models", "paddle-korean"),
            Path.Combine(Directory.GetCurrentDirectory(), ".work", "paddle-korean"),
        ];
        return candidates.FirstOrDefault(dir => File.Exists(Path.Combine(dir, "rec.onnx")) && File.Exists(Path.Combine(dir, "dict.txt")));
    }

    public static PaddleGlyphReader Open()
    {
        string folder = FindModel()
            ?? throw new FileNotFoundException("PaddleOCR 한국어 모델(Models/paddle-korean/rec.onnx, dict.txt)이 없습니다.");
        return new PaddleGlyphReader(folder);
    }

    public string Describe() => $"PP-OCRv5 한국어 | 입력 높이 {height} | 클래스 {labels.Length}";

    // 한 줄을 읽어 글자마다 (글자, 확률, 그림 안 가운데 x 픽셀)을 돌려준다.
    public List<(char Glyph, float Prob, double X)> Recognize(Mat gray)
    {
        var result = new List<(char, float, double)>();
        if (gray.Empty() || gray.Width < 2 || gray.Height < 2)
            return result;

        double scale = height / (double)gray.Height;
        int width = Math.Max(height / 2, (int)Math.Ceiling(gray.Width * scale));
        width = Math.Min(width, 3200);
        using var resized = new Mat();
        Cv2.Resize(gray, resized, new Size(width, height), 0, 0, InterpolationFlags.Linear);

        var tensor = new DenseTensor<float>([1, 3, height, width]);
        var row = new byte[width];
        for (int y = 0; y < height; y++)
        {
            System.Runtime.InteropServices.Marshal.Copy(resized.Ptr(y), row, 0, width);
            for (int x = 0; x < width; x++)
            {
                float v = (row[x] / 255f - 0.5f) / 0.5f;
                tensor[0, 0, y, x] = v;
                tensor[0, 1, y, x] = v;
                tensor[0, 2, y, x] = v;
            }
        }

        using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs =
            session.Run([NamedOnnxValue.CreateFromTensor(inputName, tensor)]);
        Tensor<float> probs = outputs.First().AsTensor<float>();
        int steps = probs.Dimensions[1];
        int classes = probs.Dimensions[2];

        int previous = 0;
        int runStart = 0;
        float runBest = 0;
        for (int t = 0; t <= steps; t++)
        {
            int best = 0;
            float bestProb = 0;
            if (t < steps)
            {
                for (int c = 0; c < classes; c++)
                {
                    float p = probs[0, t, c];
                    if (p > bestProb)
                    {
                        bestProb = p;
                        best = c;
                    }
                }
            }

            if (t == steps || best != previous)
            {
                if (previous != 0 && previous < labels.Length && labels[previous].Length == 1)
                {
                    double center = (runStart + t) / 2.0 / steps * width / scale;
                    result.Add((labels[previous][0], runBest, center));
                }
                previous = best;
                runStart = t;
                runBest = bestProb;
            }
            else
            {
                runBest = Math.Max(runBest, bestProb);
            }
        }
        return result;
    }

    // 한글 음절 클래스 번호(가~힣). 허풍선 답은 늘 한글 음절 여섯 개다.
    private int[]? syllableClasses;

    public int ClassCount => labels.Length;
    public string Label(int index) => labels[index];

    public int[] SyllableClasses => syllableClasses ??= Enumerable.Range(0, labels.Length)
        .Where(i => labels[i].Length == 1 && labels[i][0] >= '가' && labels[i][0] <= '힣')
        .ToArray();

    // 그림 한 장의 CTC 확률을 칸별로 모은다. slotOf(그림 x 픽셀) → 칸 번호(-1이면 버림).
    // 결과[칸][클래스] = 그 칸에 속한 시점들 가운데 그 음절의 가장 높은 확률.
    public float[][] SlotScores(Mat image, Func<double, int> slotOf, int slots = 6)
    {
        var scores = new float[slots][];
        for (int s = 0; s < slots; s++)
            scores[s] = new float[labels.Length];
        if (image.Empty() || image.Width < 2 || image.Height < 2)
            return scores;

        double scale = height / (double)image.Height;
        int width = Math.Min(3200, Math.Max(height / 2, (int)Math.Ceiling(image.Width * scale)));
        using var resized = new Mat();
        Cv2.Resize(image, resized, new Size(width, height), 0, 0, InterpolationFlags.Linear);
        bool color = resized.Channels() == 3;

        var tensor = new DenseTensor<float>([1, 3, height, width]);
        var row = new byte[width * (color ? 3 : 1)];
        for (int y = 0; y < height; y++)
        {
            System.Runtime.InteropServices.Marshal.Copy(resized.Ptr(y), row, 0, row.Length);
            for (int x = 0; x < width; x++)
            {
                for (int c = 0; c < 3; c++)
                {
                    byte v = color ? row[(x * 3) + c] : row[x];
                    tensor[0, c, y, x] = (v / 255f - 0.5f) / 0.5f;
                }
            }
        }

        using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs =
            session.Run([NamedOnnxValue.CreateFromTensor(inputName, tensor)]);
        Tensor<float> probs = outputs.First().AsTensor<float>();
        int steps = probs.Dimensions[1];
        int[] syllables = SyllableClasses;
        for (int t = 0; t < steps; t++)
        {
            double x = (t + 0.5) / steps * width / scale;
            int slot = slotOf(x);
            if (slot < 0 || slot >= slots)
                continue;
            float[] target = scores[slot];
            foreach (int c in syllables)
            {
                float p = probs[0, t, c];
                if (p > target[c])
                    target[c] = p;
            }
        }
        return scores;
    }

    public void Dispose() => session.Dispose();
}
