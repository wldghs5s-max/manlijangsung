using System.Text;
using OpenCvSharp;

Console.OutputEncoding = Encoding.UTF8;
// Windows 배율(125%·150%)에서도 창 크기·좌표를 물리 픽셀로 받는다. 창을 찾거나 찍기 전에 켜야 한다.
WinBridge.EnableDpiAwareness();

const int brickPurchaseQuantity = 100;
const int questTarget = 10_000;
const string defaultRecording = "public/만리장성수리.mp4";
const string usage =
    "사용법: BonghwangWall.exe [--verify] [--pilot] [--rehearse] [--live] [--snapshot] [--dry-run] [--window 제목 | --screen] [영상.mp4]\n" +
    "인자 없이 실행하면 실시간 대기 모드로 시작합니다. (F11: 시작/일시정지, F8: 종료)";

bool noArgs = args.Length == 0;
bool verify = false;
bool pilot = false;
bool rehearse = false;
bool where = false;
bool live = noArgs;
bool snapshot = false;
bool dryRun = false;
bool screenOnly = false;
string? windowTitle = null;
string? recording = null;
for (int i = 0; i < args.Length; i++)
{
    string arg = args[i];
    if (arg is "--help" or "-h")
    {
        Console.WriteLine(usage);
        return 0;
    }
    // 진단용: 녹화 영상에서 서버 연결 확인 창이 보인 프레임 수를 센다(입력은 보내지 않음).
    if (arg == "--scan-server-dialog" && i + 1 < args.Length)
    {
        BundledFiles.Prepare();
        using var scanHud = new HudReader();
        using var scanVideo = File.OpenRead(Path.GetFullPath(args[++i]));
        using var scanCapture = new VideoCapture(scanVideo, VideoCaptureAPIs.FFMPEG, Array.Empty<int>());
        using var scanFrame = new Mat();
        // 세 번째 인자를 주면 처음 걸린 프레임을 그 파일로 저장한다(오탐 확인용).
        string? scanSave = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : null;
        int total = 0, found = 0, first = -1;
        while (scanCapture.Read(scanFrame) && !scanFrame.Empty())
        {
            if (scanHud.HasSystemConfirmDialog(scanFrame))
            {
                found++;
                if (first < 0)
                {
                    first = total;
                    if (scanSave is not null)
                        Cv2.ImWrite(Path.GetFullPath(scanSave), scanFrame);
                }
            }
            total++;
        }
        Console.WriteLine($"서버 확인 창 {found}/{total}프레임 | 처음 {first}번째");
        return 0;
    }
    if (arg == "--dump-frames" && i + 2 < args.Length)
    {
        // 기록 영상의 프레임을 모두 jpg로 꺼낸다(실전 판을 눈으로 확인할 때). 게임에 입력을 보내지 않는다.
        BundledFiles.Prepare();
        using var dumpVideo = File.OpenRead(Path.GetFullPath(args[++i]));
        string dumpDir = Directory.CreateDirectory(Path.GetFullPath(args[++i])).FullName;
        using var dumpCapture = new VideoCapture(dumpVideo, VideoCaptureAPIs.FFMPEG, Array.Empty<int>());
        using var dumpFrame = new Mat();
        using var dumpScreen = new RepairScreen();
        using var dumpHud = new HudReader();
        int dumped = 0;
        while (dumpCapture.Read(dumpFrame) && !dumpFrame.Empty())
        {
            // 프레임마다 판단 몇 가지를 같이 적는다: NPC 대화창, 수리 문구, 서버 확인 창, 입력칸 칸 수.
            Console.WriteLine($"{dumped:D3} | 대화창 {(dumpScreen.IsDialogPanelOpen(dumpFrame) ? "예" : "-")} | 수리 {dumpScreen.ReadDialog(dumpFrame)} | 서버확인창 {(dumpHud.HasSystemConfirmDialog(dumpFrame) ? "예" : "-")} | 입력칸 {PuzzleField.CountCells(dumpFrame)}칸");
            Cv2.ImWrite(Path.Combine(dumpDir, $"{dumped++:D3}.jpg"), dumpFrame);
        }
        Console.WriteLine($"프레임 {dumped}장을 {dumpDir}에 저장했습니다.");
        return 0;
    }
    if (arg == "--verify")
    {
        verify = true;
        continue;
    }
    if (arg == "--pilot")
    {
        pilot = true;
        continue;
    }
    if (arg == "--rehearse")
    {
        rehearse = true;
        continue;
    }
    if (arg == "--squirrel-study" && i + 1 < args.Length)
    {
        string studyPath = args[++i];
        int studyStep = i + 1 < args.Length && int.TryParse(args[i + 1], out int parsedStep) ? parsedStep : 1;
        if (studyStep != 1 || (i + 1 < args.Length && args[i + 1] == "1"))
            i++;
        BundledFiles.Prepare();
        return SquirrelStudy.Run(studyPath, Math.Max(1, studyStep));
    }
    if (arg == "--puzzle-bench" && i + 1 < args.Length)
    {
        BundledFiles.Prepare();
        return PuzzleBench.Run(args[++i]); // 기록 영상만 읽는다. 게임에 입력을 보내지 않는다.
    }
    if (arg == "--puzzle-label" && i + 1 < args.Length)
    {
        BundledFiles.Prepare();
        bool overwrite = i + 2 < args.Length && args[i + 2] == "--overwrite";
        return PuzzleLabel.Run(args[++i], overwrite); // 기록 영상만 읽는다. 게임에 입력을 보내지 않는다.
    }
    if (arg == "--puzzle-export" && i + 2 < args.Length)
    {
        BundledFiles.Prepare();
        return PuzzleLab.Export(args[i + 1], args.Skip(i + 2)); // 기록 영상만 읽는다. 게임에 입력을 보내지 않는다.
    }
    if (arg == "--puzzle-lab" && i + 1 < args.Length)
    {
        BundledFiles.Prepare();
        string labRoot = args[++i];
        string? labDump = i + 1 < args.Length ? args[++i] : null;
        return PuzzleLab.Run(labRoot, labDump); // 기록 영상만 읽는다. 게임에 입력을 보내지 않는다.
    }
    if (arg == "--squirrel-replay" && i + 1 < args.Length)
    {
        // 실전 다람쥐 녹화 한 판(봉황기록/다람쥐/<시각>)을 실전과 같은 규칙으로 다시 풀어 본다. 게임에 입력을 보내지 않는다.
        BundledFiles.Prepare();
        string folder = args[++i];
        int replayStep = i + 1 < args.Length && int.TryParse(args[i + 1], out int s) ? s : 1;
        double gap = double.TryParse(Environment.GetEnvironmentVariable("SQUIRREL_GAP"), out double g) ? g : 0.07;
        bool verbose = Environment.GetEnvironmentVariable("SQUIRREL_TRACE") == "1";
        foreach (var c in SquirrelStudy.ReplayRecording(folder, replayStep, verbose ? Console.WriteLine : null, gap))
            Console.WriteLine($"{c.Seconds:0.000}초 클릭 ({c.X},{c.Y}) {c.Detail}");
        return 0;
    }
    if (arg == "--frame-cost" && i + 1 < args.Length)
    {
        BundledFiles.Prepare();
        return FrameCost.Run(args[++i]); // 녹화 영상만 읽는다. 게임에 입력을 보내지 않는다.
    }
    if (arg == "--hangul-test")
        return Dubeolsik.SelfTest();
    if (arg == "--pump-test")
        return SquirrelFramePump.SelfTest();
    if (arg == "--capture-bench")
        return LiveRunner.CaptureBench(); // 게임 창을 읽기만 한다. 클릭이나 키 입력은 보내지 않는다.
    if (arg == "--where")
    {
        where = true;
        continue;
    }
    if (arg == "--live")
    {
        live = true;
        continue;
    }
    if (arg == "--snapshot")
    {
        snapshot = true;
        continue;
    }
    if (arg == "--dry-run")
    {
        dryRun = true;
        continue;
    }
    if (arg == "--screen")
    {
        screenOnly = true;
        continue;
    }
    if (arg == "--window" && i + 1 < args.Length)
    {
        windowTitle = args[++i];
        continue;
    }
    if (arg.StartsWith('-') || recording is not null)
    {
        Console.Error.WriteLine(usage);
        return 2;
    }
    recording = arg;
}

try
{
    BundledFiles.Prepare();

    if (snapshot)
        return LiveRunner.Snapshot();

    if (live)
        return LiveRunner.Run(new LiveOptions
        {
            DryRun = dryRun,
            Screen = screenOnly,
            WindowTitle = windowTitle,
            PurchaseQuantity = brickPurchaseQuantity
        });

    if (pilot)
        return RunPilot();

    if (where)
        return RunWhere();

    if (rehearse)
        return RunRehearsal();

    string path = Path.GetFullPath(recording ?? defaultRecording);
    if (!File.Exists(path))
        throw new FileNotFoundException($"영상 파일을 찾을 수 없습니다. {path}");

    using var video = File.OpenRead(path);
    using var capture = new VideoCapture(video, VideoCaptureAPIs.FFMPEG, Array.Empty<int>());
    if (!capture.IsOpened())
        throw new InvalidDataException($"영상을 열 수 없습니다. {path}");

    using var frame = new Mat();
    if (!capture.Read(frame) || frame.Empty())
        throw new InvalidDataException("영상에서 첫 프레임을 읽을 수 없습니다.");

    using var screen = new RepairScreen();
    using var puzzles = new CharacterPuzzleReader(Path.GetFileName(path));
    // 시험용: BONGHWANG_BG_COMPOSITE=1 이면 실전처럼 합성 판독을 뒤에서 돌리고, 프레임마다 0.17초 쉬어 실전 속도(약 0.2초 간격)를 흉내 낸다.
    bool backgroundTrial = Environment.GetEnvironmentVariable("BONGHWANG_BG_COMPOSITE") == "1";
    puzzles.BackgroundComposite = backgroundTrial;
    var counter = new RepairCounter(brickPurchaseQuantity);
    Console.WriteLine($"영상 {Path.GetFileName(path)} | 퀘스트 목표 {questTarget:N0}회 | 벽돌 구매 단위 {brickPurchaseQuantity}개");

    double fps = capture.Fps;
    int frameIndex = 0;
    string? lastEarlyAnswer = null;
    string? lastCommittedAnswer = null;
    do
    {
        double seconds = capture.Get(VideoCaptureProperties.PosMsec) / 1000;
        if (!double.IsFinite(seconds) || seconds < 0 || (seconds == 0 && frameIndex > 0))
        {
            if (!double.IsFinite(fps) || fps <= 0)
                throw new InvalidDataException("영상의 재생 시각과 프레임 속도를 읽을 수 없습니다.");
            seconds = frameIndex / fps;
        }

        var timestamp = TimeSpan.FromSeconds(seconds);
        if (backgroundTrial)
            Thread.Sleep(170);
        counter.Observe(screen, frame, timestamp);
        puzzles.Observe(frame, timestamp);
        if (puzzles.TryCurrentAnswer(timestamp, out string earlyAnswer, out string earlyDetail)
            && earlyAnswer != lastEarlyAnswer)
        {
            lastEarlyAnswer = earlyAnswer;
            Console.WriteLine($"문자 잠정 {earlyAnswer} | {timestamp:hh\\:mm\\:ss\\.fff} | {earlyDetail}");
        }
        if (puzzles.TryCommittedAnswer(timestamp, out string committedAnswer, out string committedDetail)
            && committedAnswer != lastCommittedAnswer)
        {
            lastCommittedAnswer = committedAnswer;
            Console.WriteLine($"문자 입력가능 {committedAnswer} | {timestamp:hh\\:mm\\:ss\\.fff} | {committedDetail}");
        }
        frameIndex++;
    }
    while (capture.Read(frame) && !frame.Empty());

    counter.Complete();
    puzzles.Complete();
    Console.WriteLine($"집계 벽돌 {counter.Consumed}개 소모 | 확인 보류 {counter.Uncertain}건 | 재구매 시점 {counter.Refills}회 | 분석 {frameIndex:N0}프레임");
    return verify ? CompareReadings(puzzles.Readings) : 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error);
    if (noArgs && !Console.IsInputRedirected)
    {
        Console.WriteLine("종료하려면 Enter 키를 누르세요...");
        Console.ReadLine();
    }
    return 1;
}

static int RunWhere()
{
    if (OperatingSystem.IsWindows())
        return LiveRunner.WhereWindows();
    if (!OperatingSystem.IsMacOS())
    {
        Console.WriteLine("클릭 좌표 확인은 맥과 Windows에서만 합니다.");
        return 0;
    }
    if (!MacBridge.ClickPlaceSelfTest())
    {
        Console.WriteLine("실패 화면 밖 창 좌표를 화면 안 좌표보다 골랐습니다.");
        return 4;
    }
    Console.WriteLine("좌표 선택 검증 통과 | 화면 밖 (-941,-485) 대신 화면 안 (6,64)");

    nint window = MacBridge.Find("MapleStory Worlds");
    if (window == 0)
    {
        Console.WriteLine("실패 게임 창을 찾지 못했습니다.");
        return 4;
    }
    string described = MacBridge.Describe(window);
    Console.WriteLine("게임 창 " + described);
    if (described.Contains("(-", StringComparison.Ordinal))
    {
        Console.WriteLine("실패 게임 창이 화면 밖 좌표로 남아 있습니다.");
        return 4;
    }
    using var frame = new OpenCvSharp.Mat();
    if (!MacBridge.Capture(window, frame))
    {
        Console.WriteLine("실패 게임 창을 캡처하지 못했습니다.");
        return 4;
    }
    if (!MacBridge.TryMapPoint(window, 851, 461, out double screenX, out double screenY))
    {
        Console.WriteLine("실패 다람쥐 클릭 좌표가 화면 밖에 있습니다.");
        return 4;
    }
    Console.WriteLine($"다람쥐 예시 (851,461) -> 화면 ({screenX:0},{screenY:0})");
    return 0;
}

static int RunRehearsal()
{
    Console.WriteLine("미니게임 리허설 | 다람쥐 영상, 실전 정지화면, 문자 허풍선 영상");
    var failures = new List<string>();
    if (OperatingSystem.IsMacOS() && !MacBridge.ClickPlaceSelfTest())
        failures.Add("화면 밖 창 좌표를 화면 안 좌표보다 골랐습니다.");
    SquirrelTracker.Check(failures);
    ConsonantShape.Check(failures);
    failures.AddRange(RehearseCharacters("public/허풍선영상.mp4"));
    failures.AddRange(RehearseCharacters("public/허풍선영상2.mp4"));
    failures.AddRange(RehearseCharacters("public/만리장성수리.mp4"));
    foreach (string failure in failures)
        Console.WriteLine("실패 " + failure);
    if (failures.Count == 0)
        Console.WriteLine("미니게임 리허설 통과");
    return failures.Count == 0 ? 0 : 4;
}

static List<string> RehearseCharacters(string recording)
{
    string path = Path.GetFullPath(recording);
    if (!File.Exists(path))
        return [$"{recording} 없음"];

    using var video = File.OpenRead(path);
    using var capture = new VideoCapture(video, VideoCaptureAPIs.FFMPEG, []);
    using var frame = new Mat();
    if (!capture.IsOpened())
        return [$"{recording} 을 열 수 없음"];

    using var puzzles = new CharacterPuzzleReader(Path.GetFileName(path));
    double fps = capture.Fps;
    int index = 0;
    bool opened = false;
    string? lastAnswer = null;
    while (capture.Read(frame) && !frame.Empty())
    {
        double seconds = capture.Get(VideoCaptureProperties.PosMsec) / 1000;
        if (!double.IsFinite(seconds) || seconds < 0 || (seconds == 0 && index > 0))
            seconds = fps > 1 ? index / fps : index / 30.0;
        var time = TimeSpan.FromSeconds(seconds);
        puzzles.Observe(frame, time);
        if (puzzles.IsOpen)
            opened = true;
        if (puzzles.TryCommittedAnswer(time, out string answer, out string detail) && answer != lastAnswer)
        {
            lastAnswer = answer;
            Console.WriteLine($"문자 {Path.GetFileName(path)} | {time:hh\\:mm\\:ss\\.fff} | {answer} | {detail}");
        }
        index++;
    }
    puzzles.Complete();
    Console.WriteLine($"문자 {Path.GetFileName(path)} | 열림={opened} | 판독 {puzzles.Readings.Count}건");
    foreach (CharacterReading reading in puzzles.Readings)
        Console.WriteLine($"문자 결과 {reading.FileName} | {reading.Attempt}회차 | {reading.Candidate}");

    if (Path.GetFileName(path) == "만리장성수리.mp4")
        return opened ? ["걷는 성벽 영상을 문자 허풍선으로 열었습니다."] : [];

    var failures = new List<string>();
    if (!opened)
        failures.Add($"{Path.GetFileName(path)} 문자 허풍선을 열지 못했습니다.");
    int compared = CompareReadings(puzzles.Readings);
    if (compared != 0)
        failures.Add($"{Path.GetFileName(path)} 문자 판독이 기록된 정답과 다릅니다.");
    return failures;
}

static int RunPilot()
{
    Console.WriteLine("조종 리허설 | 만리장성 순찰, 벽돌 구매 이동, 풍신보");
    List<string> failures = FieldRehearsal.Run();
    using var hud = new HudReader();
    failures.AddRange(ExpectPlace(hud, "public/벽돌구매.mp4", TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(8),
        WallAtlas.Guknae, 108, "국내성 다리 부근"));
    failures.AddRange(ExpectPlace(hud, "public/벽돌구매.mp4", TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(18),
        WallAtlas.Smith, 9, "털보네대장간"));
    failures.AddRange(ExpectPlace(hud, "public/만리장성수리.mp4", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4),
        WallAtlas.Jangan, null, "장안성"));
    failures.AddRange(ExpectPlace(hud, "public/만리장성수리.mp4", TimeSpan.FromSeconds(12.5), TimeSpan.FromSeconds(17),
        WallAtlas.Wall3, null, "만리장성3", true));
    if (hud.SupportedWalls.Count != 4)
        failures.Add($"만리장성 1~4 템플릿이 모두 필요합니다. 현재: {string.Join(", ", hud.SupportedWalls)}");
    failures.AddRange(ExpectWorldMap(hud, "public/만리장성수리.mp4", TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(10.5)));
    failures.AddRange(ExpectSmithyDialogs(hud, "public/벽돌구매.mp4", TimeSpan.FromSeconds(13), TimeSpan.FromSeconds(18.5)));
    failures.AddRange(ExpectServerDialogs(hud));
    failures.AddRange(ExpectPuzzleNpcDialog(hud));
    failures.AddRange(ExpectTransitionSequence(hud, "public/MapleStory Worlds-신바람_ 봉황 2026-11-26 21-44-05.mp4",
        [WallAtlas.Wall3, WallAtlas.Wall4, WallAtlas.Wall3], "만리장성 3↔4"));
    failures.AddRange(ExpectTransitionSequence(hud, "public/MapleStory Worlds-신바람_ 봉황 2026-11-26 21-44-26.mp4",
        [WallAtlas.Wall3, WallAtlas.Wall2, WallAtlas.Wall3], "만리장성 3↔2"));
    failures.AddRange(ExpectTransitionSequence(hud, "public/MapleStory Worlds-신바람_ 봉황 2026-11-26 21-45-01.mp4",
        [WallAtlas.Wall2, WallAtlas.Wall1, WallAtlas.Wall2], "만리장성 2↔1"));
    foreach (string failure in failures)
        Console.WriteLine("실패 " + failure);
    if (failures.Count == 0)
        Console.WriteLine("리허설 통과 | 성문 이탈 없음 | 만리장성 1~4 맵 이동 | 풍신보 1초 | 비서 U 다음 M | 다리 경로 | 화면 좌표 | 지역지도 | 대장간 구매");
    return failures.Count == 0 ? 0 : 4;
}

static List<string> ExpectTransitionSequence(HudReader hud, string recording, string[] expectedSequence, string label)
{
    string path = Path.GetFullPath(recording);
    if (!File.Exists(path))
        return [$"{label} 영상 없음"];

    using var video = File.OpenRead(path);
    using var capture = new VideoCapture(video, VideoCaptureAPIs.FFMPEG, Array.Empty<int>());
    using var frame = new Mat();
    using var screen = new RepairScreen();
    var observed = new List<string>();
    var coordsSeen = new HashSet<string>(StringComparer.Ordinal);
    bool falseWorldMap = false;
    bool falseAbsent = false;
    bool falseReturnConfirm = false;
    bool falseUnknownDialog = false;

    while (capture.Read(frame) && !frame.Empty())
    {
        if (hud.IsWorldMap(frame))
            falseWorldMap = true;
        if (hud.IsReturnConfirmDialog(frame))
            falseReturnConfirm = true;
        if (screen.IsDialogPanelOpen(frame) || hud.HasCenterParchmentDialog(frame))
            falseUnknownDialog = true;
        if (screen.ReadStock(frame) == BrickStock.Absent)
            falseAbsent = true;
        hud.Read(frame, out string? map, out int? x, out int? y);
        if (map is not null && x is not null && y is not null)
            coordsSeen.Add(map);
        if (map is not null && (observed.Count == 0 || observed[^1] != map))
            observed.Add(map);
    }

    var failures = new List<string>();
    if (!observed.SequenceEqual(expectedSequence))
        failures.Add($"{label} 전환 순서 불일치: 기대 [{string.Join("→", expectedSequence)}], 실제 [{string.Join("→", observed)}]");
    foreach (string expected in expectedSequence.Distinct())
    {
        if (!coordsSeen.Contains(expected))
            failures.Add($"{label} 좌표 판독 누락: {expected}");
    }
    if (falseWorldMap)
        failures.Add($"{label} 영상에서 지역지도 오검출 발생");
    if (falseReturnConfirm)
        failures.Add($"{label} 영상에서 귀환 확인창 오검출 발생");
    if (falseUnknownDialog)
        failures.Add($"{label} 영상에서 미확인 대화창 오검출 발생");
    if (falseAbsent)
        failures.Add($"{label} 영상에서 벽돌 없음(Absent) 오검출 발생");
    if (failures.Count == 0)
        Console.WriteLine($"화면 {label} | 전환 {string.Join("→", observed)} | 오검출 없음");
    return failures;
}

static List<string> ExpectWorldMap(HudReader hud, string recording, TimeSpan from, TimeSpan to)
{
    string path = Path.GetFullPath(recording);
    if (!File.Exists(path))
        return ["지역지도 영상 없음"];

    using var video = File.OpenRead(path);
    using var capture = new VideoCapture(video, VideoCaptureAPIs.FFMPEG, Array.Empty<int>());
    using var frame = new Mat();
    double fps = capture.Fps;
    int frameIndex = 0;
    while (capture.Read(frame) && !frame.Empty())
    {
        double seconds = capture.Get(VideoCaptureProperties.PosMsec) / 1000;
        if (!double.IsFinite(seconds) || seconds < 0 || (seconds == 0 && frameIndex > 0))
            seconds = fps > 0 ? frameIndex / fps : 0;
        frameIndex++;
        if (seconds < from.TotalSeconds)
            continue;
        if (seconds > to.TotalSeconds)
            break;
        if (hud.IsWorldMap(frame))
        {
            Console.WriteLine($"화면 지역지도 | {seconds:0.0}초");
            return [];
        }
    }
    return ["지역지도 화면을 판별하지 못했습니다."];
}

// 12/12 04:02 메인 PC: 허풍선 위에 NPC 대화창(수리 문구 아님)이 떠 키보드를 잡았다. 대화창으로 알아봐야 하고(수리 문구·서버 창은 아님),
// 대화창 없는 같은 판 화면은 대화창으로 보면 안 된다.
static List<string> ExpectPuzzleNpcDialog(HudReader hud)
{
    var failures = new List<string>();
    using var screen = new RepairScreen();
    using (Mat covered = Cv2.ImRead(Path.GetFullPath("Verification/puzzle-npc-dialog-1212.jpg"), ImreadModes.Color))
    {
        if (covered.Empty())
            failures.Add("허풍선 위 NPC 대화창 정지화면 없음");
        else
        {
            if (!screen.IsDialogPanelOpen(covered))
                failures.Add("허풍선 위 NPC 대화창을 대화창으로 알아보지 못합니다.");
            if (screen.ReadDialog(covered) != RepairDialog.None)
                failures.Add("허풍선 위 NPC 대화창을 수리 문구로 잘못 읽습니다.");
            if (hud.HasSystemConfirmDialog(covered))
                failures.Add("허풍선 위 NPC 대화창을 서버 확인 창으로 잘못 봅니다.");
        }
    }
    using (Mat clear = Cv2.ImRead(Path.GetFullPath("Verification/puzzle-no-dialog-1212.jpg"), ImreadModes.Color))
    {
        if (clear.Empty())
            failures.Add("대화창 없는 허풍선 정지화면 없음");
        else if (screen.IsDialogPanelOpen(clear))
            failures.Add("대화창이 없는 허풍선 화면을 대화창으로 잘못 봅니다.");
    }
    Console.WriteLine($"허풍선 위 NPC 대화창 | {(failures.Count == 0 ? "통과" : "실패")}");
    return failures;
}

// 서버 연결 확인 창(재접속 묻기, 연결 중)은 바닥 색과 상관없이 찾아야 하고, 평소 화면·수리·구매·허풍선 화면에서는 아니어야 한다.
// 12/9 01:35: 푸른 돌바닥(만리장성2)에서 창을 놓쳐 Enter로 재접속 OK를 눌렀다.
static List<string> ExpectServerDialogs(HudReader hud)
{
    var failures = new List<string>();
    string[] positives =
    [
        "Verification/server-dialog-reconnect-blue-floor.jpg",
        "Verification/server-dialog-connecting.jpg",
        "Verification/server-dialog-reconnect-1208.png",
    ];
    foreach (string still in positives)
    {
        using Mat image = Cv2.ImRead(Path.GetFullPath(still), ImreadModes.Color);
        if (image.Empty())
            failures.Add("서버 확인 창 정지화면 없음 " + still);
        else if (!hud.HasSystemConfirmDialog(image))
            failures.Add("서버 확인 창을 찾지 못했습니다 " + still);
        else if (!hud.HasSystemConfirmDialog(image, squirrelBoard: true))
            failures.Add("다람쥐 판 위로 뜬 서버 확인 창을 글귀로 찾지 못합니다 " + still);
    }

    // 12/12 서브 PC: 강물이 흐르는 다람쥐 배경을 확인 창으로 잘못 봐서 판 도중에 멈췄다. 다람쥐 판 화면은 확인 창이 아니어야 한다.
    string[] squirrelBoards = ["Verification/squirrel-river-floor.png", "Verification/squirrel-sand-floor.png", "Verification/squirrel-dirt-floor.png"];
    using (var squirrelCheck = new SquirrelTracker())
    {
        foreach (string still in squirrelBoards)
        {
            using Mat image = Cv2.ImRead(Path.GetFullPath(still), ImreadModes.Color);
            if (image.Empty())
                failures.Add("다람쥐 판 정지화면 없음 " + still);
            else if (!squirrelCheck.ShowsPrompt(image))
                failures.Add("다람쥐 판을 알아보지 못했습니다 " + still);
            else if (hud.HasSystemConfirmDialog(image, squirrelBoard: true))
                failures.Add("다람쥐 판을 서버 확인 창으로 잘못 봤습니다 " + still);
        }
    }

    int checkedFrames = 0;
    foreach (string recording in new[] { "public/만리장성수리.mp4", "public/벽돌구매.mp4", "public/허풍선영상.mp4", "public/허풍선영상2.mp4" })
    {
        string path = Path.GetFullPath(recording);
        if (!File.Exists(path))
            continue;
        using var video = File.OpenRead(path);
        using var capture = new VideoCapture(video, VideoCaptureAPIs.FFMPEG, Array.Empty<int>());
        using var frame = new Mat();
        int index = 0;
        while (capture.Read(frame) && !frame.Empty())
        {
            if (index++ % 10 != 0)
                continue;
            checkedFrames++;
            if (hud.HasServerDialogText(frame))
            {
                failures.Add($"서버 확인 창이 없는 {Path.GetFileName(path)} {index}번째 프레임에서 창을 찾았다고 봤습니다.");
                break;
            }
        }
    }
    Console.WriteLine($"화면 서버 확인 창 | 정지화면 {positives.Length}장 찾음 | 영상 {checkedFrames}프레임 오검출 {(failures.Count == 0 ? "없음" : "있음")}");
    return failures;
}

static List<string> ExpectSmithyDialogs(HudReader hud, string recording, TimeSpan from, TimeSpan to)
{
    string path = Path.GetFullPath(recording);
    if (!File.Exists(path))
        return ["대장간 영상 없음"];

    using var video = File.OpenRead(path);
    using var capture = new VideoCapture(video, VideoCaptureAPIs.FFMPEG, Array.Empty<int>());
    using var frame = new Mat();
    var seen = new HashSet<SmithyDialogState>();
    double fps = capture.Fps;
    int frameIndex = 0;
    while (capture.Read(frame) && !frame.Empty())
    {
        double seconds = capture.Get(VideoCaptureProperties.PosMsec) / 1000;
        if (!double.IsFinite(seconds) || seconds < 0 || (seconds == 0 && frameIndex > 0))
            seconds = fps > 0 ? frameIndex / fps : 0;
        frameIndex++;
        if (seconds < from.TotalSeconds)
            continue;
        if (seconds > to.TotalSeconds)
            break;
        seen.Add(hud.ReadSmithyDialog(frame));
    }

    var missing = new List<string>();
    foreach (SmithyDialogState state in new[] { SmithyDialogState.MainMenu, SmithyDialogState.ItemList, SmithyDialogState.QuantityPrompt })
    {
        if (!seen.Contains(state))
            missing.Add($"대장간 대화창 {state} 미검출");
    }
    if (missing.Count == 0)
        Console.WriteLine("화면 대장간 대화 | MainMenu, ItemList, QuantityPrompt 확인");
    return missing;
}

static List<string> ExpectPlace(HudReader hud, string recording, TimeSpan from, TimeSpan to, string map, int? y, string label, bool requireCoordinate = false)
{
    string path = Path.GetFullPath(recording);
    if (!File.Exists(path))
        return [$"{label} 영상 없음"];

    using var video = File.OpenRead(path);
    using var capture = new VideoCapture(video, VideoCaptureAPIs.FFMPEG, Array.Empty<int>());
    using var frame = new Mat();
    bool found = false;
    string? saw = null;
    double fps = capture.Fps;
    int frameIndex = 0;
    while (capture.Read(frame) && !frame.Empty())
    {
        double seconds = capture.Get(VideoCaptureProperties.PosMsec) / 1000;
        if (!double.IsFinite(seconds) || seconds < 0 || (seconds == 0 && frameIndex > 0))
            seconds = fps > 0 ? frameIndex / fps : 0;
        frameIndex++;
        if (seconds < from.TotalSeconds)
            continue;
        if (seconds > to.TotalSeconds)
            break;
        hud.Read(frame, out string? readMap, out int? x, out int? readY);
        saw = $"{readMap ?? "지도없음"} {(x is int px && readY is int py ? $"{px},{py}" : "좌표없음")}";
        if (readMap == map && (y is null || readY == y) && (!requireCoordinate || x is not null))
        {
            found = true;
            Console.WriteLine($"화면 {label} | {saw} | {seconds:0.0}초");
            break;
        }
    }
    return found ? [] : [$"{label} 화면을 읽지 못했습니다. 마지막 {saw}"];
}

static int CompareReadings(IReadOnlyList<CharacterReading> readings)
{
    string answerPath = Path.Combine(Directory.GetCurrentDirectory(), "Verification", "character-answers.txt");
    var expected = new Dictionary<string, string>(StringComparer.Ordinal);
    if (File.Exists(answerPath))
    {
        foreach (string line in File.ReadLines(answerPath))
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                continue;
            string[] parts = trimmed.Split('\t', 2);
            if (parts.Length == 2)
                expected[parts[0]] = parts[1];
        }
    }

    if (readings.Count == 0)
    {
        Console.WriteLine("검증 문자 문제 없음");
        return 0;
    }

    int status = 0;
    foreach (CharacterReading reading in readings)
    {
        if (!expected.TryGetValue(reading.FileName, out string? answer))
        {
            Console.WriteLine($"검증 {reading.FileName} | 정답 기록 없음");
            status = 3;
            continue;
        }

        bool matched = reading.Candidate == answer;
        Console.WriteLine($"검증 {reading.FileName} | {reading.Attempt}회차 | 정답 {answer} | 판독 {reading.Candidate} | {(matched ? "일치" : "불일치")}");
        if (!matched)
            status = 3;
    }
    return status;
}
