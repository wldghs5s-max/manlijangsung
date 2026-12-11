using System.Text;
using System.Text.Json;
using OpenCvSharp;

// 사람이 직접 푼 허풍선 기록에 정답을 붙인다(--puzzle-label 기록폴더). 게임에는 아무 입력도 보내지 않는다.
// 보기 모드(--live --dry-run)로 모은 판은 프로그램이 입력하지 않아 event.json에 통과한 답이 없다.
// 대신 녹화에 사람이 입력창에 친 글자가 보이므로, 마지막 회차의 입력창을 PaddleOCR로 읽고
// 마지막 글자는 아직 조합 중(ㅊ, 벼 등)일 수 있어 판별기 판독과 맞춰 본다. 확실한 판만 그 폴더에 정답.txt를 쓴다.
static class PuzzleLabel
{
    public const string FileName = "정답.txt";
    // 입력창에서 친 글자가 놓이는 자리(1920x1080). 오른쪽은 마우스 포인터가 자주 겹쳐 짧게 잡는다.
    // 위아래를 글자 높이에 맞게 좁혀야 OCR 입력(높이 48)에서 글자가 커져 받침 ㅂ/ㅁ을 덜 헷갈린다.
    private static readonly Rect InputBox = new(742, 909, 262, 32);
    private const string Choseong = "ㄱㄲㄴㄷㄸㄹㅁㅂㅃㅅㅆㅇㅈㅉㅊㅋㅌㅍㅎ";

    // 정답.txt가 있으면 첫 줄(한글 여섯 자)을 정답으로 쓴다.
    public static bool TryStored(string dir, out string truth)
    {
        truth = "";
        string path = Path.Combine(dir, FileName);
        if (!File.Exists(path))
            return false;
        string line = File.ReadLines(path, Encoding.UTF8).FirstOrDefault()?.Trim().Normalize(NormalizationForm.FormC) ?? "";
        if (line.Length != 6 || !line.All(IsSyllable))
            return false;
        truth = line;
        return true;
    }

    public static int Run(string root, bool overwrite)
    {
        if (!Directory.Exists(root))
        {
            Console.Error.WriteLine($"폴더가 없습니다: {root}");
            return 2;
        }
        using var paddle = PaddleGlyphReader.Open();
        var dirs = Directory.EnumerateFiles(root, "event.json", SearchOption.AllDirectories)
            .Select(p => Path.GetDirectoryName(p)!)
            .Where(d => File.Exists(Path.Combine(d, "clip.avi")))
            .OrderBy(d => Path.GetFileName(d), StringComparer.Ordinal)
            .ToList();
        var table = new List<string> { "판\t정답\t근거\t회차\t입력창\t판별기" };
        int labeled = 0, review = 0, skipped = 0;
        foreach (string dir in dirs)
        {
            string id = Path.GetFileName(dir);
            // 보기 모드 기록은 '성공'이 적혀 있어도 프로그램이 넣은 답이 아니다(판별기 판독). 사람이 친 키로 붙인다.
            if (!HasKeys(dir) && HasPassedRound(Path.Combine(dir, "event.json")))
            {
                skipped++;
                continue; // 프로그램이 넣어 통과한 답이 이미 정답이다.
            }
            if (!overwrite && TryStored(dir, out string old))
            {
                table.Add($"{id}\t{old}\t기존\t\t\t");
                labeled++;
                continue;
            }

            if (TryKeys(dir, out string keyed, out string keyReason))
            {
                table.Add($"{id}\t{keyed}\t{keyReason}\t\t\t");
                Console.WriteLine($"{id} | 정답 {keyed} ({keyReason})");
                File.WriteAllText(Path.Combine(dir, FileName), keyed + "\n" + keyReason + "\n", new UTF8Encoding(false));
                labeled++;
                continue;
            }

            (string typed, string? model, int attempts) = Read(id, dir, paddle);
            string? truth = Decide(typed, model, attempts, out string reason);
            table.Add($"{id}\t{truth ?? ""}\t{reason}\t{attempts}\t{typed}\t{model ?? ""}");
            Console.WriteLine($"{id} | 입력창 {Show(typed)} | 판별기 {Show(model)} | 회차 {attempts} | {(truth is null ? "확인필요" : "정답 " + truth)} ({reason})");
            if (truth is null)
            {
                review++;
                continue;
            }
            File.WriteAllText(Path.Combine(dir, FileName), truth + "\n" + reason + "\n", new UTF8Encoding(false));
            labeled++;
        }
        File.WriteAllLines(Path.Combine(root, "정답목록.tsv"), table, new UTF8Encoding(false));
        Console.WriteLine($"정답 붙임 {labeled}판 | 확인필요 {review}판 | 프로그램 통과 기록 {skipped}판 | 목록 {Path.Combine(root, "정답목록.tsv")}");
        return 0;
    }

    private static string Show(string? s) => string.IsNullOrEmpty(s) ? "-" : s;

    // 보기 모드가 남긴 keys.json: Enter로 낸 답 가운데 한글 여섯 자인 마지막 것. 세 번 다 냈으면 마지막도 틀렸을 수 있어 뺀다.
    public static bool HasKeys(string dir) => File.Exists(Path.Combine(dir, "keys.json"));

    public static bool TryKeys(string dir, out string truth, out string reason)
    {
        truth = "";
        reason = "";
        string path = Path.Combine(dir, "keys.json");
        if (!File.Exists(path))
            return false;
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
        if (!doc.RootElement.TryGetProperty("제출", out JsonElement list) || list.ValueKind != JsonValueKind.Array)
            return false;
        var answers = list.EnumerateArray().Select(e => (e.GetString() ?? "").Trim().Normalize(NormalizationForm.FormC))
            .Where(s => s.Length == 6 && s.All(IsSyllable)).ToList();
        if (answers.Count == 0 || answers.Count >= 3)
            return false;
        truth = answers[^1];
        reason = answers.Count == 1 ? "키입력" : "키입력(두번째 답)";
        return true;
    }

    private static bool HasPassedRound(string eventPath)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(eventPath));
        if (!doc.RootElement.TryGetProperty("회차", out JsonElement rounds) || rounds.ValueKind != JsonValueKind.Array)
            return false;
        return rounds.EnumerateArray().Any(r => r.TryGetProperty("결과", out JsonElement x) && x.GetString() == "성공");
    }

    // 마지막 회차의 입력창 글자(마지막 프레임부터 거꾸로 가장 긴 것)와 판별기 판독, 회차 수.
    private static (string Typed, string? Model, int Attempts) Read(string id, string dir, PaddleGlyphReader paddle)
    {
        double[] times = ReadTimes(Path.Combine(dir, "event.json"));
        using var stream = File.OpenRead(Path.Combine(dir, "clip.avi"));
        using var capture = new VideoCapture(stream, VideoCaptureAPIs.FFMPEG, []);
        using var frame = new Mat();
        using var reader = new CharacterPuzzleReader(id);
        int index = 0;
        bool seenOpen = false;
        double baseTime = times.Length > 0 ? times[0] : 0;
        // 문제 창 열림 판정은 입력을 시작하면 일찍 끝나기도 해서, 처음 열린 뒤의 모든 프레임에서 입력창을 읽는다.
        // 회차는 입력창이 비워지는 때(틀려서 새 글자가 나옴)로 나눈다.
        var segment = new List<(string Text, Mat Box, Mat Glyphs)>();
        var segments = new List<List<(string Text, Mat Box, Mat Glyphs)>>();
        int best = 0;
        while (capture.Read(frame) && !frame.Empty())
        {
            double seconds = index < times.Length ? times[index] - baseTime : index / 8.0;
            reader.Observe(frame, TimeSpan.FromSeconds(seconds));
            seenOpen |= reader.IsOpen;
            if (seenOpen && frame.Width == 1920 && frame.Height == 1080)
            {
                var gray = new Mat();
                Cv2.CvtColor(new Mat(frame, InputBox), gray, ColorConversionCodes.BGR2GRAY);
                string text = new(paddle.Recognize(gray).Select(g => g.Glyph).Where(c => IsSyllable(c) || Choseong.Contains(c)).ToArray());
                int n = SyllableCount(text);
                if (n + 2 <= best)
                {
                    segments.Add(segment); // 입력창이 비워졌다: 답을 넣었거나 창이 닫혔다
                    segment = [];
                    best = 0;
                }
                best = Math.Max(best, n);
                segment.Add((text, gray, new Mat(frame, CharacterPuzzleReader.GlyphRect).Clone()));
            }
            index++;
        }
        reader.Complete();
        string? model = reader.Readings.Count > 0 ? reader.Readings[^1].Candidate : null;
        segments.Add(segment);
        // 마지막으로 친 답(다섯 자 이상 친 마지막 구간). 닫힌 뒤 빈 입력창 구간은 건너뛴다.
        var typedSegments = segments.Where(s => s.Count > 0 && s.Max(f => SyllableCount(f.Text)) >= 5).ToList();
        List<(string Text, Mat Box, Mat Glyphs)> last = typedSegments.Count > 0
            ? typedSegments[^1]
            : segments.OrderByDescending(s => s.Count == 0 ? 0 : s.Max(f => SyllableCount(f.Text))).First();
        string voted = Vote(last.Select(f => f.Text).ToList());
        SaveReview(dir, last);
        foreach (var f in segments.SelectMany(s => s))
        {
            f.Box.Dispose();
            f.Glyphs.Dispose();
        }
        return (voted, model is { Length: 6 } ? model : null, Math.Max(1, typedSegments.Count));
    }

    // 칸마다 그 칸을 다 치고 다음 글자로 넘어간 프레임(음절이 칸+2개 이상)들의 판독을 다수결한다.
    // 여섯째 칸은 넘어갈 다음 글자가 없어, 여섯 음절이 보인 프레임들의 다수결(조합 중일 수 있음)에 끝 자모를 붙인다.
    private static string Vote(List<string> texts)
    {
        var sb = new StringBuilder();
        for (int slot = 0; slot < 6; slot++)
        {
            int need = slot < 5 ? slot + 2 : 6;
            var picks = texts.Select(t => new string(t.Where(IsSyllable).ToArray()))
                .Where(s => s.Length >= need)
                .Select(s => s[slot])
                .GroupBy(c => c)
                .OrderByDescending(g => g.Count())
                .ToList();
            if (picks.Count == 0)
                break;
            sb.Append(picks[0].Key);
        }
        if (sb.Length == 5)
        {
            // 여섯째 글자 첫 자모만 친 프레임(예: 변ㅊ)
            char? jamo = texts.Select(t => t.Length > 0 && Choseong.Contains(t[^1]) && SyllableCount(t) == 5 ? t[^1] : (char?)null)
                .LastOrDefault(c => c is not null);
            if (jamo is char j)
                sb.Append(j);
        }
        return sb.ToString();
    }

    // 사람이 확인할 그림: 입력 글자가 가장 많이 보인 프레임의 입력창(3배)과 허풍선 글자 영역.
    private static void SaveReview(string dir, List<(string Text, Mat Box, Mat Glyphs)> segment)
    {
        if (segment.Count == 0)
            return;
        var top = segment.OrderByDescending(f => SyllableCount(f.Text)).ThenByDescending(f => f.Text.Length).First();
        using var box = new Mat();
        Cv2.Resize(top.Box, box, new Size(top.Box.Width * 3 / 2, top.Box.Height * 3 / 2), 0, 0, InterpolationFlags.Cubic);
        using var boxColor = new Mat();
        Cv2.CvtColor(box, boxColor, ColorConversionCodes.GRAY2BGR);
        var glyph = segment[segment.Count / 3].Glyphs;
        int width = Math.Max(boxColor.Width, glyph.Width);
        using var canvas = new Mat(new Size(width, boxColor.Height + glyph.Height), MatType.CV_8UC3, Scalar.White);
        glyph.CopyTo(new Mat(canvas, new Rect(0, 0, glyph.Width, glyph.Height)));
        boxColor.CopyTo(new Mat(canvas, new Rect(0, glyph.Height, boxColor.Width, boxColor.Height)));
        Cv2.ImWrite(Path.Combine(dir, "정답확인.png"), canvas);
    }

    private static double[] ReadTimes(string eventPath)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(eventPath));
        return doc.RootElement.TryGetProperty("프레임시각", out JsonElement t) && t.ValueKind == JsonValueKind.Array
            ? t.EnumerateArray().Select(e => e.GetDouble()).ToArray()
            : [];
    }

    // 입력창(작은 글씨 OCR, 다수결)과 판별기(큰 글자)가 서로 독립이라, 둘이 맞으면 정답으로 본다.
    // 앞 다섯 자는 같아야 하고, 마지막 글자는 입력창이 조합 중(같은 초성·중성에 받침 덜 침, 또는 초성만)이어도 된다.
    // 하나라도 어긋나면 붙이지 않고 정답확인.png 로 사람이 본다(어긋난 판을 빼면 채점이 판별기에 유리하게 치우친다).
    private static string? Decide(string typed, string? model, int attempts, out string reason)
    {
        if (attempts >= 3)
        {
            reason = "세번째회차(실패로 닫혔을 수 있음)";
            return null;
        }
        if (model is null)
        {
            reason = "판별기판독없음";
            return null;
        }
        if (typed.Length < 6)
        {
            reason = "입력창글자부족";
            return null;
        }
        var diffs = Enumerable.Range(0, 5).Where(i => typed[i] != model[i]).Select(i => $"{i + 1}칸 {typed[i]}/{model[i]}").ToList();
        char end = typed[5];
        // 초성만 친 상태 뒤의 깜빡이는 커서(|)를 OCR이 ㅣ로 붙여 읽기도 한다(변ㅊ| → 변치).
        // 모음까지 친 상태 뒤의 커서도 ㅣ로 붙는다(고| → 괴, 사| → 새, 려| → 례).
        bool cursorJamo = IsSyllable(end) && Jong(end) == 0 && Cho(end) == Cho(model[5])
            && (Jung(end) == 20 || CursorVowel(Jung(end)) == Jung(model[5]));
        bool endOk = end == model[5] || IsPrefixOf(end, model[5]) || cursorJamo
            || (Choseong.Contains(end) && Choseong[Cho(model[5])] == end);
        if (!endOk)
            diffs.Add($"6칸 {end}/{model[5]}");
        if (diffs.Count > 0)
        {
            reason = "불일치 " + string.Join(", ", diffs);
            return null;
        }
        reason = "입력창=판별기";
        return model;
    }

    // 중성 번호: ㅏ0 ㅐ1 ㅑ2 ㅒ3 ㅓ4 ㅔ5 ㅕ6 ㅖ7 ㅗ8 ㅘ9 ㅙ10 ㅚ11 ㅛ12 ㅜ13 ㅝ14 ㅞ15 ㅟ16 ㅠ17 ㅡ18 ㅢ19 ㅣ20
    // 모음 뒤에 커서 ㅣ가 붙어 보인 모음 → 원래 모음(없으면 -1).
    private static int CursorVowel(int jung) => jung switch
    {
        1 => 0, 3 => 2, 5 => 4, 7 => 6, 11 => 8, 16 => 13, 19 => 18, 10 => 9, 15 => 14,
        _ => -1
    };

    private static bool IsSyllable(char c) => c >= '가' && c <= '힣';
    private static int SyllableCount(string s) => s.Count(IsSyllable);
    private static int Cho(char c) => (c - '가') / 588;
    private static int Jung(char c) => (c - '가') % 588 / 28;
    private static int Jong(char c) => (c - '가') % 28;

    // a가 b를 치는 도중 화면에 보일 수 있는 글자인가(초성·중성이 같고 받침이 덜 쳐짐).
    private static bool IsPrefixOf(char a, char b)
    {
        if (!IsSyllable(a) || !IsSyllable(b) || Cho(a) != Cho(b) || Jung(a) != Jung(b))
            return false;
        int ja = Jong(a), jb = Jong(b);
        if (ja == 0)
            return jb != 0;
        // 겹받침: ㄳ(3)←ㄱ(1), ㄵ(5)ㄶ(6)←ㄴ(4), ㄺ~ㅀ(9~15)←ㄹ(8), ㅄ(18)←ㅂ(17)
        return (jb == 3 && ja == 1) || ((jb == 5 || jb == 6) && ja == 4) || (jb >= 9 && jb <= 15 && ja == 8) || (jb == 18 && ja == 17);
    }
}
