using System.Diagnostics;
using System.Globalization;
using System.Text;
#if WINDOWS10_0_19041_0_OR_GREATER
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
#endif
using Microsoft.ML.OnnxRuntime;
using OpenCvSharp;

sealed class CharacterPuzzleReader : IDisposable
{
    private const double PanelThreshold = 0.70;
    private const int CompositeStart = 10;
    private const int CompositeEvery = 4;
    // 쌓인 점수(10점 만점)가 자리마다 6점 이상이고 2등보다 3점 이상 앞서야 확정한다. 확정 전에는 회차 마감(15초 등)에 그때 답을 넣는다.
    private const double CompositeStrongScore = 6;
    private const double CompositeStrongGap = 3;
    private static readonly TimeSpan InkGap = TimeSpan.FromMilliseconds(100);
    private const double FailSuffixThreshold = 0.85; // 12px 밀린 위치에서는 0.88로 나온다(12/8 22:40 판).
    private const double FailDigitThreshold = 0.75;
    private const int FailDigitConfirmations = 3;
    private const double SquareCornerRatio = 1.15;
    private const double RoundCornerRatio = 0.45;
    private const int JongseongIeung = 21;
    private const int JongseongMieum = 16;
    private static readonly TimeSpan SampleGap = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan CloseGap = TimeSpan.FromMilliseconds(1200);
    private static readonly Rect PromptArea = new(499, 842, 450, 46);
    private static readonly Rect GlyphArea = new(352, 870, 382, 92);
    // "실패 횟수 N/3 남은시간 M초" 줄은 오른쪽 정렬이다. 남은시간이 10초에서 9초로 한 자리가 되면
    // 줄 전체가 오른쪽으로 약 12px 밀린다(12/8 22:40 판). 그래서 /3 자리를 오른쪽으로 13px 더 찾고,
    // 숫자는 찾은 /3 위치를 기준으로 자르고 비교한다.
    private static readonly Rect FailWatchArea = new(900, 870, 83, 40);
    private static readonly Rect FailSuffixWindow = new(21, 5, 45, 30);
    private const int FailDigitOffsetX = -16;
    private const int FailDigitWidth = 18;
    private const int FailDigitHeight = 24;
    private const int FailDigitSlack = 3;
    private static readonly double[] SlotX = [0.078, 0.205, 0.328, 0.455, 0.582, 0.735];

    private readonly Mat prompt;
    private readonly Mat failSuffix;
    private readonly Mat gray = new();
    private readonly Mat score = new();
    private readonly string glyphPath;
    private readonly string compositePath;
    private readonly GlyphComposite ink = new(GlyphArea.Width, GlyphArea.Height);
    private readonly ConsonantShape shape = new();
    private Mat? failDigit;
    private Mat? lastGlyph;
    private Mat? previousGlyphGray;
    private int settledRun;
    private IGlyphSession? session;
    private string? ocrError;
    private int readFailures;
    private int failMismatches;
    private int attempt;
    private SlotAccumulator[] slots = NewSlots();
    private bool open;
    private TimeSpan detectedAt;
    private TimeSpan readFrom;
    private TimeSpan readTo;
    private TimeSpan lastSeen;
    private TimeSpan lastSample = TimeSpan.MinValue;
    private int samples;
    private TimeSpan lastInk = TimeSpan.MinValue;
    private string? compositeAnswer;
    private string? compositeCommit;
    private string compositeNote = "";
    private int compositeReads;
    private Dictionary<char, double>[] compositeTally = NewTally();
    private Dictionary<char, int>[] roundTally = NewRoundTally();
    // 전용 판별기(GlyphClassifier). 있으면 Windows에서는 문자 인식 대신 이것으로 읽는다.
    private readonly GlyphClassifier? classifier;
    private double[][]? classifierSum;
    private int classifierFrames;
    private static readonly double[] SlotCenterPixels = SlotX.Select(x => x * GlyphArea.Width).ToArray();
    // 확정 조건: 프레임 ClassifierMinFrames장 이상, 칸마다 2등/1등 합계 비율 ClassifierMaxRatio 이하,
    // 1등 평균 확률 ClassifierMinMean 이상, 같은 답이 두 번 연속. (Mac 기록 20판으로 정함)
    private const int ClassifierMinFrames = 5;
    private const double ClassifierMaxRatio = 0.30;
    private const double ClassifierMinMean = 0.30;

    public CharacterPuzzleReader(string fileName)
    {
        FileName = fileName;
        string template = Path.Combine(BundledFiles.TemplateDirectory, "character-prompt.png");
        prompt = Cv2.ImDecode(File.ReadAllBytes(template), ImreadModes.Grayscale);
        if (prompt.Empty() || prompt.Width != PromptArea.Width || prompt.Height != PromptArea.Height)
        {
            prompt.Dispose();
            throw new InvalidDataException("character-prompt.png 크기가 문자 문제 안내문 영역과 다릅니다.");
        }

        string suffixPath = Path.Combine(BundledFiles.TemplateDirectory, "fail-count-suffix.png");
        failSuffix = Cv2.ImDecode(File.ReadAllBytes(suffixPath), ImreadModes.Grayscale);
        if (failSuffix.Empty() || failSuffix.Width != 26 || failSuffix.Height != 24)
        {
            prompt.Dispose();
            failSuffix.Dispose();
            throw new InvalidDataException("fail-count-suffix.png 크기가 실패 횟수 /3 영역과 다릅니다.");
        }

        string engine = Environment.GetEnvironmentVariable("BONGHWANG_OCR") ?? "";
        if (OperatingSystem.IsWindows() && engine is not ("windows" or "paddle-line" or "paddle-cell"))
            classifier = GlyphClassifier.Shared;

        glyphPath = Path.Combine(Path.GetTempPath(), "BonghwangWall", "glyph.png");
        compositePath = Path.Combine(Path.GetTempPath(), "BonghwangWall", "composite.png");
        Directory.CreateDirectory(Path.GetDirectoryName(glyphPath)!);
    }

    public string FileName { get; }
    public List<CharacterReading> Readings { get; } = [];
    public bool IsOpen => open;
    public int OpenAttempt => open ? attempt : 0;
    public string? OpenError => open ? ocrError : null;
    public TimeSpan OpenedAt => detectedAt;

    // 합성 판독 답이 여섯 글자로 다 찼으면 그 답, 아니면 기존 한 장씩 판독의 확신 조건을 쓴다.
    // 마감까지 여섯 글자가 안 찼을 때 그래도 넣을 답. 빈 자리는 '가'로 채운다(멈추지 않고 실패값이라도 받는다).
    public string FallbackAnswer(out string detail)
    {
        CharacterReading reading = BuildReading();
        var chars = reading.Candidate.PadRight(6, '가').Take(6).Select(ch => IsSyllable(ch) ? ch : '가').ToArray();
        detail = "판독이 모자라 빈 자리를 '가'로 채움 | " + reading.Detail;
        return new string(chars);
    }

    // OK 뒤 입력칸이 비었거나 RETRY를 눌렀는데 실패 횟수 변화를 못 본 경우, 새 글자로 다시 읽기 시작한다.
    public void ForceRestart(TimeSpan time)
    {
        if (!open)
            return;
        Close();
        Begin(time);
    }

    // 허풍선 판이 이 화면에 열려 있는지(안내문 모양으로 본다). 1920x1080 화면만 받는다.
    public bool PanelVisible(Mat frame) =>
        frame.Width == 1920 && frame.Height == 1080 && PanelScore(frame) >= PanelThreshold;

    public bool TryCurrentAnswer(TimeSpan now, out string candidate, out string detail)
    {
        candidate = "";
        detail = "";
        if (!open || ocrError is not null)
            return false;

        if (compositeAnswer is not null && compositeAnswer.All(IsSyllable))
        {
            candidate = compositeAnswer;
            detail = BuildReading().Detail;
            return true;
        }

        if (samples < 4 || slots.Any(slot => !slot.IsConfident()))
            return false;
        if (slots.Any(slot => slot.NeedsJongSample()) && samples < 8)
            return false;

        CharacterReading reading = BuildReading();
        detail = reading.Detail;
        string old = OldAnswer();
        if (old.Length != 6 || old.Contains('?'))
            return false;

        candidate = old;
        return true;
    }

    // 자동 입력은 합성 판독이 자리마다 6표 중 4표 이상으로 같은 답을 두 번 연속 낼 때만 한다.
    public bool TryCommittedAnswer(TimeSpan now, out string candidate, out string detail)
    {
        candidate = "";
        detail = "";
        if (!open || ocrError is not null || compositeCommit is null)
            return false;

        candidate = compositeCommit;
        detail = BuildReading().Detail;
        return true;
    }

    public bool TryBestGuess(out string candidate, out string detail)
    {
        candidate = "";
        detail = "";
        if (!open || ocrError is not null || samples < 1)
            return false;

        CharacterReading reading = BuildReading();
        detail = reading.Detail;
        if (reading.Candidate.Length != 6 || reading.Candidate.Any(ch => !IsSyllable(ch)))
            return false;

        candidate = reading.Candidate;
        return true;
    }

    public void Observe(Mat frame, TimeSpan time)
    {
        if (frame.Width != 1920 || frame.Height != 1080)
            return;
        CollectBackgroundRead();

        bool visible = PanelScore(frame) >= PanelThreshold;
        if (visible)
        {
            if (!open)
                Begin(time);

            DigitWatch state = WatchDigit(frame);
            if (state == DigitWatch.Restart)
            {
                if (samples > 0)
                    Close();
                Begin(time);
                state = WatchDigit(frame);
            }

            lastSeen = time;
            if (state == DigitWatch.Stable && time - lastSample >= SampleGap)
            {
                lastSample = time;
                if (classifier is not null)
                    ClassifyFrame(frame);
                else
                    ReadGlyphs(frame);
                readTo = time;
                samples++;
            }
            if (classifier is null && state == DigitWatch.Stable && time - lastInk >= InkGap)
            {
                lastInk = time;
                AddInk(frame);
            }
            return;
        }

        if (open && time - lastSeen >= CloseGap)
            Close();
    }

    // 실험실용: 판 열림과 회차(실패 횟수 변화)만 따라가고 글자는 읽지 않는다.
    internal void ObserveOpenOnly(Mat frame, TimeSpan time)
    {
        if (frame.Width != 1920 || frame.Height != 1080)
            return;
        if (PanelScore(frame) >= PanelThreshold)
        {
            if (!open)
                Begin(time);
            if (WatchDigit(frame) == DigitWatch.Restart)
            {
                Close();
                Begin(time);
                WatchDigit(frame);
            }
            lastSeen = time;
            return;
        }
        if (open && time - lastSeen >= CloseGap)
            Close();
    }

    public void Complete()
    {
        if (open)
            Close();
    }

    public void Dispose()
    {
        try
        {
            pendingRead?.Wait(TimeSpan.FromSeconds(5));
        }
        catch
        {
        }
        backgroundSession?.Dispose();
        session?.Dispose();
        lastGlyph?.Dispose();
        previousGlyphGray?.Dispose();
        prompt.Dispose();
        failSuffix.Dispose();
        failDigit?.Dispose();
        gray.Dispose();
        score.Dispose();
    }

    private void Begin(TimeSpan time)
    {
        attempt++;
        open = true;
        detectedAt = time;
        readFrom = time;
        readTo = time;
        lastSample = time - SampleGap;
        samples = 0;
        lastInk = time - InkGap;
        ink.Clear();
        shape.Clear();
        backgroundInkAt = 0;
        compositeAnswer = null;
        compositeCommit = null;
        compositeNote = "";
        compositeReads = 0;
        compositeTally = NewTally();
        roundTally = NewRoundTally();
        classifierSum = null;
        classifierFrames = 0;
        slots = NewSlots();
        settledRun = 0;
        lastGlyph?.Dispose();
        lastGlyph = null;
        previousGlyphGray?.Dispose();
        previousGlyphGray = null;
        ocrError = null;
        readFailures = 0;
        ClearDigit();
        if (attempt > 1)
        {
            Console.WriteLine(
                $"영상 {FileName} | 문자 허풍선 {attempt}회차 시작 {Format(time)} | 새 미니게임 | 이전 글자는 사용하지 않음");
        }
    }

    private void Close()
    {
        open = false;
        ClearDigit();
        CharacterReading reading = BuildReading();
        Readings.Add(reading);
        Console.WriteLine(
            $"영상 {FileName} | 문자 허풍선 {reading.Attempt}회차 감지 {Format(reading.DetectedAt)} | 판독 구간 {Format(reading.ReadFrom)}–{Format(reading.ReadTo)}");
        Console.WriteLine($"문자 후보 {reading.Candidate} | {reading.Detail}");
    }

    private DigitWatch WatchDigit(Mat frame)
    {
        using var region = new Mat(frame, FailWatchArea);
        Cv2.CvtColor(region, gray, ColorConversionCodes.BGR2GRAY);
        if (Match(gray, failSuffix, FailSuffixWindow, out Point suffixAt) < FailSuffixThreshold)
        {
            failMismatches = 0;
            return DigitWatch.Ignore;
        }

        // 숫자는 /3 바로 왼쪽에 있다. 원래 위치는 /3가 (24,8)일 때 (8,8)이었다.
        int digitX = suffixAt.X + FailDigitOffsetX;
        int digitY = suffixAt.Y;
        var digitCrop = new Rect(digitX, digitY, FailDigitWidth, FailDigitHeight);
        var digitWindow = new Rect(digitX - FailDigitSlack, digitY - FailDigitSlack,
            FailDigitWidth + FailDigitSlack * 2, FailDigitHeight + FailDigitSlack * 2);
        if (digitWindow.X < 0 || digitWindow.Y < 0 || digitWindow.Right > gray.Width || digitWindow.Bottom > gray.Height)
        {
            failMismatches = 0;
            return DigitWatch.Ignore;
        }

        if (failDigit is null)
        {
            using var crop = new Mat(gray, digitCrop);
            failDigit = crop.Clone();
            failMismatches = 0;
            return DigitWatch.Stable;
        }

        if (Match(gray, failDigit, digitWindow, out _) >= FailDigitThreshold)
        {
            failMismatches = 0;
            return DigitWatch.Stable;
        }

        failMismatches++;
        return failMismatches >= FailDigitConfirmations ? DigitWatch.Restart : DigitWatch.Ignore;
    }

    private void ClearDigit()
    {
        failDigit?.Dispose();
        failDigit = null;
        failMismatches = 0;
    }

    private double Match(Mat image, Mat template, Rect window, out Point at)
    {
        using var region = new Mat(image, window);
        Cv2.MatchTemplate(region, template, score, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(score, out _, out double max, out _, out Point loc);
        at = new Point(window.X + loc.X, window.Y + loc.Y);
        return max;
    }

    private CharacterReading BuildReading()
    {
        var notes = new List<string>();
        int weakest = int.MaxValue;
        string old = OldAnswer(notes, ref weakest);
        string candidate = old;
        if (compositeAnswer is not null)
        {
            var merged = compositeAnswer.ToCharArray();
            for (int i = 0; i < merged.Length && i < old.Length; i++)
            {
                if (!IsSyllable(merged[i]))
                    merged[i] = old[i];
            }
            candidate = new string(merged);
        }

        string marginText = weakest == int.MaxValue ? "표 없음" : $"가장 작은 표차 {weakest}";
        string composite = compositeAnswer is null ? $"합성 아직 없음(잉크 {ink.Frames}프레임)" : compositeNote;
        string detail = $"{composite} | 한장판독 {old} {marginText} | 표본 {samples}프레임 | " + string.Join(" | ", notes);
        if (ocrError is not null)
            detail += $" | 인식 오류 {ocrError}";
        return new CharacterReading(FileName, attempt, detectedAt, readFrom, readTo, candidate, detail);
    }

    private string OldAnswer()
    {
        int weakest = int.MaxValue;
        return OldAnswer(null, ref weakest);
    }

    private string OldAnswer(List<string>? notes, ref int weakest)
    {
        var chars = new char[slots.Length];
        for (int i = 0; i < slots.Length; i++)
        {
            chars[i] = slots[i].Decide(out string note, out int margin);
            notes?.Add($"자리{i + 1} {note}");
            weakest = Math.Min(weakest, margin);
        }
        return new string(chars);
    }

    // 전용 판별기로 이 프레임의 여섯 칸을 읽어 칸별 확률을 더한다. 빈 칸(0번 클래스)은 답에서 뺀다.
    // 합친 답과 확정 여부는 기존 합성 판독 자리(compositeAnswer/compositeCommit)에 넣어 나머지 흐름을 그대로 쓴다.
    private void ClassifyFrame(Mat frame)
    {
        if (classifier is null || ocrError is not null)
            return;
        float[][] probs;
        try
        {
            using var strip = new Mat(frame, GlyphArea);
            if (CoveredByChat(strip))
                return;
            probs = classifier.Classify(strip, SlotCenterPixels);
        }
        catch (Exception error) when (error is OnnxRuntimeException or InvalidOperationException or ArgumentException)
        {
            readFailures++;
            if (readFailures >= 5)
                ocrError = error.Message;
            return;
        }

        int classes = classifier.Classes.Length;
        classifierSum ??= Enumerable.Range(0, 6).Select(_ => new double[classes]).ToArray();
        for (int slot = 0; slot < 6; slot++)
        {
            for (int c = 1; c < classes; c++)
                classifierSum[slot][c] += probs[slot][c];
        }
        classifierFrames++;

        var answer = new char[6];
        var notes = new string[6];
        bool strong = classifierFrames >= ClassifierMinFrames;
        for (int slot = 0; slot < 6; slot++)
        {
            double[] sum = classifierSum[slot];
            int best = 1, second = 2;
            if (sum[second] > sum[best])
                (best, second) = (second, best);
            for (int c = 3; c < classes; c++)
            {
                if (sum[c] > sum[best])
                {
                    second = best;
                    best = c;
                }
                else if (sum[c] > sum[second])
                {
                    second = c;
                }
            }
            string label = classifier.Classes[best];
            answer[slot] = label.Length == 1 ? label[0] : '?';
            double ratio = sum[best] <= 0 ? 1 : sum[second] / sum[best];
            double mean = sum[best] / classifierFrames;
            if (ratio > ClassifierMaxRatio || mean < ClassifierMinMean)
                strong = false;
            notes[slot] = string.Create(CultureInfo.InvariantCulture, $"{answer[slot]}>{classifier.Classes[second]} {ratio:0.00}/{mean:0.00}");
        }

        string current = new(answer);
        compositeAnswer = current;
        // 일찍 확정하지 않는다: 기록 17판에서 자신 있게 틀린 칸(청→정 2등비 0.02, 원→윈 0.01)이 있어
        // 확신 기준으로는 오답을 막을 수 없었다. 프레임을 가장 많이 모은 15초 시점 답(TryCurrentAnswer)을 쓴다.
        string state = strong ? "강함" : "약함";
        compositeNote = $"판별기 {current} {state} ({classifierFrames}프레임) | 칸별 1등>2등 2등비/평균 {string.Join(" ", notes)}";
    }

    // 파란 채팅창이 글자 영역을 덮은 프레임(기록 2424장 중 113장, 파란 비율 5% 이상이고 나머지는 거의 0)은 읽지 않는다.
    private static bool CoveredByChat(Mat stripBgr)
    {
        using var mask = new Mat();
        Mat[] channels = Cv2.Split(stripBgr);
        using var b = channels[0];
        using var g = channels[1];
        using var r = channels[2];
        using var bMinusR = new Mat();
        Cv2.Subtract(b, r, bMinusR);
        Cv2.InRange(bMinusR, new Scalar(26), new Scalar(255), mask);
        using var bright = new Mat();
        Cv2.InRange(b, new Scalar(111), new Scalar(255), bright);
        Cv2.BitwiseAnd(mask, bright, mask);
        return Cv2.CountNonZero(mask) > stripBgr.Rows * stripBgr.Cols * 0.05;
    }

    private void AddInk(Mat frame)
    {
        using var raw = new Mat(frame, GlyphArea);
        ink.Add(raw);
        shape.Add(raw);
        if (BackgroundComposite)
        {
            // 뒤 판독이 쉬고 있고 지난 판독 뒤 새 잉크가 쌓였으면 바로 다음 판독을 건다.
            if (ink.Frames >= BackgroundCompositeStart && pendingRead is null && ink.Frames - backgroundInkAt >= 2)
            {
                backgroundInkAt = ink.Frames;
                ReadComposite();
            }
            return;
        }
        if (ink.Frames >= CompositeStart && (ink.Frames - CompositeStart) % CompositeEvery == 0)
            ReadComposite();
    }

    // 합성 그림 아홉 장을 따로 판독하고(한 장으로 이어 붙이면 162442에서 틀려서 따로 읽는다),
    // 이 회차 동안 쌓은 표로 자리마다 정한다. 동률이면 한 장씩 판독 글자, 아니면 먼저 나온 글자.
    // 시험용: BONGHWANG_DUMP_DIR에 합성 그림을 남긴다(영상 재생에서만 쓴다).
    private static readonly string? DumpDir = Environment.GetEnvironmentVariable("BONGHWANG_DUMP_DIR") is { Length: > 0 } dump && Directory.Exists(dump) ? dump : null;

    private void ReadComposite()
    {
        if (ocrError is not null)
            return;
        if (BackgroundComposite)
        {
            StartBackgroundRead();
            return;
        }
        var reads = new List<string>();
        List<Mat> variants = ink.Variants();
        try
        {
            foreach (Mat image in variants)
            {
                if (!Cv2.ImEncode(".png", image, out byte[] png) || png.Length < 32)
                    return;
                File.WriteAllBytes(compositePath, png);
                if (DumpDir is not null)
                    File.WriteAllBytes(Path.Combine(DumpDir, $"a{attempt}-i{ink.Frames:000}-v{reads.Count}.png"), png);
                session ??= OpenSession();
                reads.Add(SlotsOf(session.Read(compositePath), image.Width));
            }
        }
        catch (Exception error) when (error is InvalidOperationException or FileNotFoundException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            // 보조 프로그램이 죽었거나 멈췄으면 버리고 다음 판독에서 새로 띄운다(죽은 세션을 계속 쓰면 30시간 내내 판독이 안 된다).
            // 보조 프로그램이 정상으로 "ERR"만 답한 경우(이미지 한 장 실패)는 세션이 멀쩡하므로 그대로 쓴다.
            if (error is not GlyphReadRejected)
                DropSession();
            readFailures++;
            if (readFailures >= 5)
                ocrError = error.Message;
            return;
        }
        finally
        {
            foreach (Mat image in variants)
                image.Dispose();
        }
        ApplyComposite(reads);
    }

    // 실전에서는 합성 그림 판독(열한 장, 맥에서 약 0.8초)을 뒤에서 돌린다(12/9 19:30 판).
    // 앞에서 돌리면 그동안 화면 캡처가 멈춰 1초에 3프레임만 모였고, 15초 판에서 새 글자 읽기에 3초씩 걸려 두 번밖에 못 넣었다.
    // 그림은 이 스레드에서 만들어 PNG로 바꿔 넘기고, 뒤 스레드는 자기 판독 세션으로 읽기만 한다.
    // 결과는 다음 Observe에서 이 스레드가 받아 표에 더한다(표·답은 이 스레드에서만 바꾼다). 회차가 바뀌었으면 버린다.
    // 영상 재생(검증·리허설)은 프레임 시각이 실제 시간이 아니라서 예전처럼 그 자리에서 읽는다.
    public bool BackgroundComposite { get; set; }
    public bool HasComposite => compositeAnswer is not null;
    private Task<(List<string>? Reads, Exception? Error)>? pendingRead;
    private int pendingAttempt;
    private int backgroundInkAt;
    // 뒤 판독은 잉크 10프레임(약 2초)부터 건다. 12/9 녹화 15개 23회차를 실전 속도(0.2초 간격)로 다시 돌려 비교했다:
    // 6프레임부터는 이른 판독이 흐려 표를 흐려서 회차 시작 4초 뒤 답이 16/23, 2.5초 뒤 15/23이었고,
    // 10프레임부터는 18/23, 16/23이었다(20:09 판 2회차 '탄삭현파백도'도 2.5초 안에 맞게 읽음).
    // 시험용으로 BONGHWANG_BG_START로 바꿀 수 있다.
    private static readonly int BackgroundCompositeStart =
        int.TryParse(Environment.GetEnvironmentVariable("BONGHWANG_BG_START"), out int bgStart) && bgStart is >= 3 and <= 20 ? bgStart : CompositeStart;

    // 실행을 시작할 때 뒤 판독 세션을 미리 띄워 둔다(첫 판독은 보조 프로그램 시작·글자 인식 준비로 1초 넘게 더 걸렸다).
    public void WarmUp()
    {
        // Windows 전용 판별기(classifier)를 쓰면 합성 판독을 하지 않으므로 띄우지 않는다.
        if (!BackgroundComposite || classifier is not null || pendingRead is not null || ocrError is not null)
            return;
        string folder = Path.GetDirectoryName(compositePath)!;
        pendingAttempt = -1;
        pendingRead = Task.Run(() =>
        {
            try
            {
                using var blank = new Mat(new Size(200, 60), MatType.CV_8UC1, Scalar.White);
                Cv2.PutText(blank, "A", new Point(80, 45), HersheyFonts.HersheySimplex, 1.2, Scalar.Black, 2);
                string path = Path.Combine(folder, "composite-bg-warm.png");
                Cv2.ImWrite(path, blank);
                backgroundSession ??= OpenSession();
                _ = backgroundSession.Read(path).ToList();
                return ((List<string>?)null, (Exception?)null);
            }
            catch (Exception error)
            {
                try
                {
                    backgroundSession?.Dispose();
                }
                catch
                {
                }
                backgroundSession = null;
                return ((List<string>?)null, error);
            }
        });
    }

    // 마감이 됐는데 이 회차의 뒤 판독이 돌고 있으면 최대 max만큼 기다려 결과를 표에 넣는다. 기다려서 받았으면 true.
    public bool WaitBackground(TimeSpan max, out double waitedSeconds)
    {
        waitedSeconds = 0;
        if (pendingRead is null || pendingAttempt != attempt || !open)
            return false;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            pendingRead.Wait(max);
        }
        catch
        {
        }
        waitedSeconds = watch.Elapsed.TotalSeconds;
        bool done = pendingRead.IsCompleted;
        CollectBackgroundRead();
        return done;
    }
    private IGlyphSession? backgroundSession;

    private void StartBackgroundRead()
    {
        if (pendingRead is not null)
            return;
        var pngs = new List<(byte[] Png, int Width)>();
        List<Mat> variants = ink.Variants();
        try
        {
            foreach (Mat image in variants)
            {
                if (!Cv2.ImEncode(".png", image, out byte[] png) || png.Length < 32)
                    return;
                pngs.Add((png, image.Width));
            }
        }
        finally
        {
            foreach (Mat image in variants)
                image.Dispose();
        }
        pendingAttempt = attempt;
        string folder = Path.GetDirectoryName(compositePath)!;
        pendingRead = Task.Run(() =>
        {
            var reads = new List<string>();
            try
            {
                for (int i = 0; i < pngs.Count; i++)
                {
                    string path = Path.Combine(folder, $"composite-bg-{i}.png");
                    File.WriteAllBytes(path, pngs[i].Png);
                    backgroundSession ??= OpenSession();
                    reads.Add(SlotsOf(backgroundSession.Read(path), pngs[i].Width));
                }
                return ((List<string>?)reads, (Exception?)null);
            }
            catch (Exception error)
            {
                if (error is not GlyphReadRejected)
                {
                    try
                    {
                        backgroundSession?.Dispose();
                    }
                    catch
                    {
                    }
                    backgroundSession = null;
                }
                return (null, error);
            }
        });
    }

    // 뒤에서 끝난 합성 판독을 받아 표에 더한다. 이 회차 것이 아니면 버린다.
    private void CollectBackgroundRead()
    {
        if (pendingRead is null || !pendingRead.IsCompleted)
            return;
        (List<string>? reads, Exception? error) = pendingRead.Result;
        pendingRead = null;
        if (!open || pendingAttempt != attempt)
            return;
        if (error is not null)
        {
            readFailures++;
            if (readFailures >= 5 && error is InvalidOperationException or FileNotFoundException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or TimeoutException)
                ocrError = error.Message;
            return;
        }
        if (reads is not null)
            ApplyComposite(reads);
    }

    // 한 장씩 판독이 그 자리에서 확실하면(3표 이상, 2등보다 2표 이상) 합성 표에 1점 대신 3점을 더한다.
    // 12/10 01:32 판 2회차 첫 자리는 합성 표가 각/격 사이를 오가다 15초 마감에 '각'(오답)이었는데, 한 장씩 판독은 내내 '격 3/3'이었다.
    // 맥 녹화 27회차를 실전 속도로 다시 돌려 비교: 1점 21/27, 3점 22/27(축·격 바로잡음), 영상 그대로 재생은 둘 다 22/27.
    // 5점·9점은 확실한 한 장 판독이 틀린 칸(을흑·잠군·단식)을 따라가 21/27·20/27로 나빠졌다. BONGHWANG_SINGLE_W로 바꿔 볼 수 있다.
    private static readonly double SingleConfidentWeight =
        double.TryParse(Environment.GetEnvironmentVariable("BONGHWANG_SINGLE_W"), NumberStyles.Float, CultureInfo.InvariantCulture, out double singleW) && singleW is >= 0 and <= 20 ? singleW : 3;

    private void ApplyComposite(List<string> reads)
    {
        // 12/6 04:42 계정 잠김 뒤 저장 영상 21판(정답 확인)으로 고른 방식:
        // 마지막 합성 한 번만 쓰면 판독마다 상/장, 슴/습처럼 오락가락해서 그 순간 값으로 틀렸다(04:42 1·3회차).
        // 그래서 이 회차의 합성 판독을 전부 자리별로 쌓는다. 한 번 판독(그림 아홉 장)이 자리마다 아홉 표를 내고,
        // 쌓인 표를 판독 횟수로 나눠 아홉 표 만점으로 맞춘 뒤 한 장씩 판독 글자에 1표(그 자리가 확실하면 3표)를 더한다.
        // 21판 실험: 기존 방식 13/21, 이 방식 17/21. 확정(아래)한 판은 한 번도 틀리지 않았다.
        compositeReads++;
        for (int slot = 0; slot < 6; slot++)
        {
            for (int index = 0; index < reads.Count; index++)
            {
                string read = reads[index];
                if (!IsSyllable(read[slot]))
                    continue;
                // 둥근 그림 두 장은 ㅇ/ㅁ 가리기에만 쓴다(일반 표에 넣으면 22:40 2회차 뒤집히는 글자 '구'가 '수'로 넘어갔다).
                if (index >= GlyphComposite.FirstRoundedVariant)
                {
                    roundTally[slot][read[slot]] = roundTally[slot].GetValueOrDefault(read[slot]) + 1;
                    continue;
                }
                compositeTally[slot].TryGetValue(read[slot], out double sum);
                compositeTally[slot][read[slot]] = sum + 1;
            }
        }

        string old = OldAnswer();
        var answer = new char[6];
        var votes = new string[6];
        var shapeNotes = new List<string>();
        bool strong = true;
        for (int slot = 0; slot < 6; slot++)
        {
            var score = compositeTally[slot].ToDictionary(pair => pair.Key, pair => pair.Value / compositeReads);
            if (IsSyllable(old[slot]))
            {
                score.TryGetValue(old[slot], out double sum);
                score[old[slot]] = sum + (slots[slot].IsConfident() ? SingleConfidentWeight : 1);
            }
            if (score.Count == 0)
            {
                answer[slot] = '?';
                votes[slot] = "0";
                strong = false;
                continue;
            }
            double best = score.Values.Max();
            double second = score.Values.OrderByDescending(value => value).Skip(1).DefaultIfEmpty(0).First();
            bool oldTied = IsSyllable(old[slot]) && score.TryGetValue(old[slot], out double oldScore) && oldScore >= best - 1e-9;
            answer[slot] = oldTied ? old[slot] : score.First(pair => pair.Value >= best - 1e-9).Key;
            // 받침 ㅇ/ㅁ은 판독기가 자주 헷갈려서 한 장씩 판독이 모서리 비율로 따로 정한다(허풍선영상2 랑→람).
            // 합성 표가 그 자리에서 약할 때만(6점 미만) 보정된 글자를 쓰고, 두 글자 점수를 합쳐 본다.
            // 합성이 강하면 합성을 따른다: 모서리 보정이 022033 양→얌, 180248 청→첨으로 틀린 적이 있다.
            if (best < CompositeStrongScore
                && answer[slot] != old[slot] && IsSyllable(answer[slot]) && IsSyllable(old[slot]) && JongCorrected(slot)
                && OnlyIeungMieumDiffers(answer[slot], old[slot]))
            {
                double pair = score.GetValueOrDefault(answer[slot]) + score.GetValueOrDefault(old[slot]);
                char replaced = answer[slot];
                answer[slot] = old[slot];
                best = pair;
                second = score.Where(entry => entry.Key != replaced && entry.Key != old[slot])
                    .Select(entry => entry.Value).DefaultIfEmpty(0).Max();
            }
            // 첫 자음 ㅅ/ㅈ은 모양 표로 다시 본다(ConsonantShape 설명). 바꿀 글자를 이 회차 판독기가 한 번이라도 읽었을 때만 바꾸고,
            // 두 글자 점수를 합쳐 그 자리 점수로 쓴다(받침 ㅇ/ㅁ 보정과 같은 방식).
            if (IsSyllable(answer[slot]) && SwapSiotJieut(answer[slot]) is char swapped)
            {
                bool beside = VowelBeside(answer[slot]);
                char? verdict = shape.Verdict(slot, beside, out string shapeNote);
                char cho = Choseong(answer[slot]) == ChoseongSiot ? 'ㅅ' : 'ㅈ';
                bool seen = score.ContainsKey(swapped) || old[slot] == swapped;
                // 판독기가 이 자리를 ㅅ/ㅈ 글자로 충분히 본 때만(두 글자 점수 합 6점 이상). 22:40 2회차 첫 자리는 화면이 '구'인데
                // 약한 '수'(2.9점)가 뽑힌 상태에서 ㄱ의 가로획을 ㅈ 표로 세어 '주'로 바꿨다.
                bool family = score.GetValueOrDefault(answer[slot]) + score.GetValueOrDefault(swapped) >= CompositeStrongScore;
                if (verdict is char want && want != cho && seen && family)
                {
                    char replaced = answer[slot];
                    double pair = score.GetValueOrDefault(replaced) + score.GetValueOrDefault(swapped);
                    answer[slot] = swapped;
                    best = pair;
                    second = score.Where(entry => entry.Key != replaced && entry.Key != swapped)
                        .Select(entry => entry.Value).DefaultIfEmpty(0).Max();
                    shapeNotes.Add($"자리{slot + 1} {replaced}→{swapped} 모양 {shapeNote}");
                }
                else if (verdict is not null || shapeNote != "ㅅ0/ㅈ0")
                {
                    shapeNotes.Add($"자리{slot + 1} {answer[slot]} 모양 {shapeNote}{(verdict is null ? " 보류" : verdict == cho ? " 일치" : " 판독기 표가 약해 유지")}");
                }
            }
            // 첫 자음 ㅇ/ㅁ만 다른 두 글자가 함께 읽혔으면 둥근 그림 두 장의 표로 정한다(GlyphComposite.Rounded 설명).
            // 저장 영상에서 둥근 그림은 진짜 ㅁ(마·면·명)을 ㅇ으로 바꾼 적이 없고 옥·궁·남을 바로잡았다.
            if (IsSyllable(answer[slot]))
            {
                foreach (char other in IeungMieumSwaps(answer[slot]))
                {
                    if (!score.ContainsKey(other) && old[slot] != other)
                        continue;
                    int keep = roundTally[slot].GetValueOrDefault(answer[slot]);
                    int take = roundTally[slot].GetValueOrDefault(other);
                    if (take < 2 || take <= 2 * keep)
                        continue;
                    char replaced = answer[slot];
                    best = score.GetValueOrDefault(replaced) + score.GetValueOrDefault(other);
                    answer[slot] = other;
                    second = score.Where(entry => entry.Key != replaced && entry.Key != other)
                        .Select(entry => entry.Value).DefaultIfEmpty(0).Max();
                    shapeNotes.Add($"자리{slot + 1} {replaced}→{other} 둥근그림 {take}:{keep}");
                    break;
                }
            }
            votes[slot] = best.ToString("0.0", CultureInfo.InvariantCulture);
            if (best < CompositeStrongScore || best - second < CompositeStrongGap)
                strong = false;
        }

        string current = new(answer);
        string? previous = compositeAnswer;
        compositeAnswer = current;
        bool complete = current.All(IsSyllable);
        if (compositeCommit is null && strong && complete && previous == current)
            compositeCommit = current;
        string state = compositeCommit is not null ? "확정" : strong ? "강함" : "약함";
        compositeNote = $"합성 {current} {state} 점수 {string.Join("/", votes)} (누적 {compositeReads}번) | 합성판독 {string.Join(" ", reads)} | 잉크 {ink.Frames}프레임"
            + (shapeNotes.Count > 0 ? " | 모양 " + string.Join(", ", shapeNotes) : "");
    }

    private bool JongCorrected(int slot)
    {
        slots[slot].Decide(out string note, out _);
        return note.Contains("종성보정", StringComparison.Ordinal);
    }

    private static bool OnlyIeungMieumDiffers(char a, char b)
    {
        int ia = a - 0xAC00;
        int ib = b - 0xAC00;
        if (ia / 28 != ib / 28)
            return false;
        int ja = ia % 28;
        int jb = ib % 28;
        return (ja == JongseongIeung && jb == JongseongMieum) || (ja == JongseongMieum && jb == JongseongIeung);
    }

    private const int ChoseongSiot = 9;
    private const int ChoseongJieut = 12;

    private static int Choseong(char ch) => (ch - 0xAC00) / 588;

    // 첫 자음이 ㅅ이면 ㅈ으로, ㅈ이면 ㅅ으로 바꾼 글자. 둘 다 아니면 null.
    private static char? SwapSiotJieut(char ch)
    {
        int code = ch - 0xAC00;
        int cho = code / 588;
        int rest = code % 588;
        if (cho == ChoseongSiot)
            return (char)(0xAC00 + (ChoseongJieut * 588) + rest);
        if (cho == ChoseongJieut)
            return (char)(0xAC00 + (ChoseongSiot * 588) + rest);
        return null;
    }

    // 모음이 자음 오른쪽에 붙는 글자(ㅏㅐㅑㅒㅓㅔㅕㅖㅣ). 나머지(ㅗㅜㅡ와 겹모음)는 자음이 위에 있다.
    private static bool VowelBeside(char ch)
    {
        int jung = (ch - 0xAC00) % 588 / 28;
        return jung <= 7 || jung == 20;
    }

    private static Dictionary<char, int>[] NewRoundTally() =>
        Enumerable.Range(0, 6).Select(_ => new Dictionary<char, int>()).ToArray();

    // 첫 자음 ㅇ↔ㅁ을 바꾼 글자. 받침은 넣지 않는다: 작은 받침 ㅁ은 흐림으로 모서리가 둥글어져
    // 공개 영상2의 '람'을 둥근 그림이 '랑'으로 읽었다(받침은 기존 모서리 비율 보정이 맡는다).
    private static IEnumerable<char> IeungMieumSwaps(char ch)
    {
        int code = ch - 0xAC00;
        int cho = code / 588;
        int jung = code % 588 / 28;
        int jong = code % 28;
        const int ChoIeung = 11;
        const int ChoMieum = 6;
        if (cho == ChoIeung || cho == ChoMieum)
            yield return (char)(0xAC00 + ((cho == ChoIeung ? ChoMieum : ChoIeung) * 588) + (jung * 28) + jong);
    }

    private static Dictionary<char, double>[] NewTally() =>
        Enumerable.Range(0, 6).Select(_ => new Dictionary<char, double>()).ToArray();

    // 합성 그림은 글자 영역 3배 확대 + 사방 24픽셀 테두리라 기존 한 장 판독과 같은 자리 계산을 쓴다.
    private static string SlotsOf(IEnumerable<(string Glyph, double X, double Y)> found, int imageWidth)
    {
        var result = new char[] { '?', '?', '?', '?', '?', '?' };
        var distance = new double[] { 9, 9, 9, 9, 9, 9 };
        foreach ((string glyph, double x, _) in found)
        {
            if (glyph.Length != 1 || !IsSyllable(glyph[0]))
                continue;
            double cropX = ToCropFraction(x, imageWidth);
            int slot = NearestSlot(cropX);
            if (slot < 0)
                continue;
            double gap = Math.Abs(SlotX[slot] - cropX);
            if (gap < distance[slot])
            {
                distance[slot] = gap;
                result[slot] = glyph[0];
            }
        }
        return new string(result);
    }

    private bool GlyphSettled(Mat frame)
    {
        using var region = new Mat(frame, GlyphArea);
        using var current = new Mat();
        Cv2.CvtColor(region, current, ColorConversionCodes.BGR2GRAY);
        using var blurred = new Mat();
        Cv2.Blur(current, blurred, new Size(11, 11));
        if (lastGlyph is null || lastGlyph.Width != blurred.Width || lastGlyph.Height != blurred.Height)
        {
            lastGlyph?.Dispose();
            lastGlyph = blurred.Clone();
            settledRun = 0;
            return false;
        }

        using var diff = new Mat();
        Cv2.Absdiff(blurred, lastGlyph, diff);
        double mean = Cv2.Mean(diff).Val0;
        lastGlyph.Dispose();
        lastGlyph = blurred.Clone();
        if (mean > 8.5)
        {
            settledRun = 0;
            return false;
        }

        settledRun++;
        return settledRun >= 2;
    }

    private void ReadGlyphs(Mat frame)
    {
        if (ocrError is not null)
            return;
        using var raw = new Mat(frame, GlyphArea);
        using var gray = new Mat();
        Cv2.CvtColor(raw, gray, ColorConversionCodes.BGR2GRAY);
        using Mat enhanced = Enhance(gray);
        if (!Cv2.ImEncode(".png", enhanced, out byte[] png) || png.Length < 32)
        {
            ocrError = "글자 영역 이미지를 저장하지 못했습니다.";
            return;
        }
        IEnumerable<(string Glyph, double X, double Y)> found;
        try
        {
            File.WriteAllBytes(glyphPath, png);
            session ??= OpenSession();
            found = session.Read(glyphPath);
        }
        catch (Exception error) when (error is InvalidOperationException or FileNotFoundException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            if (error is not GlyphReadRejected)
                DropSession();
            readFailures++;
            if (readFailures >= 5)
                ocrError = error.Message;
            previousGlyphGray?.Dispose();
            previousGlyphGray = gray.Clone();
            return;
        }

        foreach ((string glyph, double x, double y) in found)
        {
            if (glyph.Length != 1 || !IsSyllable(glyph[0]) || y < 0.40 || y > 0.62)
                continue;

            double cropX = ToCropFraction(x, enhanced.Width);
            int slot = NearestSlot(cropX);
            if (slot < 0 || SlotMoving(gray, slot))
                continue;

            double? ratio = CornerRatio(enhanced, x);
            slots[slot].Add(glyph[0], ratio, GlyphClarity(enhanced, x));
        }

        previousGlyphGray?.Dispose();
        previousGlyphGray = gray.Clone();
    }

    private bool SlotMoving(Mat gray, int slot)
    {
        if (previousGlyphGray is null
            || previousGlyphGray.Width != gray.Width
            || previousGlyphGray.Height != gray.Height)
            return true;

        int x0 = Math.Clamp((int)Math.Round((SlotX[slot] - 0.06) * gray.Width), 0, gray.Width - 2);
        int x1 = Math.Clamp((int)Math.Round((SlotX[slot] + 0.06) * gray.Width), x0 + 1, gray.Width);
        var rect = new Rect(x0, 4, x1 - x0, Math.Max(1, gray.Height - 8));
        using var current = new Mat(gray, rect);
        using var previous = new Mat(previousGlyphGray, rect);
        using var diff = new Mat();
        Cv2.Absdiff(current, previous, diff);
        return Cv2.Mean(diff).Val0 > 8;
    }

    private static double ToCropFraction(double visionX, int enhancedWidth)
    {
        const int border = 24;
        const double scale = 3;
        double cropWidth = (enhancedWidth - (border * 2)) / scale;
        if (cropWidth <= 1)
            return visionX;
        return ((visionX * enhancedWidth) - border) / (cropWidth * scale);
    }

    private static int NearestSlot(double x)
    {
        int best = 0;
        double distance = Math.Abs(SlotX[0] - x);
        for (int i = 1; i < SlotX.Length; i++)
        {
            double candidate = Math.Abs(SlotX[i] - x);
            if (candidate < distance)
            {
                distance = candidate;
                best = i;
            }
        }
        return distance <= 0.08 ? best : -1;
    }

    internal static Rect GlyphRect => GlyphArea;
    internal static double SlotCenter(int slot) => SlotX[slot];
    internal static Mat EnhanceForLab(Mat luma) => Enhance(luma);

    private static Mat Enhance(Mat luma)
    {
        using var luma32 = new Mat();
        luma.ConvertTo(luma32, MatType.CV_32FC1);
        float low = Percentile(luma32, 0.12f);
        float high = Percentile(luma32, 0.78f);
        if (high < low + 12)
            high = low + 12;
        double scale = 255.0 / (high - low);
        using var stretched = new Mat();
        luma.ConvertTo(stretched, MatType.CV_8UC1, scale, -low * scale);
        using var scaled = new Mat();
        Cv2.Resize(stretched, scaled, new Size(stretched.Width * 3, stretched.Height * 3), 0, 0, InterpolationFlags.Lanczos4);
        var bordered = new Mat();
        Cv2.CopyMakeBorder(scaled, bordered, 24, 24, 24, 24, BorderTypes.Constant, Scalar.All(255));
        return bordered;
    }

    private double PanelScore(Mat frame)
    {
        using var region = new Mat(frame, PromptArea);
        Cv2.CvtColor(region, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.MatchTemplate(gray, prompt, score, TemplateMatchModes.CCoeffNormed);
        return score.At<float>(0, 0);
    }

    private static float Percentile(Mat values, float percentile)
    {
        int length = values.Rows * values.Cols;
        var data = new float[length];
        MarshalCopy(values, data);
        Array.Sort(data);
        int index = (int)Math.Clamp(Math.Round((length - 1) * percentile), 0, length - 1);
        return data[index];
    }

    private static void MarshalCopy(Mat values, float[] data)
    {
        System.Runtime.InteropServices.Marshal.Copy(values.Data, data, 0, data.Length);
    }

    private static double GlyphClarity(Mat image, double normalizedX)
    {
        int center = (int)Math.Round(normalizedX * image.Width);
        int half = (int)Math.Round(image.Width * 0.045);
        int x0 = Math.Clamp(center - half, 0, image.Width - 1);
        int x1 = Math.Clamp(center + half, x0 + 1, image.Width);
        int y0 = (int)(image.Height * 0.25);
        int y1 = Math.Clamp((int)(image.Height * 0.80), 1, image.Height);
        int width = x1 - x0;
        int height = y1 - y0;
        int top = height, bottom = -1, left = width, right = -1, marks = 0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (image.At<byte>(y0 + y, x0 + x) >= 120)
                    continue;
                marks++;
                top = Math.Min(top, y);
                bottom = Math.Max(bottom, y);
                left = Math.Min(left, x);
                right = Math.Max(right, x);
            }
        }
        if (marks < 80 || bottom < top)
            return 0;
        int boxHeight = bottom - top + 1;
        int boxWidth = right - left + 1;
        if (boxHeight < 28 || boxWidth < 12 || boxWidth > boxHeight * 1.15)
            return 0;

        double sum = 0;
        int count = boxWidth * boxHeight;
        int solid = 0;
        for (int y = top; y <= bottom; y++)
        {
            for (int x = left; x <= right; x++)
            {
                byte pixel = image.At<byte>(y0 + y, x0 + x);
                sum += pixel;
                if (pixel < 80)
                    solid++;
            }
        }
        double mean = sum / count;
        double variance = 0;
        for (int y = top; y <= bottom; y++)
        {
            for (int x = left; x <= right; x++)
            {
                double delta = image.At<byte>(y0 + y, x0 + x) - mean;
                variance += delta * delta;
            }
        }
        return solid * Math.Sqrt(variance / count);
    }

    private static double? CornerRatio(Mat image, double normalizedX)
    {
        int center = (int)Math.Round(normalizedX * image.Width);
        int half = (int)Math.Round(image.Width * 0.055);
        int x0 = Math.Clamp(center - half, 0, image.Width - 1);
        int x1 = Math.Clamp(center + half, x0 + 1, image.Width);
        int y0 = (int)(image.Height * 0.18);
        int y1 = (int)(image.Height * 0.86);
        int width = x1 - x0;
        int height = y1 - y0;
        if (width < 8 || height < 8)
            return null;

        var ink = new bool[height, width];
        int marks = 0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (image.At<byte>(y0 + y, x0 + x) < 130)
                {
                    ink[y, x] = true;
                    marks++;
                }
            }
        }
        if (marks < 30)
            return null;

        RemoveSpecks(ink);
        if (!Tight(ink, out ink))
            return null;
        int top = (int)(ink.GetLength(0) * 0.58);
        var bottom = Slice(ink, top, ink.GetLength(0), 0, ink.GetLength(1));
        if (!Tight(bottom, out bottom))
            return null;

        const int size = 36;
        var small = new bool[size, size];
        int sourceHeight = bottom.GetLength(0);
        int sourceWidth = bottom.GetLength(1);
        for (int y = 0; y < size; y++)
        {
            int sy = Math.Min(sourceHeight - 1, y * sourceHeight / size);
            for (int x = 0; x < size; x++)
            {
                int sx = Math.Min(sourceWidth - 1, x * sourceWidth / size);
                small[y, x] = bottom[sy, sx];
            }
        }

        const int k = 7;
        double corners = (Patch(small, 0, k, 0, k) + Patch(small, 0, k, size - k, size)
            + Patch(small, size - k, size, 0, k) + Patch(small, size - k, size, size - k, size)) / 4;
        double mids = (Patch(small, 0, k, 14, 22) + Patch(small, size - k, size, 14, 22)
            + Patch(small, 14, 22, 0, k) + Patch(small, 14, 22, size - k, size)) / 4;
        return corners / (mids + 0.001);
    }

    private static void RemoveSpecks(bool[,] ink)
    {
        int height = ink.GetLength(0);
        int width = ink.GetLength(1);
        var keep = new bool[height, width];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (!ink[y, x])
                    continue;
                int neighbors = 0;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int ny = y + dy;
                    if (ny < 0 || ny >= height)
                        continue;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0)
                            continue;
                        int nx = x + dx;
                        if (nx >= 0 && nx < width && ink[ny, nx])
                            neighbors++;
                    }
                }
                keep[y, x] = neighbors >= 2;
            }
        }
        Array.Copy(keep, ink, keep.Length);
    }

    private static bool Tight(bool[,] ink, out bool[,] cropped)
    {
        int height = ink.GetLength(0);
        int width = ink.GetLength(1);
        int top = height, bottom = -1, left = width, right = -1;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (!ink[y, x])
                    continue;
                top = Math.Min(top, y);
                bottom = Math.Max(bottom, y);
                left = Math.Min(left, x);
                right = Math.Max(right, x);
            }
        }
        if (bottom < top || right - left < 5 || bottom - top < 5)
        {
            cropped = ink;
            return false;
        }
        cropped = Slice(ink, top, bottom + 1, left, right + 1);
        return true;
    }

    private static bool[,] Slice(bool[,] ink, int y0, int y1, int x0, int x1)
    {
        var slice = new bool[y1 - y0, x1 - x0];
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
                slice[y - y0, x - x0] = ink[y, x];
        }
        return slice;
    }

    private static double Patch(bool[,] ink, int y0, int y1, int x0, int x1)
    {
        int marks = 0;
        int total = 0;
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                total++;
                if (ink[y, x])
                    marks++;
            }
        }
        return total == 0 ? 0 : (double)marks / total;
    }

    private static bool IsSyllable(char ch) => ch is >= '\uAC00' and <= '\uD7A3';

    private static string Format(TimeSpan time) => time.ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);

    private static SlotAccumulator[] NewSlots() => [new(), new(), new(), new(), new(), new()];

    private sealed class SlotAccumulator
    {
        private readonly Dictionary<char, int> counts = [];
        private readonly Dictionary<char, double> weights = [];
        private readonly Dictionary<char, List<double>> ratios = [];
        private Dictionary<char, int> bestCounts = [];
        private Dictionary<char, double> bestWeights = [];
        private Dictionary<char, List<double>> bestRatios = [];
        private int bestVotes;
        private bool burstOpen;
        private bool locked;

        public void Add(char glyph, double? ratio, double clarity)
        {
            if (locked)
                return;
            burstOpen = true;
            counts[glyph] = counts.GetValueOrDefault(glyph) + 1;
            if (clarity > 0)
                weights[glyph] = weights.GetValueOrDefault(glyph) + clarity;
            if (ratio is double value)
            {
                if (!ratios.TryGetValue(glyph, out List<double>? list))
                    ratios[glyph] = list = [];
                list.Add(value);
            }
            if (Confident(counts))
                Lock();
        }

        private void Lock()
        {
            locked = true;
            bestVotes = counts.Values.Sum();
            bestCounts = new Dictionary<char, int>(counts);
            bestWeights = new Dictionary<char, double>(weights);
            bestRatios = ratios.ToDictionary(pair => pair.Key, pair => new List<double>(pair.Value));
        }

        private static bool Confident(Dictionary<char, int> tally)
        {
            if (tally.Count == 0)
                return false;
            char winner = tally.OrderByDescending(pair => pair.Value).First().Key;
            if (!IsSyllable(winner))
                return false;
            int winnerVotes = tally[winner];
            int total = tally.Values.Sum();
            int runnerUp = tally.Where(pair => pair.Key != winner).Select(pair => pair.Value).DefaultIfEmpty(0).Max();
            return winnerVotes >= 3 && winnerVotes * 2 > total && winnerVotes - runnerUp >= 2;
        }

        public void EndBurst()
        {
            if (!burstOpen)
                return;
            burstOpen = false;
            if (!locked)
            {
                int votes = counts.Values.Sum();
                if (votes > bestVotes)
                {
                    bestVotes = votes;
                    bestCounts = new Dictionary<char, int>(counts);
                    bestWeights = new Dictionary<char, double>(weights);
                    bestRatios = ratios.ToDictionary(pair => pair.Key, pair => new List<double>(pair.Value));
                }
            }
            counts.Clear();
            weights.Clear();
            ratios.Clear();
        }

        public bool IsConfident()
        {
            if (!TryPick(out char winner, out char[] ordered) || !IsSyllable(winner))
                return false;
            Dictionary<char, int> active = ActiveCounts();
            int winnerVotes = active[winner];
            int runnerUpVotes = ordered.Length > 1 ? active[ordered[1]] : 0;
            return winnerVotes >= 3 && winnerVotes - runnerUpVotes >= 2;
        }

        public bool NeedsJongSample()
        {
            if (!TryPick(out char winner, out _) || !IsSyllable(winner))
                return false;
            int jong = (winner - 0xAC00) % 28;
            if (jong != JongseongIeung && jong != JongseongMieum)
                return false;
            if (!ActiveRatios().TryGetValue(winner, out List<double>? samples) || samples.Count < 2)
                return true;
            double lower = Percentile(samples, 0.25);
            double upper = Percentile(samples, 0.75);
            bool decisive = (lower >= SquareCornerRatio && jong == JongseongIeung)
                || (upper <= RoundCornerRatio && jong == JongseongMieum);
            return !decisive && samples.Count < 8;
        }

        public char Decide(out string note, out int margin)
        {
            if (!TryPick(out char winner, out char[] ordered))
            {
                note = "표 없음";
                margin = 0;
                return '?';
            }
            Dictionary<char, int> activeCounts = ActiveCounts();
            Dictionary<char, double> activeWeights = ActiveWeights();
            int votes = activeCounts.Values.Sum();
            int winnerVotes = activeCounts[winner];
            int runnerUpVotes = ordered.Length > 1 ? activeCounts[ordered[1]] : 0;
            margin = winnerVotes - runnerUpVotes;
            string alternate = ordered.Length > 1 ? $" 다음 {ordered[1]} {runnerUpVotes}" : "";
            string selection = activeWeights.Count > 0 && activeCounts.OrderByDescending(pair => pair.Value).First().Key != winner
                ? " 선명프레임우선"
                : "";
            note = $"{winner} {winnerVotes}/{votes} 차{margin}{alternate}{selection}";
            if (!IsSyllable(winner))
                return winner;

            int jong = (winner - 0xAC00) % 28;
            if (jong != JongseongIeung && jong != JongseongMieum)
                return winner;
            if (!ActiveRatios().TryGetValue(winner, out List<double>? samples) || samples.Count < 2)
            {
                note += " 종성표본부족";
                return winner;
            }

            double lower = Percentile(samples, 0.25);
            double upper = Percentile(samples, 0.75);
            if (lower >= SquareCornerRatio && jong == JongseongIeung)
            {
                char corrected = WithJongseong(winner, JongseongMieum);
                note += $" 종성보정 {winner}→{corrected} 모서리비 p25 {lower:0.00}";
                return corrected;
            }
            if (upper <= RoundCornerRatio && jong == JongseongMieum)
            {
                char corrected = WithJongseong(winner, JongseongIeung);
                note += $" 종성보정 {winner}→{corrected} 모서리비 p75 {upper:0.00}";
                return corrected;
            }

            note += $" 종성유지 모서리비 p25 {lower:0.00}/p75 {upper:0.00}";
            return winner;
        }

        private bool TryPick(out char winner, out char[] ordered)
        {
            Dictionary<char, int> activeCounts = ActiveCounts();
            Dictionary<char, double> activeWeights = ActiveWeights();
            if (activeCounts.Count == 0)
            {
                winner = '?';
                ordered = [];
                return false;
            }

            ordered = activeWeights.Count > 0
                ? activeWeights.OrderByDescending(pair => pair.Value).Select(pair => pair.Key).ToArray()
                : activeCounts.OrderByDescending(pair => pair.Value).Select(pair => pair.Key).ToArray();
            winner = ordered[0];
            return true;
        }

        private Dictionary<char, int> ActiveCounts() =>
            locked || bestVotes > counts.Values.Sum() ? bestCounts : counts;

        private Dictionary<char, double> ActiveWeights() =>
            locked || bestVotes > counts.Values.Sum() ? bestWeights : weights;

        private Dictionary<char, List<double>> ActiveRatios() =>
            locked || bestVotes > counts.Values.Sum() ? bestRatios : ratios;

        private static char WithJongseong(char glyph, int jong)
        {
            int code = glyph - 0xAC00;
            int cho = code / 588;
            int jung = code % 588 / 28;
            return (char)(0xAC00 + (cho * 588) + (jung * 28) + jong);
        }

        private static double Percentile(List<double> values, double percentile)
        {
            double[] sorted = values.OrderBy(value => value).ToArray();
            double position = (sorted.Length - 1) * percentile;
            int lower = (int)Math.Floor(position);
            int upper = (int)Math.Ceiling(position);
            if (lower == upper)
                return sorted[lower];
            double weight = position - lower;
            return (sorted[lower] * (1 - weight)) + (sorted[upper] * weight);
        }
    }

    // BONGHWANG_OCR=windows | paddle-line | paddle-cell 로 Windows 판독 엔진을 고른다(채점용). 기본은 windows.
    private IGlyphSession OpenSession()
    {
        if (!OperatingSystem.IsWindows())
            return new VisionSession();
        string engine = Environment.GetEnvironmentVariable("BONGHWANG_OCR") ?? "windows";
        return engine switch
        {
            "paddle-line" => new PaddleGlyphSession(perCell: false),
            "paddle-cell" => new PaddleGlyphSession(perCell: true),
            _ => new WindowsGlyphSession()
        };
    }

    private interface IGlyphSession : IDisposable
    {
        IEnumerable<(string Glyph, double X, double Y)> Read(string imagePath);
    }

    private sealed class WindowsGlyphSession : IGlyphSession
    {
#if WINDOWS10_0_19041_0_OR_GREATER
        private readonly OcrEngine engine;

        public WindowsGlyphSession()
        {
            Language? language = OcrEngine.AvailableRecognizerLanguages
                .FirstOrDefault(item => item.LanguageTag.StartsWith("ko", StringComparison.OrdinalIgnoreCase));
            engine = language is null
                ? throw new InvalidOperationException("Windows에 한국어 광학 문자 인식이 없습니다. 설정 > 시간 및 언어 > 언어 및 지역에서 한국어 옵션의 광학 문자 인식을 설치하세요.")
                : OcrEngine.TryCreateFromLanguage(language)
                    ?? throw new InvalidOperationException("Windows 한국어 문자 인식기를 시작하지 못했습니다.");
        }

        public IEnumerable<(string Glyph, double X, double Y)> Read(string imagePath) =>
            ReadAsync(imagePath).GetAwaiter().GetResult();

        public void Dispose()
        {
        }

        // Windows 문자 인식은 맥 Vision과 달리 붙어 있는 글자를 한 단어로 묶고, 단어 상자 하나만 돌려준다.
        // 예전에는 단어 상자를 글자 수로 똑같이 나눠 자리를 정했는데, 일그러진 글자가 묶이거나 빠지면 자리가 밀려
        // 허풍선영상(파성령연지청)·허풍선영상2(사다마사주람)를 둘 다 틀렸다(12/6 Windows 리허설).
        // 그래서 여섯 칸을 글자 사이 빈 열에서 잘라 넓은 흰 틈을 두고 다시 늘어놓은 그림을 읽는다.
        // 칸마다 한 단어로 읽히므로 글자가 어느 칸인지 정확히 알 수 있고, 위치는 원래 그림 좌표로 되돌려 준다.
        private async Task<List<(string Glyph, double X, double Y)>> ReadAsync(string imagePath)
        {
            using Mat source = Cv2.ImDecode(await File.ReadAllBytesAsync(imagePath), ImreadModes.Grayscale);
            if (source.Empty())
                throw new InvalidOperationException("글자 그림을 읽지 못했습니다.");

            int[] cuts = SlotCuts(source);
            // 틈은 그림 높이의 절반. 12/6 Windows 리허설(정답 있는 영상 두 개)에서 0.25·0.4·0.5·0.65·1·2배를 비교해
            // 0.5배가 12글자 중 11글자로 가장 많이 맞았다(예전 단어 나누기는 7글자). 2배는 그림이 너무 넓어져 거의 못 읽었다.
            int gap = Math.Max(20, source.Height / 2);
            int spreadWidth = source.Width + (gap * (cuts.Length - 2));
            using var spread = new Mat(source.Height, spreadWidth, MatType.CV_8UC1, Scalar.All(255));
            var cells = new (int SpreadX, int SourceX, int Width)[cuts.Length - 1];
            int cursor = 0;
            for (int cell = 0; cell < cells.Length; cell++)
            {
                int from = cuts[cell];
                int width = cuts[cell + 1] - from;
                cells[cell] = (cursor, from, width);
                if (width > 0)
                {
                    using var piece = new Mat(source, new Rect(from, 0, width, source.Height));
                    using var target = new Mat(spread, new Rect(cursor, 0, width, source.Height));
                    piece.CopyTo(target);
                }
                cursor += width + gap;
            }

            double sourceWidth = source.Width;
            double sourceHeight = source.Height;
            var found = new List<(string, double, double)>();
            foreach ((char glyph, double spreadX, double centerY) in await RecognizeAsync(spread))
            {
                int cell = CellAt(cells, spreadX, gap);
                double offset = Math.Clamp(spreadX - cells[cell].SpreadX, 0, Math.Max(0, cells[cell].Width - 1));
                // 맥 Vision처럼 x는 왼쪽, y는 아래쪽이 0인 0~1 값으로 돌려준다.
                found.Add((glyph.ToString(), (cells[cell].SourceX + offset) / sourceWidth, 1 - (centerY / sourceHeight)));
            }
            return found;
        }

        // 흑백 그림을 읽어 글자마다 (글자, 가운데 x, 가운데 y)를 그림 픽셀 좌표로 돌려준다.
        // 한 단어에 글자가 여럿이면 단어 상자를 글자 수로 나눈다.
        private async Task<List<(char Glyph, double X, double Y)>> RecognizeAsync(Mat gray)
        {
            using var ocrInput = new Mat();
            double shrink = 1;
            int limit = (int)OcrEngine.MaxImageDimension;
            if (gray.Width > limit || gray.Height > limit)
            {
                shrink = Math.Min(limit / (double)gray.Width, limit / (double)gray.Height);
                Cv2.Resize(gray, ocrInput, new Size((int)(gray.Width * shrink), (int)(gray.Height * shrink)), 0, 0, InterpolationFlags.Area);
            }
            else
            {
                gray.CopyTo(ocrInput);
            }
            using var bgra = new Mat();
            Cv2.CvtColor(ocrInput, bgra, ColorConversionCodes.GRAY2BGRA);
            byte[] pixels = new byte[bgra.Width * bgra.Height * 4];
            System.Runtime.InteropServices.Marshal.Copy(bgra.Data, pixels, 0, pixels.Length);
            using SoftwareBitmap bitmap = SoftwareBitmap.CreateCopyFromBuffer(
                pixels.AsBuffer(), BitmapPixelFormat.Bgra8, bgra.Width, bgra.Height, BitmapAlphaMode.Premultiplied);
            OcrResult result = await engine.RecognizeAsync(bitmap);

            var glyphs = new List<(char, double, double)>();
            foreach (OcrLine line in result.Lines)
            {
                foreach (OcrWord word in line.Words)
                {
                    var syllables = word.Text.Where(IsSyllable).ToList();
                    if (syllables.Count == 0)
                        continue;
                    Windows.Foundation.Rect rect = word.BoundingRect;
                    double slice = rect.Width / syllables.Count;
                    double centerY = (rect.Y + (rect.Height / 2)) / shrink;
                    for (int i = 0; i < syllables.Count; i++)
                        glyphs.Add((syllables[i], (rect.X + (slice * i) + (slice / 2)) / shrink, centerY));
                }
            }
            return glyphs;
        }

        private static int CellAt((int SpreadX, int SourceX, int Width)[] cells, double spreadX, int gap)
        {
            int best = 0;
            double distance = double.MaxValue;
            for (int i = 0; i < cells.Length; i++)
            {
                double left = cells[i].SpreadX - (gap / 2.0);
                double right = cells[i].SpreadX + cells[i].Width + (gap / 2.0);
                if (spreadX >= left && spreadX < right)
                    return i;
                double center = cells[i].SpreadX + (cells[i].Width / 2.0);
                if (Math.Abs(center - spreadX) < distance)
                {
                    distance = Math.Abs(center - spreadX);
                    best = i;
                }
            }
            return best;
        }
#else
        public WindowsGlyphSession() =>
            throw new InvalidOperationException("Windows 글자 인식은 Windows에서 빌드한 프로그램에서만 동작합니다.");

        public IEnumerable<(string Glyph, double X, double Y)> Read(string imagePath) =>
            throw new InvalidOperationException("Windows 글자 인식은 Windows에서 빌드한 프로그램에서만 동작합니다.");

        public void Dispose()
        {
        }
#endif
    }

    // 그림(3배 확대 + 사방 24픽셀 테두리)에서 여섯 칸을 나눌 x 위치 일곱 개. 이웃 칸 가운데 지점 근처에서 잉크가 가장 적은 열을 고른다.
    private static int[] SlotCuts(Mat image)
    {
        const int border = 24;
        int width = image.Width;
        double cropWidth = width - (border * 2);
        if (cropWidth <= SlotX.Length)
            return [0, width];

        using var inkColumns = new Mat();
        using var inverted = new Mat();
        Cv2.BitwiseNot(image, inverted);
        Cv2.Reduce(inverted, inkColumns, ReduceDimension.Row, ReduceTypes.Sum, MatType.CV_32SC1.Value);
        var ink = new int[width];
        System.Runtime.InteropServices.Marshal.Copy(inkColumns.Data, ink, 0, ink.Length);

        var cuts = new int[SlotX.Length + 1];
        cuts[0] = 0;
        cuts[^1] = width;
        int search = (int)Math.Round(cropWidth * 0.035);
        for (int i = 1; i < SlotX.Length; i++)
        {
            int middle = Math.Clamp(border + (int)Math.Round((SlotX[i - 1] + SlotX[i]) / 2 * cropWidth), cuts[i - 1] + 1, width - 2);
            int best = middle;
            int last = Math.Min(width - 2, middle + search);
            for (int x = Math.Max(cuts[i - 1] + 1, middle - search); x <= last; x++)
            {
                if (ink[x] < ink[best] || (ink[x] == ink[best] && Math.Abs(x - middle) < Math.Abs(best - middle)))
                    best = x;
            }
            cuts[i] = best;
        }
        return cuts;
    }

    // PaddleOCR 한국어 인식 모델로 읽는다. 맥 Vision처럼 글자마다 (글자, x, y)를 0~1 값으로 돌려준다(y는 아래쪽 0).
    // line: 그림 한 장을 한 줄로 읽고 CTC 위치로 x를 정한다. cell: 여섯 칸을 잘라 칸마다 한 글자씩 읽는다.
    private sealed class PaddleGlyphSession(bool perCell) : IGlyphSession
    {
        private readonly PaddleGlyphReader reader = PaddleGlyphReader.Open();

        public IEnumerable<(string Glyph, double X, double Y)> Read(string imagePath)
        {
            using Mat source = Cv2.ImDecode(File.ReadAllBytes(imagePath), ImreadModes.Grayscale);
            if (source.Empty())
                throw new InvalidOperationException("글자 그림을 읽지 못했습니다.");

            var found = new List<(string, double, double)>();
            double width = source.Width;
            if (!perCell)
            {
                foreach ((char glyph, _, double x) in reader.Recognize(source))
                {
                    if (IsSyllable(glyph))
                        found.Add((glyph.ToString(), x / width, 0.5));
                }
                return found;
            }

            int[] cuts = SlotCuts(source);
            int pad = Math.Max(8, source.Height / 4);
            for (int cell = 0; cell + 1 < cuts.Length; cell++)
            {
                int from = cuts[cell];
                int cellWidth = cuts[cell + 1] - from;
                if (cellWidth < 2)
                    continue;
                using var piece = new Mat(source, new Rect(from, 0, cellWidth, source.Height));
                using var padded = new Mat();
                Cv2.CopyMakeBorder(piece, padded, 0, 0, pad, pad, BorderTypes.Constant, Scalar.All(255));
                var best = reader.Recognize(padded)
                    .Where(item => IsSyllable(item.Glyph))
                    .OrderByDescending(item => item.Prob)
                    .FirstOrDefault();
                if (best.Glyph != default)
                    found.Add((best.Glyph.ToString(), (from + (cellWidth / 2.0)) / width, 0.5));
            }
            return found;
        }

        public void Dispose() => reader.Dispose();
    }

    private void DropSession()
    {
        try
        {
            session?.Dispose();
        }
        catch
        {
        }
        session = null;
    }

    private sealed class VisionSession : IGlyphSession
    {
        // 한 장 판독은 보통 0.1초 안팎이다. 4초가 넘으면 멈춘 것으로 보고 버린다(주 루프가 무한히 기다리지 않게).
        // 새로 띄운 보조 프로그램의 첫 판독은 Vision 모델을 읽느라 느릴 수 있어 15초까지 기다린다
        // (짧게 잡으면 첫 판독이 늘 시간 초과 → 세션 버림 → 다시 첫 판독이 되어 판독이 영영 안 된다).
        // 이 프로그램에서 한 번이라도 답을 받았으면 모델 읽기는 끝난 것이다. 그 뒤 새로 띄운 보조 프로그램의 첫 판독은 6초까지만.
        // (매번 15초를 주면 보조 프로그램이 계속 멈출 때 판 하나에 15초씩 주 루프가 묶인다.)
        private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(4);
        private static readonly TimeSpan FirstReadTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan RespawnReadTimeout = TimeSpan.FromSeconds(6);
        private static volatile bool anySessionAnswered;
        private bool answeredOnce;
        private readonly Process process;
        private readonly StreamWriter input;
        private readonly StreamReader output;

        public VisionSession()
        {
            string binary = EnsureBinary();
            var start = new ProcessStartInfo(binary)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                // BOM 없는 UTF-8: Encoding.UTF8은 첫 줄 앞에 BOM(U+FEFF)을 붙여 첫 이미지 경로가 "\uFEFF/..."로 가서 열리지 않는다.
                StandardInputEncoding = new UTF8Encoding(false)
            };
            process = Process.Start(start) ?? throw new InvalidOperationException("문자 인식 보조 프로그램을 시작하지 못했습니다.");
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            input = process.StandardInput;
            output = process.StandardOutput;
            input.AutoFlush = true;
        }

        public IEnumerable<(string Glyph, double X, double Y)> Read(string imagePath)
        {
            input.WriteLine(imagePath);
            var glyphs = new List<(string, double, double)>();
            string? failure = null;
            while (ReadLineWithin(answeredOnce ? ReadTimeout : anySessionAnswered ? RespawnReadTimeout : FirstReadTimeout) is string line)
            {
                answeredOnce = true;
                anySessionAnswered = true;
                if (line == "END")
                {
                    if (failure is not null)
                        throw new GlyphReadRejected(failure);
                    return glyphs;
                }
                if (line.StartsWith("ERR ", StringComparison.Ordinal))
                    failure = line[4..];
                string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 4 && parts[0] == "CH"
                    && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double x)
                    && double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double y))
                {
                    glyphs.Add((parts[1], x, y));
                }
            }
            throw new InvalidOperationException("문자 인식 보조 프로그램이 응답 없이 끝났습니다.");
        }

        private string? ReadLineWithin(TimeSpan timeout)
        {
            Task<string?> pending = output.ReadLineAsync();
            // Wait/Result는 읽기 오류를 AggregateException으로 감싸 catch 조건(IOException 등)에 안 걸린다. 원래 예외로 꺼낸다.
            if (!((IAsyncResult)pending).AsyncWaitHandle.WaitOne(timeout))
                throw new TimeoutException($"문자 인식 보조 프로그램이 {timeout.TotalSeconds:0}초 동안 답하지 않았습니다.");
            return pending.GetAwaiter().GetResult();
        }

        public void Dispose()
        {
            try
            {
                if (!process.HasExited)
                {
                    input.WriteLine("EXIT");
                    process.WaitForExit(1000);
                }
            }
            catch (IOException)
            {
            }
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
            }
            process.Dispose();
        }

        private static string EnsureBinary()
        {
            string root = Directory.GetCurrentDirectory();
            string source = Path.Combine(root, "tools", "HangulVision.swift");
            string binary = Path.Combine(root, ".work", "tools", "hangul-vision");
            if (!File.Exists(source))
                throw new FileNotFoundException("문자 인식 보조 소스 tools/HangulVision.swift 가 없습니다.", source);
            if (File.Exists(binary) && File.GetLastWriteTimeUtc(binary) >= File.GetLastWriteTimeUtc(source))
                return binary;

            Directory.CreateDirectory(Path.GetDirectoryName(binary)!);
            var compile = Process.Start(new ProcessStartInfo("swiftc", $"-O -o \"{binary}\" \"{source}\"")
            {
                RedirectStandardError = true,
                UseShellExecute = false
            }) ?? throw new InvalidOperationException("swiftc를 시작하지 못했습니다.");
            string error = compile.StandardError.ReadToEnd();
            compile.WaitForExit();
            if (compile.ExitCode != 0)
                throw new InvalidOperationException($"문자 인식 보조 프로그램 컴파일에 실패했습니다. {error}");
            return binary;
        }
    }
}

// 보조 프로그램이 살아서 "ERR …"로 답한 경우(이미지 한 장 실패). 세션은 버리지 않는다.
sealed class GlyphReadRejected(string message) : InvalidOperationException(message);

sealed record CharacterReading(string FileName, int Attempt, TimeSpan DetectedAt, TimeSpan ReadFrom, TimeSpan ReadTo, string Candidate, string Detail);

enum DigitWatch { Stable, Ignore, Restart }
