using System.Text.Json;
using OpenCvSharp;

// 실전 허풍선 기록(봉황기록/허풍선/<id>/clip.avi + event.json)으로 문자 판독기를 채점한다.
// 정답은 event.json에서 '성공'한 회차의 입력값이다(게임이 통과시킨 답). 게임에는 아무 입력도 보내지 않는다.
// 판정은 실전 규칙과 같게 본다: 확정 답이 15초 안에 나오면 그 답, 아니면 15초 시점의 답.
static class PuzzleBench
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

    public static int Run(string root)
    {
        if (!Directory.Exists(root))
        {
            Console.Error.WriteLine($"폴더가 없습니다: {root}");
            return 2;
        }

        var dirs = Directory.EnumerateFiles(root, "event.json", SearchOption.AllDirectories)
            .Select(Path.GetDirectoryName)
            .Where(dir => dir is not null && File.Exists(Path.Combine(dir, "clip.avi")))
            .Select(dir => dir!)
            .OrderBy(dir => Path.GetFileName(dir), StringComparer.Ordinal)
            .ToList();

        int episodes = 0, exact = 0, liveExact = 0, chars = 0, charHits = 0, liveChars = 0, liveCharHits = 0, committed = 0, wrongCommits = 0;
        foreach (string dir in dirs)
        {
            string id = Path.GetFileName(dir);
            if (!TryTruth(Path.Combine(dir, "event.json"), out string truth, out double[] times))
            {
                Console.WriteLine($"{id} | 정답 없음(통과한 회차가 없음) | 건너뜀");
                continue;
            }

            Result result = Score(id, Path.Combine(dir, "clip.avi"), times);
            int hits = Matches(result.Final, truth);
            int liveHits = Matches(result.Live, truth);
            episodes++;
            chars += 6;
            charHits += hits;
            liveChars += 6;
            liveCharHits += liveHits;
            if (result.Final == truth)
                exact++;
            if (result.Live == truth)
                liveExact++;
            if (result.Commit is not null)
            {
                committed++;
                if (result.Commit != truth)
                    wrongCommits++;
            }

            string commitNote = result.Commit is null ? "확정 없음" : $"확정 {result.Commit} {result.CommitAt.TotalSeconds:0.0}초{(result.Commit == truth ? " O" : " X")}";
            Console.WriteLine($"{id} | 정답 {truth} | 실전입력 {Show(result.Live)} {liveHits}/6 | 끝판독 {Show(result.Final)} {hits}/6 | {commitNote} | 회차 {result.Attempts} | {result.Seconds:0.0}초");
        }

        if (episodes == 0)
        {
            Console.WriteLine("채점할 기록이 없습니다.");
            return 3;
        }

        Console.WriteLine();
        Console.WriteLine($"채점 {episodes}판 | 실전입력 정답 {liveExact}/{episodes}판, 글자 {liveCharHits}/{liveChars} | 끝판독 정답 {exact}/{episodes}판, 글자 {charHits}/{chars} | 확정 {committed}판 중 오답 {wrongCommits}판");
        return 0;
    }

    private static string Show(string? text) => string.IsNullOrEmpty(text) ? "(없음)" : text;

    private static int Matches(string? read, string truth)
    {
        if (read is null)
            return 0;
        int n = 0;
        for (int i = 0; i < Math.Min(read.Length, truth.Length); i++)
        {
            if (read[i] == truth[i])
                n++;
        }
        return n;
    }

    private static bool TryTruth(string eventPath, out string truth, out double[] times)
    {
        truth = "";
        times = [];
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(eventPath));
        JsonElement rootEl = doc.RootElement;
        if (rootEl.TryGetProperty("프레임시각", out JsonElement timeEl) && timeEl.ValueKind == JsonValueKind.Array)
            times = timeEl.EnumerateArray().Select(e => e.GetDouble()).ToArray();
        // 보기 모드 기록의 '성공' 입력은 판별기 판독이다. 사람이 친 답으로 채점한다(PuzzleLab.TryTruth와 같음).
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
        return PuzzleLabel.TryStored(Path.GetDirectoryName(eventPath)!, out truth);
    }

    private sealed record Result(string? Live, string? Final, string? Commit, TimeSpan CommitAt, int Attempts, double Seconds);

    private static Result Score(string id, string clipPath, double[] times)
    {
        using var stream = File.OpenRead(clipPath);
        using var capture = new VideoCapture(stream, VideoCaptureAPIs.FFMPEG, []);
        using var frame = new Mat();
        using var reader = new CharacterPuzzleReader(id);

        // 마지막 회차(통과한 회차)만 본다. 앞 회차는 실패해 글자가 바뀌었다.
        int lastAttempt = 0;
        string? commit = null, at15 = null;
        TimeSpan commitAt = TimeSpan.Zero;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        int index = 0;
        double baseTime = times.Length > 0 ? times[0] : 0;
        while (capture.Read(frame) && !frame.Empty())
        {
            double seconds = index < times.Length
                ? times[index] - baseTime
                : (times.Length > 0 ? times[^1] - baseTime : 0) + ((index - times.Length + 1) / 30.0);
            var time = TimeSpan.FromSeconds(seconds);
            reader.Observe(frame, time);
            if (reader.IsOpen)
            {
                int attempt = reader.OpenAttempt;
                if (attempt != lastAttempt)
                {
                    lastAttempt = attempt;
                    commit = null;
                    at15 = null;
                }

                TimeSpan elapsed = time - reader.OpenedAt;
                if (commit is null && reader.TryCommittedAnswer(time, out string c, out _))
                {
                    commit = c;
                    commitAt = elapsed;
                }
                if (at15 is null && elapsed >= Deadline)
                {
                    if (reader.TryCurrentAnswer(time, out string cur, out _))
                        at15 = cur;
                    else if (reader.TryBestGuess(out string best, out _))
                        at15 = best;
                    else
                        at15 = reader.FallbackAnswer(out _);
                }
            }
            index++;
        }
        reader.Complete();

        string? final = reader.Readings.Count > 0 ? reader.Readings[^1].Candidate : null;
        string? live = commit is not null && commitAt <= Deadline ? commit : at15 ?? commit ?? final;
        return new Result(live, final, commit, commitAt, reader.Readings.Count, watch.Elapsed.TotalSeconds);
    }
}
