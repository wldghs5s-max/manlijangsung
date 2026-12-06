using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

// 허풍선 글자 전용 판별기(tools/glyph-train 으로 학습한 ONNX). 글자 영역(382x92)에서 칸마다 폭 64 창을 잘라
// 96x64로 줄여 넣고, 칸마다 음절 확률(첫 클래스는 빈 칸)을 돌려준다. 전처리는 tools/glyph-train/glyphs.py window()와 같다.
// 모델 찾는 순서: 실행 파일 옆 Models/glyph → 실행 파일에 넣은 리소스 → 작업 폴더 .work/glyph-model
sealed class GlyphClassifier : IDisposable
{
    public const int WindowWidth = 64;
    public const int InputHeight = 96;
    public const int InputWidth = 64;

    private static readonly object Gate = new();
    private static GlyphClassifier? shared;
    private static bool searched;

    private readonly InferenceSession session;
    private readonly string inputName;

    private GlyphClassifier(byte[] model, string[] classes, string source)
    {
        var options = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
        options.IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
        session = new InferenceSession(model, options);
        inputName = session.InputMetadata.Keys.First();
        Classes = classes;
        Source = source;
    }

    public string[] Classes { get; }
    public string Source { get; }

    // 모델이 없으면 null. 한 번만 찾는다.
    public static GlyphClassifier? Shared
    {
        get
        {
            lock (Gate)
            {
                if (searched)
                    return shared;
                searched = true;
                shared = Load();
                return shared;
            }
        }
    }

    private static GlyphClassifier? Load()
    {
        foreach (string dir in new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Models", "glyph"),
        })
        {
            string onnx = Path.Combine(dir, "glyph.onnx");
            string classes = Path.Combine(dir, "classes.txt");
            if (File.Exists(onnx) && File.Exists(classes))
                return new GlyphClassifier(File.ReadAllBytes(onnx), File.ReadAllLines(classes, System.Text.Encoding.UTF8), dir);
        }

        var assembly = typeof(GlyphClassifier).Assembly;
        using (Stream? model = assembly.GetManifestResourceStream("models/glyph.onnx"))
        using (Stream? list = assembly.GetManifestResourceStream("models/classes.txt"))
        {
            if (model is not null && list is not null)
            {
                using var buffer = new MemoryStream();
                model.CopyTo(buffer);
                using var reader = new StreamReader(list, System.Text.Encoding.UTF8);
                string[] classes = reader.ReadToEnd().Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Length > 0).ToArray();
                return new GlyphClassifier(buffer.ToArray(), classes, "실행 파일 내장");
            }
        }

        string dev = Path.Combine(Directory.GetCurrentDirectory(), ".work", "glyph-model");
        if (File.Exists(Path.Combine(dev, "glyph.onnx")) && File.Exists(Path.Combine(dev, "classes.txt")))
            return new GlyphClassifier(File.ReadAllBytes(Path.Combine(dev, "glyph.onnx")), File.ReadAllLines(Path.Combine(dev, "classes.txt"), System.Text.Encoding.UTF8), dev);
        return null;
    }

    // strip: 글자 영역(BGR). slotCenters: 칸 가운데 x(픽셀). 결과[칸][클래스] 확률(softmax).
    public float[][] Classify(Mat strip, IReadOnlyList<double> slotCenters)
    {
        int n = slotCenters.Count;
        var tensor = new DenseTensor<float>([n, 3, InputHeight, InputWidth]);
        using var padded = new Mat();
        Cv2.CopyMakeBorder(strip, padded, 0, 0, WindowWidth, WindowWidth, BorderTypes.Replicate);
        var row = new byte[InputWidth * 3];
        for (int i = 0; i < n; i++)
        {
            int cx = (int)Math.Round(slotCenters[i], MidpointRounding.ToEven);
            int x0 = cx - (WindowWidth / 2) + WindowWidth;
            using var crop = new Mat(padded, new Rect(x0, 0, WindowWidth, strip.Height));
            using var resized = new Mat();
            Cv2.Resize(crop, resized, new Size(InputWidth, InputHeight), 0, 0, InterpolationFlags.Area);
            for (int y = 0; y < InputHeight; y++)
            {
                System.Runtime.InteropServices.Marshal.Copy(resized.Ptr(y), row, 0, row.Length);
                for (int x = 0; x < InputWidth; x++)
                {
                    for (int c = 0; c < 3; c++)
                        tensor[i, c, y, x] = (row[(x * 3) + c] / 255f - 0.5f) / 0.5f;
                }
            }
        }

        using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs =
            session.Run([NamedOnnxValue.CreateFromTensor(inputName, tensor)]);
        Tensor<float> logits = outputs.First().AsTensor<float>();
        int classes = logits.Dimensions[1];
        var result = new float[n][];
        for (int i = 0; i < n; i++)
        {
            float max = float.MinValue;
            for (int c = 0; c < classes; c++)
                max = Math.Max(max, logits[i, c]);
            var p = new float[classes];
            double sum = 0;
            for (int c = 0; c < classes; c++)
            {
                p[c] = MathF.Exp(logits[i, c] - max);
                sum += p[c];
            }
            for (int c = 0; c < classes; c++)
                p[c] = (float)(p[c] / sum);
            result[i] = p;
        }
        return result;
    }

    public void Dispose() => session.Dispose();
}
