using System.Text.Json;
using OpenCvSharp;

// 허풍선 판독 실험실(--puzzle-lab 폴더 [그림저장폴더]). 실전 기록(clip.avi + event.json)의 통과 회차 프레임만 골라
// PaddleOCR에 넣는 그림 만들기(전처리)와 프레임 사이 표 모으기(투표)를 여러 가지로 바꿔 정답률을 비교한다.
// 게임에는 아무 입력도 보내지 않는다.
static class PuzzleLab
{
    private sealed record Variant(string Name, Func<Mat, Mat> Make, Func<double, double> ToCrop);

    private const int Pad = 16;

    public static int Run(string root, string? dumpDir)
    {
        var dirs = Directory.EnumerateFiles(root, "event.json", SearchOption.AllDirectories)
            .Select(Path.GetDirectoryName).Where(d => d is not null && File.Exists(Path.Combine(d, "clip.avi")))
            .Select(d => d!).OrderBy(d => Path.GetFileName(d), StringComparer.Ordinal).ToList();

        using PaddleGlyphReader paddle = PaddleGlyphReader.Open();
        Console.WriteLine(paddle.Describe());
        Rect area = CharacterPuzzleReader.GlyphRect;
        Variant[] variants = MakeVariants(area.Width);
        string[] aggs = ["표", "합", "로그"];
        // 결과[변형][투표방식] = (맞은 글자, 맞은 판)
        var tally = new Dictionary<string, (int Chars, int Exact)>();
        var margins = new List<string>();
        int episodes = 0;

        foreach (string dir in dirs)
        {
            string id = Path.GetFileName(dir);
            if (!TryTruth(Path.Combine(dir, "event.json"), out string truth, out double[] times))
                continue;
            List<Mat> crops = LastAttemptCrops(id, Path.Combine(dir, "clip.avi"), times, area);
            if (crops.Count == 0)
            {
                Console.WriteLine($"{id} | 판을 찾지 못함");
                continue;
            }
            episodes++;

            if (dumpDir is not null && episodes <= 3)
                Dump(dumpDir, id, crops, variants);

            var lines = new List<string>();
            var sums = new Dictionary<string, float[][]>();
            foreach (Variant variant in variants)
            {
                var vote = NewScores(paddle.ClassCount);
                var sum = NewScores(paddle.ClassCount);
                var log = NewScores(paddle.ClassCount);
                foreach (Mat crop in crops)
                {
                    using Mat image = variant.Make(crop);
                    float[][] scores = paddle.SlotScores(image, x => SlotOf(variant.ToCrop(x)));
                    Accumulate(scores, vote, sum, log, paddle.SyllableClasses);
                }
                sums[variant.Name] = sum;
                foreach ((string agg, float[][] s) in new[] { ("표", vote), ("합", sum), ("로그", log) })
                {
                    string read = Decide(s, paddle, out _);
                    Score(tally, $"{variant.Name}/{agg}", read, truth);
                    if (agg == "합")
                        lines.Add($"{variant.Name}:{read}");
                }
            }

            // 프레임 잉크를 쌓은 합성 그림(기존 맥 방식) 아홉 장을 한 번씩 읽어 합친다.
            var ink = new GlyphComposite(area.Width, area.Height);
            foreach (Mat crop in crops)
                ink.Add(crop);
            var compSum = NewScores(paddle.ClassCount);
            List<Mat> comps = ink.Variants();
            foreach (Mat comp in comps)
            {
                float[][] scores = paddle.SlotScores(comp, x => SlotOf((x - 24) / (3.0 * area.Width)));
                Accumulate(scores, NewScores(paddle.ClassCount), compSum, NewScores(paddle.ClassCount), paddle.SyllableClasses);
                comp.Dispose();
            }
            string compRead = Decide(compSum, paddle, out _);
            Score(tally, "합성9장/합", compRead, truth);
            lines.Add($"합성:{compRead}");

            // 여러 변형 합을 더한 조합.
            foreach (string[] combo in new[] { new[] { "회색", "빨강" }, new[] { "회색", "빨강", "색" }, new[] { "빨강", "빨강늘임", "빨강잉크" }, new[] { "회색", "회색늘임", "빨강", "빨강늘임", "색" } })
            {
                var total = NewScores(paddle.ClassCount);
                foreach (string name in combo)
                    Add(total, sums[name]);
                string read = Decide(total, paddle, out string margin);
                string key = "조합(" + string.Join("+", combo) + ")";
                Score(tally, key, read, truth);
                if (combo.Length == 5)
                    margins.Add($"{id} | 정답 {truth} | 조합5 {read} {(read == truth ? "O" : "X")} | {margin}");
            }

            Console.WriteLine($"{id} | 정답 {truth} | 프레임 {crops.Count} | {string.Join(" ", lines)}");
            foreach (Mat crop in crops)
                crop.Dispose();
        }

        Console.WriteLine();
        Console.WriteLine($"채점 {episodes}판 (글자 {episodes * 6}개)");
        foreach (var pair in tally.OrderByDescending(p => p.Value.Chars).ThenByDescending(p => p.Value.Exact))
            Console.WriteLine($"{pair.Key,-36} 글자 {pair.Value.Chars,3}/{episodes * 6} | 판 {pair.Value.Exact,2}/{episodes}");
        Console.WriteLine();
        Console.WriteLine("확신 정도(조합5, 칸별 1등 몫/2등 몫):");
        foreach (string line in margins)
            Console.WriteLine(line);
        return 0;
    }

    // 학습용 내보내기(--puzzle-export 출력폴더 기록폴더...): 통과 회차의 글자 영역(382x92, BGR)을 프레임마다 PNG로 저장하고
    // labels.tsv(파일, 판id, 정답, 프레임번호)를 쓴다. 기록 폴더는 event.json이 있는 실전 기록이나, 정답 파일에 있는 영상(mp4)이다.
    public static int Export(string outDir, IEnumerable<string> sources)
    {
        Directory.CreateDirectory(outDir);
        Rect area = CharacterPuzzleReader.GlyphRect;
        using var labels = new StreamWriter(Path.Combine(outDir, "labels.tsv"), false, new System.Text.UTF8Encoding(false));
        labels.WriteLine("file\tpuzzle\ttruth\tframe");
        var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string answers = Path.Combine(Directory.GetCurrentDirectory(), "Verification", "character-answers.txt");
        if (File.Exists(answers))
        {
            foreach (string line in File.ReadAllLines(answers))
            {
                string[] parts = line.Split('\t');
                if (parts.Length == 2 && !line.StartsWith('#'))
                    known[parts[0].Trim()] = parts[1].Trim().Normalize(System.Text.NormalizationForm.FormC);
            }
        }

        int puzzles = 0, frames = 0;
        foreach (string source in sources)
        {
            var jobs = new List<(string Id, string Clip, string Truth, double[] Times)>();
            if (Directory.Exists(source))
            {
                foreach (string ev in Directory.EnumerateFiles(source, "event.json", SearchOption.AllDirectories))
                {
                    string dir = Path.GetDirectoryName(ev)!;
                    string clip = Path.Combine(dir, "clip.avi");
                    string id = Path.GetFileName(dir);
                    bool found = TryTruth(ev, out string truth, out double[] times);
                    // 사람이 확인한 정답이 있으면 그걸 쓴다(153333: 게임은 습쾅이살수사를 통과시켰지만 화면 글자는 슴쾡이살수사).
                    string human = id.Length > 7 ? id[^6..] + ".avi" : "";
                    if (known.TryGetValue(human, out string? confirmed))
                    {
                        truth = confirmed;
                        found = true;
                    }
                    if (File.Exists(clip) && found)
                        jobs.Add((id, clip, truth, times));
                }
            }
            else if (File.Exists(source) && known.TryGetValue(Path.GetFileName(source), out string? truth))
            {
                jobs.Add((Path.GetFileNameWithoutExtension(source), source, truth, []));
            }

            foreach ((string id, string clip, string truth, double[] times) in jobs.OrderBy(j => j.Id, StringComparer.Ordinal))
            {
                List<Mat> crops = LastAttemptCrops(id, clip, times, area);
                for (int i = 0; i < crops.Count; i++)
                {
                    string name = $"{id}_{i:0000}.png";
                    Cv2.ImWrite(Path.Combine(outDir, name), crops[i]);
                    labels.WriteLine($"{name}\t{id}\t{truth}\t{i}");
                    crops[i].Dispose();
                }
                puzzles++;
                frames += crops.Count;
                Console.WriteLine($"{id} | {truth} | 프레임 {crops.Count}");
            }
        }
        Console.WriteLine($"내보냄: {puzzles}판, 프레임 {frames}장 → {outDir}");
        return 0;
    }

    private static Variant[] MakeVariants(int cropWidth)
    {
        Func<double, double> padded = x => (x - Pad) / cropWidth;
        return
        [
            new("기존강화", crop =>
            {
                using var gray = new Mat();
                Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);
                return CharacterPuzzleReader.EnhanceForLab(gray);
            }, x => (x - 24) / (3.0 * cropWidth)),
            new("회색", crop => PadGray(ToGray(crop)), padded),
            new("회색늘임", crop => PadGray(Stretch(ToGray(crop))), padded),
            new("빨강", crop => PadGray(Channel(crop, 2)), padded),
            new("빨강늘임", crop => PadGray(Stretch(Channel(crop, 2))), padded),
            new("빨강잉크", crop =>
            {
                using Mat red = Channel(crop, 2);
                var mask = new Mat();
                Cv2.Threshold(red, mask, 129, 255, ThresholdTypes.Binary);
                return PadGray(mask, white: true);
            }, padded),
            new("색", crop =>
            {
                var padded3 = new Mat();
                Cv2.CopyMakeBorder(crop, padded3, Pad, Pad, Pad, Pad, BorderTypes.Replicate);
                return padded3;
            }, padded),
        ];
    }

    private static Mat ToGray(Mat crop)
    {
        var gray = new Mat();
        Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);
        return gray;
    }

    private static Mat Channel(Mat crop, int index)
    {
        Mat[] parts = Cv2.Split(crop);
        for (int i = 0; i < parts.Length; i++)
        {
            if (i != index)
                parts[i].Dispose();
        }
        return parts[index];
    }

    private static Mat Stretch(Mat gray)
    {
        using (gray)
        {
            using var f = new Mat();
            gray.ConvertTo(f, MatType.CV_32FC1);
            var data = new float[gray.Rows * gray.Cols];
            System.Runtime.InteropServices.Marshal.Copy(f.Data, data, 0, data.Length);
            Array.Sort(data);
            float low = data[(int)((data.Length - 1) * 0.12)];
            float high = Math.Max(low + 12, data[(int)((data.Length - 1) * 0.78)]);
            double scale = 255.0 / (high - low);
            var stretched = new Mat();
            gray.ConvertTo(stretched, MatType.CV_8UC1, scale, -low * scale);
            return stretched;
        }
    }

    private static Mat PadGray(Mat gray, bool white = false)
    {
        using (gray)
        {
            var padded = new Mat();
            if (white)
                Cv2.CopyMakeBorder(gray, padded, Pad, Pad, Pad, Pad, BorderTypes.Constant, Scalar.All(255));
            else
                Cv2.CopyMakeBorder(gray, padded, Pad, Pad, Pad, Pad, BorderTypes.Replicate);
            return padded;
        }
    }

    private static int SlotOf(double cropX)
    {
        int best = -1;
        double distance = 0.08;
        for (int i = 0; i < 6; i++)
        {
            double d = Math.Abs(CharacterPuzzleReader.SlotCenter(i) - cropX);
            if (d <= distance)
            {
                distance = d;
                best = i;
            }
        }
        return best;
    }

    private static float[][] NewScores(int classes) => Enumerable.Range(0, 6).Select(_ => new float[classes]).ToArray();

    private static void Add(float[][] target, float[][] source)
    {
        for (int s = 0; s < 6; s++)
            for (int c = 0; c < target[s].Length; c++)
                target[s][c] += source[s][c];
    }

    private static void Accumulate(float[][] scores, float[][] vote, float[][] sum, float[][] log, int[] syllables)
    {
        for (int s = 0; s < 6; s++)
        {
            int best = -1;
            float bestP = 0.05f;
            foreach (int c in syllables)
            {
                float p = scores[s][c];
                sum[s][c] += p;
                log[s][c] += MathF.Log(Math.Max(p, 1e-4f));
                if (p > bestP)
                {
                    bestP = p;
                    best = c;
                }
            }
            if (best >= 0)
                vote[s][best] += 1;
        }
    }

    private static string Decide(float[][] scores, PaddleGlyphReader paddle, out string margin)
    {
        var chars = new char[6];
        var notes = new string[6];
        int[] syllables = paddle.SyllableClasses;
        for (int s = 0; s < 6; s++)
        {
            int best = -1, second = -1;
            foreach (int c in syllables)
            {
                if (best < 0 || scores[s][c] > scores[s][best])
                {
                    second = best;
                    best = c;
                }
                else if (second < 0 || scores[s][c] > scores[s][second])
                {
                    second = c;
                }
            }
            bool any = best >= 0 && scores[s][best] != 0;
            chars[s] = any ? paddle.Label(best)[0] : '?';
            float top = any ? scores[s][best] : 0;
            float next = second >= 0 ? scores[s][second] : 0;
            notes[s] = any ? $"{chars[s]}>{(second >= 0 ? paddle.Label(second) : "-")} {(top <= 0 ? 0 : next / top):0.00}" : "-";
        }
        margin = string.Join(" | ", notes);
        return new string(chars);
    }

    private static void Score(Dictionary<string, (int Chars, int Exact)> tally, string key, string read, string truth)
    {
        int hits = 0;
        for (int i = 0; i < 6; i++)
        {
            if (i < read.Length && read[i] == truth[i])
                hits++;
        }
        tally.TryGetValue(key, out var old);
        tally[key] = (old.Chars + hits, old.Exact + (hits == 6 ? 1 : 0));
    }

    private static List<Mat> LastAttemptCrops(string id, string clipPath, double[] times, Rect area)
    {
        using var stream = File.OpenRead(clipPath);
        using var capture = new VideoCapture(stream, VideoCaptureAPIs.FFMPEG, []);
        using var frame = new Mat();
        using var reader = new CharacterPuzzleReader(id);
        var crops = new List<Mat>();
        int attempt = 0;
        int index = 0;
        double baseTime = times.Length > 0 ? times[0] : 0;
        double fps = capture.Fps > 1 ? capture.Fps : 30.0;
        while (capture.Read(frame) && !frame.Empty())
        {
            double seconds = index < times.Length ? times[index] - baseTime : (index / fps);
            reader.ObserveOpenOnly(frame, TimeSpan.FromSeconds(seconds));
            if (reader.IsOpen && frame.Width == 1920 && frame.Height == 1080)
            {
                if (reader.OpenAttempt != attempt)
                {
                    attempt = reader.OpenAttempt;
                    foreach (Mat old in crops)
                        old.Dispose();
                    crops.Clear();
                }
                crops.Add(new Mat(frame, area).Clone());
            }
            index++;
        }
        return crops;
    }

    private static void Dump(string dumpDir, string id, List<Mat> crops, Variant[] variants)
    {
        Directory.CreateDirectory(dumpDir);
        int[] picks = [0, crops.Count / 3, crops.Count * 2 / 3];
        foreach (int i in picks.Distinct())
        {
            Cv2.ImWrite(Path.Combine(dumpDir, $"{id}-{i:000}-원본.png"), crops[i]);
            foreach (Variant v in variants)
            {
                using Mat image = v.Make(crops[i]);
                Cv2.ImWrite(Path.Combine(dumpDir, $"{id}-{i:000}-{v.Name}.png"), image);
            }
        }
    }

    private static bool TryTruth(string eventPath, out string truth, out double[] times)
    {
        truth = "";
        times = [];
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(eventPath));
        JsonElement rootEl = doc.RootElement;
        if (rootEl.TryGetProperty("프레임시각", out JsonElement timeEl) && timeEl.ValueKind == JsonValueKind.Array)
            times = timeEl.EnumerateArray().Select(e => e.GetDouble()).ToArray();
        // 보기 모드 기록(keys.json 있음)은 프로그램이 넣지 않았는데도 판이 닫히면 '성공'으로 적혀 그 '입력'은 판별기 판독일 뿐이다(12/10).
        // 사람이 친 답(정답.txt, 없으면 keys.json)만 정답으로 쓴다.
        string dir = Path.GetDirectoryName(eventPath)!;
        if (PuzzleLabel.HasKeys(dir))
            return PuzzleLabel.TryStored(dir, out truth) || PuzzleLabel.TryKeys(dir, out truth, out _);
        if (rootEl.TryGetProperty("회차", out JsonElement rounds) && rounds.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement round in rounds.EnumerateArray())
            {
                if (round.TryGetProperty("결과", out JsonElement r) && r.GetString() == "성공"
                    && round.TryGetProperty("입력", out JsonElement input) && input.GetString() is { Length: 6 } answer)
                {
                    truth = answer.Normalize(System.Text.NormalizationForm.FormC);
                    return true;
                }
            }
        }
        // 사람이 직접 푼 판: --puzzle-label 이 입력창에서 읽어 둔 정답
        return PuzzleLabel.TryStored(dir, out truth);
    }
}
