using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using OpenCvSharp;

enum PuzzleAfterOk
{
    Closed,
    Cleared,
    Ignored,
    Unknown
}

enum PuzzleSend
{
    Sent,
    TypeFailed,
    NotAccepted,
    Retried
}

enum HotkeyEvent
{
    None,
    Started,
    Paused,
    Exit
}

sealed class HotkeyState
{
    private bool prevF11;
    private bool prevEnd;

    public bool Running { get; private set; }
    public bool ExitRequested { get; private set; }

    public HotkeyEvent Update(bool f11Down, bool endDown)
    {
        bool f11Edge = f11Down && !prevF11;
        bool endEdge = endDown && !prevEnd;
        prevF11 = f11Down;
        prevEnd = endDown;

        if (endEdge)
        {
            ExitRequested = true;
            Running = false;
            return HotkeyEvent.Exit;
        }

        if (f11Edge)
        {
            Running = !Running;
            return Running ? HotkeyEvent.Started : HotkeyEvent.Paused;
        }

        return HotkeyEvent.None;
    }

    public HotkeyEvent TriggerF11()
    {
        Running = !Running;
        return Running ? HotkeyEvent.Started : HotkeyEvent.Paused;
    }

    public HotkeyEvent TriggerExit()
    {
        ExitRequested = true;
        Running = false;
        return HotkeyEvent.Exit;
    }

    public void ForcePause() => Running = false;
}

sealed class HotkeyWatcher : IDisposable
{
    private const int VkEnd = 0x77; // F8. END는 게임 스킬 키라서 누르면 프로그램이 꺼져 버렸다.
    private const int VkF11 = 0x7A;
    private readonly Func<int, short> pollKey;
    private readonly CancellationTokenSource stopCts = new();
    private readonly Thread thread;
    private int pendingF11;
    private int pendingEnd;

    public HotkeyWatcher(Func<int, short> pollKey)
    {
        this.pollKey = pollKey;
        // Drain any stale key-tap latch accumulated before starting the watcher.
        _ = pollKey(VkF11);
        _ = pollKey(VkEnd);
        thread = new Thread(WatchLoop)
        {
            IsBackground = true,
            Name = "HotkeyWatcher"
        };
        thread.Start();
    }

    public bool HasPending =>
        Volatile.Read(ref pendingEnd) != 0 || Volatile.Read(ref pendingF11) != 0;

    public HotkeyEvent Poll(HotkeyState state)
    {
        if (Interlocked.Exchange(ref pendingEnd, 0) != 0)
            return state.TriggerExit();
        if (Interlocked.Exchange(ref pendingF11, 0) != 0)
            return state.TriggerF11();
        return HotkeyEvent.None;
    }

    public void SleepInterruptible(int totalMs, CancellationToken token)
    {
        int remaining = totalMs;
        while (remaining > 0 && !token.IsCancellationRequested && !HasPending)
        {
            int slice = Math.Min(remaining, 15);
            Thread.Sleep(slice);
            remaining -= slice;
        }
    }

    private void WatchLoop()
    {
        bool prevF11 = (pollKey(VkF11) & 0x8000) != 0;
        bool prevEnd = (pollKey(VkEnd) & 0x8000) != 0;
        long lastF11Ms = 0;
        long lastEndMs = 0;

        while (!stopCts.IsCancellationRequested)
        {
            short sF11 = pollKey(VkF11);
            short sEnd = pollKey(VkEnd);
            bool f11Down = (sF11 & 0x8000) != 0;
            bool f11Tapped = (sF11 & 0x0001) != 0;
            bool endDown = (sEnd & 0x8000) != 0;
            bool endTapped = (sEnd & 0x0001) != 0;
            long nowMs = Environment.TickCount64;

            if (((f11Down && !prevF11) || (!prevF11 && f11Tapped)) && nowMs - lastF11Ms >= 250)
            {
                lastF11Ms = nowMs;
                Interlocked.Exchange(ref pendingF11, 1);
            }
            if (((endDown && !prevEnd) || (!prevEnd && endTapped)) && nowMs - lastEndMs >= 250)
            {
                lastEndMs = nowMs;
                Interlocked.Exchange(ref pendingEnd, 1);
            }

            prevF11 = f11Down;
            prevEnd = endDown;
            Thread.Sleep(15);
        }
    }

    public void Dispose()
    {
        stopCts.Cancel();
        if (thread.IsAlive)
            thread.Join(200);
        stopCts.Dispose();
    }
}

sealed class LiveOptions
{
    public bool DryRun { get; init; }
    public bool Screen { get; init; }
    public string? WindowTitle { get; init; }
    public int PurchaseQuantity { get; init; } = 100;
}

static class LiveRunner
{
    private const int VkEnd = 0x77; // F8
    private const int VkF11 = 0x7A;
    private static readonly string[] DefaultWindowKeywords = ["MapleStory Worlds", "신바람", "봉황", "바람"];

    public static int Run(LiveOptions options)
    {
        WinBridge.EnableDpiAwareness();
        RunData.Prepare();

        using var log = new LiveLogger(RunData.LogPath);
        using var keepAwake = KeepAwake.Start(options.DryRun ? _ => { } : log.Write);
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        using var screen = new RepairScreen();
        using var hud = new HudReader();
        using var puzzles = new CharacterPuzzleReader("live");
        // 합성 판독을 뒤에서 돌려 판독 중에도 화면을 계속 모은다(15초 판 세 번 넣기, CharacterPuzzleReader.BackgroundComposite).
        puzzles.BackgroundComposite = true;
        puzzles.WarmUp();
        var puzzleTimer = new PuzzleTimer();
        // 판의 남은시간으로 넣을 때를 정한다(15초 판 대응).
        var puzzleClock = new PuzzleClock();
        using var squirrelRecorder = new SquirrelRecorder();
        using var squirrels = new SquirrelTracker();
        var vision = new WallVision();
        var counter = new RepairCounter(options.PurchaseQuantity);
        var pilot = new FieldPilot(new Random(), hud.SupportedWalls, options.PurchaseQuantity);
        var hotkey = new HotkeyState();
        using var hotkeyWatcher = new HotkeyWatcher(OperatingSystem.IsWindows() ? GetAsyncKeyState : MacBridge.KeyState);
        var clock = Stopwatch.StartNew();

        using var raw = new Mat();
        using var frame = new Mat();

        nint targetWindow = 0;
        WindowCapturer? capturer = null;
        // 다람쥐 판 동안만 캡처를 별도 스레드에서 미리 한다(SquirrelFramePump.cs, 맥·Windows).
        SquirrelFramePump? framePump = null;
        int squirrelFastFramesForStats = 0;
        TimeSpan lastLoopNow = TimeSpan.MinValue;
        string PumpStats(TimeSpan at) => framePump is null
            ? $"미리캡처 없음 | 빠른 판독 {squirrelFastFramesForStats}프레임"
            : $"미리캡처 {framePump.Captured}장 평균 캡처 {(framePump.Captured > 0 ? framePump.CaptureMs / framePump.Captured : 0):0}ms 버림 {framePump.Dropped} 실패 {framePump.Failed} | 판 열린 뒤 {(at - squirrels.OpenedAt).TotalSeconds:0.0}초 빠른 판독 {squirrelFastFramesForStats}프레임";
        FieldInput? input = null;
        string? lastReason = null;
        FieldKey? lastHold = null;
        string? lastLoggedMap = null;
        TimeSpan lastHeartbeatAt = TimeSpan.MinValue;
        TimeSpan lastCaptureFailAt = TimeSpan.MinValue;
        string? lastKnownMap = null;
        int? lastKnownX = null;
        int? lastKnownY = null;
        TimeSpan lastKnownAt = TimeSpan.MinValue;
        TimeSpan unknownDialogSince = TimeSpan.MinValue;
        TimeSpan npcPanelSince = TimeSpan.MinValue;
        // 봇이 스스로 멈춘 상태인지(사용자가 F11로 멈춘 것과 구분). 스스로 멈춘 동안에도 허풍선·다람쥐는 계속 본다.
        bool autoPaused = false;
        // 서버 연결 확인 창이나 0초에 멈춘 판으로 멈췄으면 자동 재개하지 않는다. 사용자가 F11을 눌러야 풀린다.
        // 12/8 22:41: 끊김 창 뒤에 남은 판을 보고 자동 재개와 멈춤을 3분 넘게 되풀이했고, 22:44:37에는 '가가가가가가'를 넣었다.
        bool disconnectPaused = false;
        // 보기 모드(드라이런)는 사람이 직접 플레이하며 관측만 한다. 팝업·끊김 창마다 멈추면 그 뒤 판을 놓치므로(12/10 20:49)
        // 자동 일시정지 대신 기록만 남기고 계속 본다. 같은 이유는 30초에 한 번만 적는다.
        var watchNotes = new Dictionary<string, TimeSpan>();
        bool KeepWatching(TimeSpan at, string why)
        {
            if (!options.DryRun)
                return false;
            if (!watchNotes.TryGetValue(why, out TimeSpan last) || at - last >= TimeSpan.FromSeconds(30))
            {
                watchNotes[why] = at;
                log.Write($"[{at:hh\\:mm\\:ss}] [보기 모드] {why} 멈추지 않고 계속 관측합니다.");
            }
            return true;
        }
        TimeSpan pausedWatchAt = TimeSpan.MinValue;
        // 멈춘 시각. 재개할 때 3초 넘게 멈춰 있었으면 미니게임 기록·판 시계·다람쥐 판 상태를 새로 시작한다.
        TimeSpan pausedSince = TimeSpan.MinValue;
        // 멈출 때 미니게임 판이 열려 있었는지. 열려 있던 판은 짧은 멈춤 뒤 그대로 이어서 처리한다(판 시계를 지우지 않는다).
        bool pausedWithPuzzle = false;
        bool pausedWithSquirrel = false;
        // 자동 재개: 다음 바퀴에서 F11 시작과 똑같이 처리한다(재개 처리를 건너뛰면 멈춘 시각·기록이 남는다).
        bool autoResumeRequested = false;
        // 허풍선 경계(PuzzleGuard.cs): 10분 안에 새 허풍선 판이 4번 이상이면, 판이 끝난 뒤 국내성비서로 국내성에 가서 멈추고 소리로 알린다.
        var puzzleGuard = new PuzzleGuard();
        bool puzzleGuardPending = false;
        bool puzzleGuardPaused = false;
        TimeSpan puzzleGuardStartedAt = TimeSpan.MinValue;
        TimeSpan puzzleGuardAlarmAt = TimeSpan.MinValue;
        int puzzleGuardAlarms = 0;
        // 붙여넣기(Cmd+V)가 칸에 안 들어간 연속 횟수. 2번이면 이번 실행에서는 두벌식 치기만 쓴다.
        int pasteMisses = 0;
        bool pasteOff = false;
        TimeSpan systemConfirmSince = TimeSpan.MinValue;
        TimeSpan townEmptySince = TimeSpan.MinValue;
        TimeSpan overlayPopupSince = TimeSpan.MinValue;
        TimeSpan hudLostSince = TimeSpan.MinValue;
        TimeSpan dialogFreezeSince = TimeSpan.MinValue;
        string? dialogFreezeMap = null;
        int dialogFreezeX = -1;
        int dialogFreezeY = -1;
        TimeSpan squirrelWaitSince = TimeSpan.MinValue;
        TimeSpan squirrelAlarmSince = TimeSpan.MinValue;
        bool squirrelCovered = false;
        TimeSpan squirrelLastClickAt = TimeSpan.MinValue;
        int squirrelLastX = 0;
        int squirrelLastY = 0;
        int squirrelRetryClicks = 0;
        TimeSpan squirrelFullAt = TimeSpan.MinValue;
        int squirrelFastFrames = 0;
        // 클릭이 맞았는지는 로그에 남지 않는다. 클릭 뒤 화면을 정해진 때에 저장해 판 결과를 눈으로 확인한다.
        TimeSpan squirrelClickAt = TimeSpan.MinValue;
        int squirrelAfterShot = 0;
        string? lastSquirrelStatus = null;
        bool loggedCaptureSize = false;
        bool warnedFocus = false;
        bool wasInBuy = false;
        bool puzzleFocusLogged = false;
        bool puzzleRepairLogged = false;
        TimeSpan puzzleRepairHold = TimeSpan.Zero;
        TimeSpan puzzleRepairSince = TimeSpan.MinValue;
        string? puzzleDeliverAnswer = null;
        TimeSpan puzzleDeliverAt = TimeSpan.MinValue;
        PuzzleSend puzzleDeliverResult = PuzzleSend.Sent;
        TimeSpan puzzleRestartCheckAt = TimeSpan.MinValue;
        // 허풍선 판 전체 시계. 게임의 60초는 판 전체 기준이고(00:12 판: 1회차 남은시간 49초 → 2회차 30초대), 수리 창이 떠 있어도 멈추지 않는다.
        TimeSpan puzzleEpisodeStart = TimeSpan.MinValue;
        TimeSpan puzzleObserveErrorAt = TimeSpan.MinValue;
        bool puzzleOcrErrorLogged = false;
        int puzzleDeliverAttempt = -1;
        int puzzleDeliverSends = 0;
        // 보기 모드에서만: 사람이 허풍선 답을 직접 치므로, 판 기록 중에 친 키로 정답을 남긴다.
        using var puzzleKeys = options.DryRun && OperatingSystem.IsWindows() ? new PuzzleKeyRecorder() : null;
        using var puzzleArchive = new PuzzleArchive(RunData.PuzzleRoot, puzzleKeys);

        log.Write("==================================================");
        log.Write("  봉황 만리장성 자동 진행");
        log.Write($"  모드: {(options.DryRun ? "드라이런(입력 안 함)" : "실제 입력")} | 벽돌 구매 단위: {options.PurchaseQuantity}개");
        if (puzzleKeys is not null)
            log.Write("  허풍선 기록 중에만 직접 친 키를 모아 정답으로 남깁니다(keys.json). 그 밖의 키는 기록하지 않습니다.");
        log.Write($"  기록 폴더: {RunData.Root}");
        log.Write($"  PC 이름: {Environment.MachineName} (여러 PC의 기록을 합칠 때 구분용)");
        log.Write($"  로그 파일: {log.LogPath}");
        log.Write("  F11 : 시작 / 일시정지");
        log.Write(OperatingSystem.IsMacOS()
            ? "  F8  : 즉시 종료 (맥북은 Fn+F8)"
            : "  F8  : 즉시 종료 (END는 게임 스킬 키라 쓰지 않음)");
        log.Write("  허풍선이 뜨면 알람 없이 바로 풉니다. 회차마다 여섯 글자가 안정되면 바로, 15초까지 안 안정되면 그때의 답을 넣습니다. 멈추지 않고 결과가 날 때까지 계속 넣습니다.");
        log.Write("  다람쥐 야바위가 나오면 도토리 다람쥐를 따라가다가 멈추면 클릭합니다.");
        log.Write("  로그와 허풍선 영상은 exe 옆 봉황기록 폴더에 쌓입니다. 폴더를 통째로 보내면 됩니다.");
        log.Write("==================================================");
        log.Write(MotherboardBeep.Probe());
        log.Write(AlertSound.DescribeOutput());
        log.Write("[대기 중] 게임 창을 띄운 뒤 F11 키를 눌러 시작하세요.");

        using var checkRaw = new Mat();
        using var checkFrame = new Mat();

        // 입력칸 칸 수를 새로 캡처해 센다. 0.08초와 0.2초쯤에 보고 같으면 그 값, 다르면 0.25초 더 기다린 값을 쓴다.
        // (12/9: 예전 0.15/0.35초. 제출 한 번이 3초라 15초 판에 두 번밖에 못 넣어 줄였다. 두 번 본 값이 다르면 더 기다리는 안전장치는 그대로.)
        int ReadPuzzleCells(out Mat? shot)
        {
            Mat? last = null;
            int Read()
            {
                if (capturer is null || !capturer.TryCapture(checkRaw) || checkRaw.Empty())
                    return -1;
                Mat placed = PlaceFrame(checkRaw, checkFrame);
                last = placed;
                return PuzzleField.CountCells(placed);
            }
            Thread.Sleep(80);
            int first = Read();
            Thread.Sleep(120);
            int second = Read();
            int result = second;
            if (first != second)
            {
                Thread.Sleep(250);
                result = Read();
            }
            shot = last;
            return result;
        }

        void SavePuzzleFieldShot(Mat? shot, string tag)
        {
            if (shot is null || shot.Empty())
                return;
            try
            {
                string dir = Path.Combine(RunData.Root, "허풍선");
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, $"입력칸-{DateTime.Now:yyyyMMdd-HHmmss}-{tag}.jpg");
                // 저장(JPEG 압축)은 뒤에서 한다. 제출 중 OK를 누르기 전에 기다리지 않게(12/9). 캡처 버퍼는 다시 쓰이므로 복사해 넘긴다.
                Mat copy = shot.Clone();
                _ = Task.Run(() =>
                {
                    try
                    {
                        if (Cv2.ImEncode(".jpg", copy, out byte[] encoded))
                            File.WriteAllBytes(file, encoded);
                    }
                    catch
                    {
                    }
                    finally
                    {
                        copy.Dispose();
                    }
                });
            }
            catch
            {
            }
        }

        // OK 뒤 0.15초부터 0.1초마다 2.5초까지 화면을 본다(12/9 0.25초·0.15초에서 줄임). 판이 닫혔거나 입력칸이 비었으면(실패 횟수가 바뀌면 칸이 비워진다) 게임이 답을 받은 것이다.
        // 예전에는 1초 뒤에 처음 봐서 제출 한 번에 약 3초가 걸렸다. 15초 판에서 세 번 넣으려고 빨리 본다.
        // 판이 안 보이는 것은 두 번 이어서 그럴 때만 닫힘으로 본다(한 장이 흐려 판을 놓치는 경우).
        // 판이 그대로이고 칸에 글자가 남아 있으면 게임이 제출을 받지 않은 것이다.
        // 22:19 2회차: OK 전 확인은 6/6칸이었는데 OK 뒤 칸에는 "구마불ㅋ"만 남았고 실패 횟수도 창도 그대로였다.
        bool kickedAfterOk = false;
        string sendTiming = "";
        PuzzleAfterOk ReadAfterOk(out int cellsLeft, out Mat? shot)
        {
            cellsLeft = -1;
            shot = null;
            // 게임 반응이 늦을 때 "무시됨"으로 잘못 보고 Enter로 두 번 제출하지 않게 무시됨 판단은 2.5초까지 기다린다.
            var watch = System.Diagnostics.Stopwatch.StartNew();
            int hiddenStreak = 0;
            Thread.Sleep(150);
            while (true)
            {
                if (capturer is not null && capturer.TryCapture(checkRaw) && !checkRaw.Empty())
                {
                    Mat placed = PlaceFrame(checkRaw, checkFrame);
                    shot = placed;
                    // 12/9 01:35: 세 번째 OK 뒤 "서버와의 연결이 끊어졌습니다. 재접속을 시도하시겠습니까?" 창이 판 위에 떴는데
                    // 판과 입력칸이 그대로라 무시됨으로 보고 Enter를 눌러 재접속(OK)을 눌렀다. 창이 보이면 더 누르지 않는다.
                    if (hud.HasSystemConfirmDialog(placed))
                    {
                        kickedAfterOk = true;
                        return PuzzleAfterOk.Closed;
                    }
                    if (!puzzles.PanelVisible(placed))
                    {
                        if (++hiddenStreak >= 2)
                            return PuzzleAfterOk.Closed;
                    }
                    else
                    {
                        hiddenStreak = 0;
                        cellsLeft = PuzzleField.CountCells(placed);
                        if (cellsLeft == 0)
                            return PuzzleAfterOk.Cleared;
                    }
                }
                if (watch.Elapsed >= TimeSpan.FromMilliseconds(2500))
                    break;
                Thread.Sleep(100);
            }
            if (hiddenStreak >= 1)
                return PuzzleAfterOk.Closed;
            return cellsLeft < 0 ? PuzzleAfterOk.Unknown : PuzzleAfterOk.Ignored;
        }

        // 판이 사라지고 서버 연결 확인 창(접속이 끊겨 이름 확인 창)이 떴는지. 두 번(0.25초 간격) 다 그렇게 보일 때만 true.
        // 제출 한 번이 20초쯤 걸리므로 그 사이 접속이 끊기면 백스페이스·붙여넣기·클릭이 이름 칸에 들어간다(12/6 검토).
        // 판만 안 보이는 경우(수리 창이 판을 가림)는 계속 넣는다.
        bool PuzzleKickedOut()
        {
            for (int i = 0; i < 2; i++)
            {
                if (i > 0)
                    Thread.Sleep(250);
                if (capturer is null || !capturer.TryCapture(checkRaw) || checkRaw.Empty())
                    return false;
                Mat placed = PlaceFrame(checkRaw, checkFrame);
                // 판이 멈춘 채 확인 창 뒤에 남아 있을 수 있다(12/7 01:27). 판이 보이든 말든 확인 창이 두 번 다 보이면 끊긴 것이다.
                if (!hud.HasSystemConfirmDialog(placed))
                    return false;
            }
            return true;
        }

        // 답을 넣고 OK를 누른다. 멈추지 않는다: 칸이 모자라거나 비워지지 않아도 마지막에는 OK를 누르고, 결과(성공/실패)를 받는다.
        // 한 제출 안에서: 붙여넣기 → (칸이 안 맞으면) 두벌식으로 치기 → (또 안 맞으면) 입력기를 다시 잡고 치기. 마지막 시도는 칸 수와 상관없이 OK.
        // 단, 입력칸이 0칸이면 OK를 누르지 않고 TypeFailed를 돌려준다(1초 뒤 다시 넣는다).
        // escalation 1 이상이면 칠 때 글자마다 확정하지 않고 자모를 이어서 친다. OK가 먹지 않으면 Enter.
        // maxTries: 판 시간이 얼마 안 남았으면 시도 수를 줄여 60초 안에 OK까지 누른다.
        // escalation 2 이상에서 OK·Enter가 다 먹지 않으면 RETRY를 누른다(실패로 세어지더라도 시간 초과보다 낫다).
        // OK 전·뒤 입력칸 화면은 매번 허풍선 폴더에 저장한다.
        PuzzleSend SendPuzzleAnswer(string answer, int escalation, out string note, out PuzzleAfterOk afterState, int maxTries = 3)
        {
            note = "";
            afterState = PuzzleAfterOk.Unknown;
            if (input is null)
                return PuzzleSend.TypeFailed;
            string tag = $"제출{escalation + 1}";
            var steps = new List<string>();
            var sendWatch = System.Diagnostics.Stopwatch.StartNew();
            sendTiming = "";
            void Mark(string name) => sendTiming += $"{name} {sendWatch.Elapsed.TotalSeconds:0.00} ";
            try
            {
                input.BringToFront();
                int expected = answer.Count(c => c is >= '\uAC00' and <= '\uD7A3');
                bool wholeWord = escalation >= 1;
                // 붙여넣기(recover 0)부터. 칸이 안 맞으면 두벌식 치기(1), 입력기 다시 잡고 치기(2).
                // 붙여넣기가 이번 실행에서 두 번 연속 칸에 안 들어갔으면 두벌식부터.
                // 판 52초가 넘어 한 번만 넣을 수 있고 붙여넣기가 이미 한 번 빗나갔으면 바로 두벌식(붙여넣기 확인에 2초를 쓰지 않는다).
                int recover = pasteOff || (maxTries <= 1 && pasteMisses > 0) ? 1 : 0;
                bool typedAny = false;
                int tryLimit = Math.Clamp(maxTries, 1, 3);
                for (int tries = 0; tries < tryLimit; tries++)
                {
                    int round = tries + 1;
                    bool lastTry = tries == tryLimit - 1;
                    if (tries > 0 && PuzzleKickedOut())
                    {
                        afterState = PuzzleAfterOk.Closed;
                        note = $"{tag} | 서버 연결 확인 창이 떠서 넣기를 멈춤 | {string.Join(", ", steps)}";
                        return PuzzleSend.Sent;
                    }
                    int method = recover;
                    if (!input.TypePuzzleText(answer, method, wholeWord, out string ime))
                    {
                        steps.Add($"{round}번째 입력 못함({ime})");
                        log.Write($"[{clock.Elapsed:hh\\:mm\\:ss}] 허풍선 {tag} {round}번째 입력을 하지 못했습니다(게임 창이 앞에 없거나 입력기 전환 실패). 창을 다시 잡습니다. {ime}");
                        input.BringToFront();
                        recover = Math.Min(recover + 1, 2);
                        continue;
                    }
                    typedAny = true;
                    Mark("입력");
                    int cells = ReadPuzzleCells(out Mat? shot);
                    Mark("칸확인");
                    // 붙여넣기 뒤 칸이 비어 있으면 게임이 Cmd+V를 받지 않은 것이다. 시도를 하나 쓰지 않고 바로 두벌식으로 친다.
                    if (method == 0 && cells == 0)
                    {
                        pasteMisses++;
                        steps.Add($"{round}번째 붙여넣기 0칸");
                        SavePuzzleFieldShot(shot, $"{tag}-{round}번째붙여넣기0칸");
                        log.Write($"[{clock.Elapsed:hh\\:mm\\:ss}] 허풍선 {tag} {round}번째 붙여넣기 뒤 입력칸이 비어 있습니다(게임이 {(OperatingSystem.IsMacOS() ? "Cmd+V" : "Ctrl+V")}를 받지 않음, 연속 {pasteMisses}번). 바로 두벌식으로 칩니다.");
                        if (pasteMisses >= 2 && !pasteOff)
                        {
                            pasteOff = true;
                            log.Write($"[{clock.Elapsed:hh\\:mm\\:ss}] 허풍선 붙여넣기가 두 번 연속 칸에 들어가지 않아 이번 실행에서는 두벌식 치기부터 씁니다.");
                        }
                        recover = 1;
                        method = 1;
                        if (PuzzleKickedOut())
                        {
                            afterState = PuzzleAfterOk.Closed;
                            note = $"{tag} {round}번째 | 서버 연결 확인 창이 떠서 넣기를 멈춤 | {string.Join(", ", steps)}";
                            return PuzzleSend.Sent;
                        }
                        if (input.TypePuzzleText(answer, method, wholeWord, out string typedIme))
                        {
                            ime = $"붙여넣기 0칸 → {typedIme}";
                            cells = ReadPuzzleCells(out shot);
                        }
                        else
                        {
                            ime = $"붙여넣기 0칸, 두벌식도 못 침({typedIme})";
                        }
                    }
                    else if (method == 0 && cells == expected)
                    {
                        pasteMisses = 0;
                    }
                    bool full = cells == expected;
                    if (!full && escalation <= 1 && !lastTry)
                    {
                        steps.Add($"{round}번째 {cells}칸");
                        SavePuzzleFieldShot(shot, $"{tag}-{round}번째입력{cells}칸");
                        log.Write($"[{clock.Elapsed:hh\\:mm\\:ss}] 허풍선 {tag} {round}번째 입력 뒤 입력칸 {cells}/{expected}칸(영문이거나 중간에 멈춤). 비우고 입력기를 다시 잡아 넣습니다. {ime}");
                        input.ClearPuzzleField();
                        int cleared = ReadPuzzleCells(out shot);
                        if (cleared == 0)
                        {
                            recover = Math.Min(recover + 1, 2);
                            continue;
                        }
                        SavePuzzleFieldShot(shot, $"{tag}-비우기뒤{cleared}칸");
                        steps.Add($"비우기 안 됨({cleared}칸)");
                        log.Write($"[{clock.Elapsed:hh\\:mm\\:ss}] 허풍선 칸이 비워지지 않습니다({cleared}칸). 그대로 OK를 눌러 결과를 받습니다.");
                    }

                    // 입력칸이 0칸이면 OK를 누르지 않는다. 빈칸 제출로 판이 닫힌 적은 한 번도 없다(12/7~12/12 기록 1,748번).
                    // 12/12 04:03: NPC 대화창이 키보드를 잡아 붙여넣기·두벌식이 모두 0칸이었는데 빈칸으로 두 번 제출했고,
                    // 칸이 비었다는 걸 '새 글자'로 보고 다시 읽다가 시간이 다 돼 접속이 끊겼다. 덮은 창을 닫은 뒤 1초 뒤에 다시 넣는다.
                    if (cells == 0)
                    {
                        steps.Add($"{round}번째 0칸, OK 안 누름");
                        SavePuzzleFieldShot(shot, $"{tag}-{round}번째-0칸-OK안누름");
                        log.Write($"[{clock.Elapsed:hh\\:mm\\:ss}] 허풍선 {tag} {round}번째: 입력칸이 0칸이라 OK를 누르지 않습니다(다른 창이 키보드를 잡았을 수 있음). 곧 다시 넣습니다. {ime}");
                        note = $"{tag} | 입력칸 0칸이라 제출하지 않음 | {string.Join(", ", steps)} | {ime}";
                        return PuzzleSend.TypeFailed;
                    }
                    // 여기서는 칸 수와 상관없이 제출한다.
                    SavePuzzleFieldShot(shot, $"{tag}-{round}번째-OK전{cells}칸");
                    // 칸 수를 센 화면에 확인 창이 없으면 다시 캡처하지 않는다(제출 시간 줄이기). 있거나 화면이 없으면 두 번 확인한다.
                    if ((shot is null || hud.HasSystemConfirmDialog(shot)) && PuzzleKickedOut())
                    {
                        afterState = PuzzleAfterOk.Closed;
                        note = $"{tag} {round}번째 | OK 직전 서버 연결 확인 창이 떠서 누르지 않음 | {string.Join(", ", steps)} | {ime}";
                        return PuzzleSend.Sent;
                    }
                    kickedAfterOk = false;
                    input.ClickPuzzleOk();
                    Mark("OK");
                    PuzzleAfterOk after = ReadAfterOk(out int left, out Mat? afterShot);
                    Mark("결과");
                    SavePuzzleFieldShot(afterShot, $"{tag}-{round}번째-OK뒤-{(kickedAfterOk ? "서버확인창" : after.ToString())}");
                    if (kickedAfterOk)
                    {
                        afterState = PuzzleAfterOk.Closed;
                        note = $"{tag} {round}번째 | OK 뒤 서버 연결 확인 창이 떠서 더 누르지 않음(Enter·RETRY 안 함) | 입력칸 {cells}/{expected}칸 | {ime}";
                        return PuzzleSend.Sent;
                    }
                    if (after == PuzzleAfterOk.Ignored && PuzzleKickedOut())
                    {
                        afterState = PuzzleAfterOk.Closed;
                        note = $"{tag} {round}번째 | OK 뒤 서버 연결 확인 창이 떠서 Enter를 누르지 않음 | {ime}";
                        return PuzzleSend.Sent;
                    }
                    if (after == PuzzleAfterOk.Ignored)
                    {
                        input.PressPuzzleReturn();
                        PuzzleAfterOk entered = ReadAfterOk(out int leftAfterEnter, out Mat? enterShot);
                        SavePuzzleFieldShot(enterShot, $"{tag}-{round}번째-Enter뒤-{entered}");
                        if (entered != PuzzleAfterOk.Ignored)
                        {
                            after = entered;
                            steps.Add($"{round}번째 OK 무반응, Enter로 제출됨");
                        }
                        else
                        {
                            steps.Add($"{round}번째 입력칸 {cells}/{expected}칸, OK·Enter 무반응(남은 칸 {leftAfterEnter})");
                            log.Write($"[{clock.Elapsed:hh\\:mm\\:ss}] 허풍선 {tag} {round}번째: 입력칸 {cells}/{expected}칸에서 OK와 Enter를 눌렀는데 판이 그대로이고 칸에 {leftAfterEnter}칸이 남았습니다. 게임이 제출을 받지 않았습니다. {ime}");
                        }
                    }
                    if (after != PuzzleAfterOk.Ignored)
                    {
                        afterState = after;
                        string result = after switch
                        {
                            PuzzleAfterOk.Closed => "판이 닫힘",
                            PuzzleAfterOk.Cleared => "입력칸이 비워짐(실패로 세어졌거나 새 글자)",
                            _ => "OK 뒤 화면을 읽지 못함"
                        };
                        string before = steps.Count == 0 ? "" : $" | 앞선 시도 {string.Join(", ", steps)}";
                        note = $"{tag} {round}번째 입력 | 입력칸 {cells}/{expected}칸에서 제출 | {result}{before} | {ime}";
                        return PuzzleSend.Sent;
                    }
                    // 한 번 제출해서 안 받아졌으면 여기서 끝내고, 1초 뒤 다음 제출에서 방식을 바꾼다(판 60초 안에 여러 번 넣기 위해).
                    break;
                }

                if (escalation >= 2 && typedAny && !PuzzleKickedOut())
                {
                    input.ClickPuzzleRetry();
                    PuzzleAfterOk retry = ReadAfterOk(out _, out Mat? retryShot);
                    SavePuzzleFieldShot(retryShot, $"{tag}-RETRY뒤-{retry}");
                    afterState = retry;
                    note = $"{tag} | 제출이 받아지지 않아 RETRY를 눌렀습니다({retry}). {string.Join(", ", steps)}";
                    return PuzzleSend.Retried;
                }
                note = $"{tag} | 제출이 받아지지 않았습니다. 곧 다른 방식으로 다시 넣습니다. {string.Join(", ", steps)}";
                return typedAny ? PuzzleSend.NotAccepted : PuzzleSend.TypeFailed;
            }
            finally
            {
                input.RestoreEnglish();
            }
        }

        try
        {
            while (!cts.IsCancellationRequested)
            {
                bool autoResuming = autoResumeRequested && !hotkey.Running;
                HotkeyEvent ev = autoResuming ? hotkey.TriggerF11() : hotkeyWatcher.Poll(hotkey);
                autoResumeRequested = false;

                if (ev == HotkeyEvent.Exit)
                {
                    log.Write("[종료] F8 키가 눌려 프로그램을 종료합니다.");
                    break;
                }

                if (ev == HotkeyEvent.Started)
                {
                    if (!options.Screen)
                    {
                        targetWindow = FindTargetWindow(options.WindowTitle);
                        if (targetWindow == 0)
                        {
                            string hint = string.IsNullOrWhiteSpace(options.WindowTitle)
                                ? string.Join(", ", DefaultWindowKeywords)
                                : options.WindowTitle;
                            log.Write($"[대기 중] 대상 게임 창을 찾지 못했습니다. ({hint}) 게임 창을 띄운 뒤 F11을 다시 누르세요.");
                            hotkey.ForcePause();
                            Thread.Sleep(50);
                            continue;
                        }
                    }

                    // 자동 재개(미니게임이 막 뜸)에서는 창 크기 맞추기와 0.4초 기다림을 건너뛴다. 창은 이미 맞춰져 있고 판 시작을 놓치면 안 된다.
                    if (OperatingSystem.IsMacOS() && targetWindow != 0 && !autoResuming)
                    {
                        log.Write(MacBridge.Fit(targetWindow));
                        nint fitted = FindTargetWindow(options.WindowTitle);
                        if (fitted != 0)
                            targetWindow = fitted;
                        Thread.Sleep(400);
                    }
                    else if (OperatingSystem.IsWindows() && targetWindow != 0 && !autoResuming)
                    {
                        log.Write($"[창 맞추기] {WinBridge.Fit(targetWindow)}");
                    }

                    input?.Dispose();
                    capturer?.Dispose();
                    capturer = new WindowCapturer(targetWindow);
                    framePump?.Dispose();
                    framePump = targetWindow != 0 && (OperatingSystem.IsMacOS() || OperatingSystem.IsWindows())
                        ? new SquirrelFramePump(capturer.TryCapture, clock)
                        : null;
                    // 궤적 판독은 미리캡처 스레드에서 찍히는 대로 받는다(메인 루프가 느려 버려지는 프레임 포함).
                    squirrels.ExternalSwapFeed = framePump is not null;
                    if (framePump is not null)
                    {
                        var tapFrame = new Mat();
                        framePump.Tap = shot => squirrels.TapFrame(PlaceFrame(shot, tapFrame));
                    }
                    input = new FieldInput(targetWindow, options.DryRun);
                    lastReason = null;
                    lastHold = null;
                    lastLoggedMap = null;
                    lastHeartbeatAt = TimeSpan.MinValue;
                    lastCaptureFailAt = TimeSpan.MinValue;
                    lastKnownMap = null;
                    lastKnownX = null;
                    lastKnownY = null;
                    lastKnownAt = TimeSpan.MinValue;
                    unknownDialogSince = TimeSpan.MinValue;
                    systemConfirmSince = TimeSpan.MinValue;
                    overlayPopupSince = TimeSpan.MinValue;
                    hudLostSince = TimeSpan.MinValue;
                    loggedCaptureSize = false;
                    warnedFocus = false;
                    puzzleFocusLogged = false;
                    puzzleDeliverAnswer = null;
                    puzzleDeliverAt = TimeSpan.MinValue;
                    puzzleDeliverAttempt = -1;
                    puzzleDeliverSends = 0;
                    // 3초 넘게 멈춰 있었으면 그 사이 미니게임이 끝나고 새로 떴을 수 있다.
                    // 열린 채 남은 허풍선 기록을 마감하고 판 시계를 지운다(남겨 두면 판 시계가 몇 분으로 잡혀 곧바로 비상 입력을 한다).
                    // 다람쥐도 클릭한 옛 판으로 남아 있으면 새 판을 누르지 않으므로 닫는다.
                    TimeSpan pausedFor = pausedSince == TimeSpan.MinValue ? TimeSpan.Zero : clock.Elapsed - pausedSince;
                    pausedSince = TimeSpan.MinValue;
                    // 허풍선 판은 전체 60초다. 판이 열린 채 멈췄다가 55초 안에 다시 켰으면 같은 판이므로 시계·기록을 그대로 둔다.
                    // 판이 없을 때 멈췄으면(3초 넘게) 지금 보이는 판은 새 판이다.
                    bool resetPuzzle = pausedFor >= TimeSpan.FromSeconds(55)
                        || (pausedFor >= TimeSpan.FromSeconds(3) && !pausedWithPuzzle);
                    // 다람쥐 판은 30초쯤이다. 같은 규칙으로 30초.
                    bool resetSquirrel = pausedFor >= TimeSpan.FromSeconds(30)
                        || (pausedFor >= TimeSpan.FromSeconds(3) && !pausedWithSquirrel);
                    if (resetPuzzle)
                    {
                        try
                        {
                            string? closedRecord = puzzleArchive.FinishNow("중단", "멈춘 동안 판이 닫히는 걸 보지 못하고 기록을 마감함");
                            if (closedRecord is { Length: > 0 })
                                log.Write($"[{clock.Elapsed:hh\\:mm\\:ss}] 멈추기 전 허풍선 기록을 마감했습니다. {closedRecord}");
                        }
                        catch (Exception finishError)
                        {
                            log.Write($"[{clock.Elapsed:hh\\:mm\\:ss}] 멈추기 전 허풍선 기록 마감 오류(계속 진행): {finishError.Message}");
                        }
                        puzzleEpisodeStart = TimeSpan.MinValue;
                    }
                    if (resetSquirrel)
                    {
                        if (squirrels.IsOpen)
                        {
                            squirrels.ForceClose();
                            log.Write($"[{clock.Elapsed:hh\\:mm\\:ss}] 멈추기 전 다람쥐 판 상태를 버리고 새로 봅니다.");
                        }
                        squirrelRetryClicks = 0;
                        squirrelLastClickAt = TimeSpan.MinValue;
                    }
                    // 허풍선 판 도중 멈췄다가 다시 켜면 그 회차를 "이미 넣음"으로 남겨 두지 않는다. 새로 읽고 다시 넣는다.
                    if (puzzles.IsOpen)
                    {
                        puzzles.ForceRestart(clock.Elapsed);
                        log.Write($"[{clock.Elapsed:hh\\:mm\\:ss}] 허풍선 판이 열린 채 다시 시작합니다. 글자를 새로 읽고 다시 넣습니다.");
                    }
                    // 이전 실행이 붙여넣기(Cmd+V / Ctrl+V) 중에 끊겼으면 수정키가 눌린 채 남을 수 있다. 시작할 때 수정키를 모두 뗀다.
                    if (!options.DryRun)
                    {
                        if (OperatingSystem.IsMacOS())
                            MacBridge.ReleaseModifiers();
                        else if (OperatingSystem.IsWindows())
                            WinBridge.ReleaseModifiers();
                    }

                    if (OperatingSystem.IsMacOS() && targetWindow != 0)
                        log.Write($"[초점 확인] 게임 창 앞: {(MacBridge.IsFront(targetWindow) ? "예" : "아니오")} | 접근성 초점 pid {MacBridge.FocusedPid()} (0이면 창 순서로 판단)");
                    else if (OperatingSystem.IsWindows() && targetWindow != 0)
                        log.Write($"[초점 확인] 게임 창 앞: {(WinBridge.IsFront(targetWindow) ? "예" : "아니오")} | 게임 화면을 다른 창이 덮으면 그 창이 찍히니 콘솔은 다른 모니터에 두세요.");
                    if (puzzleGuardPaused)
                    {
                        puzzleGuardPaused = false;
                        if (autoResuming)
                        {
                            log.Write($"[{clock.Elapsed:hh\\:mm\\:ss}] [허풍선 경계] 멈춰 있는 동안 미니게임이 떠 처리합니다. 끝나면 다시 멈춥니다.");
                        }
                        else
                        {
                            pilot.ReleaseRetreat();
                            puzzleGuard.Clear();
                            puzzleGuardPending = false;
                            log.Write($"[{clock.Elapsed:hh\\:mm\\:ss}] [허풍선 경계 해제] F11로 다시 켰습니다. 국내성이면 장안성 비서로 만리장성에 돌아가고, 만리장성이면 순찰을 잇습니다.");
                        }
                    }
                    string titleText = targetWindow == 0 ? "주 모니터 전체 화면" : GetWindowTitle(targetWindow);
                    string rectNote = targetWindow == 0 ? "" : $" | HWND=0x{targetWindow:X} {DescribeClientRect(targetWindow)}";
                    log.Write($"[실행 시작] 대상: {titleText}{rectNote} (일시정지: F11 / 종료: F8)");
                }
                else if (ev == HotkeyEvent.Paused)
                {
                    input?.ReleaseAll();
                    lastReason = null;
                    lastHold = null;
                    unknownDialogSince = TimeSpan.MinValue;
                    systemConfirmSince = TimeSpan.MinValue;
                    overlayPopupSince = TimeSpan.MinValue;
                    hudLostSince = TimeSpan.MinValue;
                    log.Write("[일시정지] F11: 재개 | F8: 종료");
                }

                if (ev is HotkeyEvent.Started or HotkeyEvent.Paused)
                    autoPaused = false;
                if (ev == HotkeyEvent.Started)
                    disconnectPaused = false;

                if (!hotkey.Running)
                {
                    // 허풍선 경계로 멈춘 동안 30초마다 알람을 다시 울린다(10번까지).
                    if (puzzleGuardPaused && puzzleGuardAlarms < 10 && clock.Elapsed - puzzleGuardAlarmAt >= TimeSpan.FromSeconds(30))
                    {
                        puzzleGuardAlarmAt = clock.Elapsed;
                        puzzleGuardAlarms++;
                        AlertSound.Play();
                        log.Write($"[{clock.Elapsed:hh\\:mm\\:ss}] [허풍선 경계] 알람 {puzzleGuardAlarms}/10 | 국내성에서 멈춰 있습니다. 확인 뒤 F11로 다시 켜세요.");
                    }
                    if (pausedSince == TimeSpan.MinValue)
                    {
                        pausedSince = clock.Elapsed;
                        pausedWithPuzzle = puzzles.IsOpen;
                        pausedWithSquirrel = squirrels.IsOpen;
                    }
                    // 봇이 스스로 멈춘 경우(팝업·대화창·HUD 사라짐 등) 허풍선이나 다람쥐가 뜨면 바로 다시 움직인다.
                    // 멈춘 채로 두면 미니게임이 시간 초과로 실패하고, 그 뒤 서버 연결 확인 창과 접속 차단으로 이어진다(12/5 22:20).
                    if (autoPaused
                        && !disconnectPaused
                        && capturer is not null
                        && input is not null
                        && (pausedWatchAt == TimeSpan.MinValue || clock.Elapsed - pausedWatchAt >= TimeSpan.FromMilliseconds(300)))
                    {
                        pausedWatchAt = clock.Elapsed;
                        try
                        {
                            if (capturer.TryCapture(raw) && !raw.Empty())
                            {
                                Mat watched = PlaceFrame(raw, frame);
                                bool squirrelBoardSeen = squirrels.ShowsPrompt(watched);
                                if (hud.HasSystemConfirmDialog(watched, squirrelBoardSeen))
                                {
                                    // 끊김 확인 창이 보이면 판이 남아 있어도 다시 움직이지 않는다.
                                    disconnectPaused = true;
                                    log.Write($"[{clock.Elapsed:hh\\:mm\\:ss}] [자동 재개 안 함] 서버 연결 확인 창이 보입니다. 직접 확인한 뒤 F11로 재개하세요.");
                                    hotkeyWatcher.SleepInterruptible(50, cts.Token);
                                    continue;
                                }
                                bool puzzleSeen = puzzles.PanelVisible(watched);
                                bool squirrelSeen = !puzzleSeen && squirrelBoardSeen;
                                if (puzzleSeen || squirrelSeen)
                                {
                                    autoResumeRequested = true;
                                    autoPaused = false;
                                    log.Write($"[{clock.Elapsed:hh\\:mm\\:ss}] [자동 재개] 멈춰 있는 동안 {(puzzleSeen ? "허풍선" : "다람쥐")} 판이 떠서 바로 다시 움직입니다.");
                                    continue;
                                }
                            }
                        }
                        catch (Exception watchError)
                        {
                            log.Write($"[{clock.Elapsed:hh\\:mm\\:ss}] 멈춘 동안 미니게임 확인 오류: {watchError.Message}");
                        }
                    }
                    hotkeyWatcher.SleepInterruptible(50, cts.Token);
                    continue;
                }

                if (targetWindow != 0 && !WindowOpen(targetWindow))
                {
                    input?.ReleaseAll();
                    hotkey.ForcePause();
                    log.Write("[대기 중] 대상 게임 창이 닫혀 일시정지합니다. 다시 띄운 뒤 F11을 누르세요.");
                    Thread.Sleep(100);
                    continue;
                }

                // 다람쥐 판이 열려 있고 아직 안 눌렀으면 미리 찍어 둔 프레임을 쓴다. 0.15초 안에 없으면 예전처럼 직접 찍는다.
                bool pumped = false;
                TimeSpan pumpedAt = TimeSpan.Zero;
                if (framePump is not null && capturer is not null && input is not null)
                {
                    if (squirrels.WantsFastFrames)
                        pumped = framePump.TryTake(raw, out pumpedAt, 150) && !raw.Empty();
                    else
                        framePump.Stop();
                }

                if (capturer is null || input is null || (!pumped && (!capturer.TryCapture(raw) || raw.Empty())))
                {
                    input?.ReleaseAll();
                    TimeSpan capNow = clock.Elapsed;
                    if (lastCaptureFailAt == TimeSpan.MinValue || capNow - lastCaptureFailAt >= TimeSpan.FromSeconds(1))
                    {
                        lastCaptureFailAt = capNow;
                        string rectInfo = targetWindow == 0 ? "Screen" : DescribeClientRect(targetWindow);
                        log.Write($"[캡처 실패] 화면 캡처에 실패했습니다. 대상:{rectInfo}");
                    }
                    Thread.Sleep(100);
                    continue;
                }

                if (!loggedCaptureSize)
                {
                    loggedCaptureSize = true;
                    string resizeNote = raw.Width == 1920 && raw.Height == 1080
                        ? "원본"
                        : OperatingSystem.IsWindows() ? "1920x1080 비율 맞춤(정확도는 1920x1080 원본이 가장 좋음)" : "1920x1080 배치";
                    log.Write($"[캡처] 해상도 {raw.Width}x{raw.Height} ({resizeNote})");
                }

                Mat normalized = PlaceFrame(raw, frame);

                // 미리 찍은 프레임은 찍힌 시각을 쓴다. 시각이 뒤로 가지 않게만 막는다.
                TimeSpan now = clock.Elapsed;
                if (pumped)
                    now = pumpedAt > lastLoopNow ? pumpedAt : lastLoopNow + TimeSpan.FromTicks(1);
                lastLoopNow = now;
                bool puzzleBusy = false;

                if (squirrelClickAt != TimeSpan.MinValue
                    && squirrelAfterShot < SquirrelAfterSeconds.Length
                    && now - squirrelClickAt >= TimeSpan.FromSeconds(SquirrelAfterSeconds[squirrelAfterShot]))
                {
                    double after = SquirrelAfterSeconds[squirrelAfterShot++];
                    bool promptVisible = squirrels.ShowsPrompt(normalized);
                    log.Write($"[{now:hh\\:mm\\:ss}] 다람쥐 클릭 뒤 {after:0.0}초 화면 저장 | 판 글귀 {(promptVisible ? "보임" : "안 보임")}");
                    SaveSquirrelSample(normalized, 0, 0, $"클릭 뒤 {after:0.0}초 | 판 글귀 {(promptVisible ? "보임" : "안 보임")}", $"-클릭뒤{after:0.0}초");
                    if (squirrelAfterShot >= SquirrelAfterSeconds.Length)
                        squirrelClickAt = TimeSpan.MinValue;
                }

                // 다람쥐가 섞이는 6초 동안은 자리 바꿈을 놓치지 않게 캡처와 다람쥐 판독만 빠르게 돈다.
                // 수리 창 확인, 좌표 판독 같은 전체 판독은 0.5초마다 한 번 돈다(수리 창이 다시 뜨면 그때 넘긴다).
                if (squirrels.WantsFastFrames
                    && !squirrelCovered
                    && squirrelFullAt != TimeSpan.MinValue
                    && clock.Elapsed - squirrelFullAt < TimeSpan.FromMilliseconds(500))
                {
                    try
                    {
                        squirrels.Observe(normalized, now);
                        squirrelRecorder.Observe(normalized, now, squirrels.IsOpen);
                        squirrelFastFrames++;
                        squirrelFastFramesForStats = squirrelFastFrames;
                        // 섞이는 동안 상태 글은 프레임마다 바뀐다. 로그는 10프레임에 한 번만 남긴다.
                        if (squirrels.IsOpen && squirrels.Status != lastSquirrelStatus
                            && (!squirrels.Shuffling || squirrelFastFrames % 10 == 0))
                        {
                            lastSquirrelStatus = squirrels.Status;
                            log.Write($"[{now:hh\\:mm\\:ss}] {squirrels.Status}");
                        }
                        bool fastFocused = IsTargetFront(targetWindow);
                        if (squirrels.TryGetClick(out int fastX, out int fastY, out string fastDetail) && (fastFocused || options.DryRun))
                        {
                            log.Write($"[{now:hh\\:mm\\:ss}] 다람쥐 야바위 클릭 ({fastX},{fastY}) | {fastDetail} | 빠른 판독 {squirrelFastFrames}프레임");
                            log.Write($"[{now:hh\\:mm\\:ss}] 다람쥐 캡처 통계 | {PumpStats(now)}");
                            // 클릭이 실제로 나갔을 때만 "눌렀음"으로 센다. 못 나갔으면 다음 프레임에 다시 누른다.
                            if (input.ClickScreen(fastX, fastY) || options.DryRun)
                            {
                                squirrels.ConfirmClick();
                                squirrelWaitSince = now;
                                squirrelClickAt = now;
                                squirrelAfterShot = 0;
                                squirrelLastClickAt = now;
                                squirrelLastX = fastX;
                                squirrelLastY = fastY;
                                SaveSquirrelSample(normalized, fastX, fastY, fastDetail);
                            }
                            else
                            {
                                log.Write($"[{now:hh\\:mm\\:ss}] 다람쥐 클릭이 나가지 않았습니다(게임 창이 앞에 없거나 화면 밖). 다시 누릅니다. ({fastX},{fastY}) {input.LastClickNote}");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        log.Write($"[{now:hh\\:mm\\:ss}] 다람쥐 빠른 판독 오류: {ex.Message}");
                        squirrelFullAt = TimeSpan.MinValue;
                    }
                    // 미리캡처를 쓰면 다음 프레임을 기다리는 동안 이미 쉬므로 고정 대기를 두지 않는다.
                    if (!pumped)
                        hotkeyWatcher.SleepInterruptible(5, cts.Token);
                    continue;
                }

                try
                {
                    RepairDialog dialog = screen.ReadDialog(normalized, readText: !squirrels.IsOpen);
                    BrickStock stock = screen.ReadStock(normalized);
                    hud.Read(normalized, out string? map, out int? x, out int? y);
                    bool squirrelPrompt = squirrels.ShowsPrompt(normalized);
                    if (dialog == RepairDialog.NoBrick)
                        counter.NoteOutOfBricks(now);
                    else if (!squirrelPrompt
                        && dialog == RepairDialog.None
                        && map is not null
                        && WallAtlas.IsWall(map)
                        && hud.HasCenterParchmentDialog(normalized)
                        && screen.ParchmentMeansNoBricks(normalized))
                    {
                        dialog = RepairDialog.NoBrick;
                        counter.NoteOutOfBricks(now);
                    }
                    bool worldMap = hud.IsWorldMap(normalized);
                    bool returnConfirm = hud.IsReturnConfirmDialog(normalized);
                    SmithyDialogState smithyDialog = map == WallAtlas.Smith
                        ? hud.ReadSmithyDialog(normalized)
                        : SmithyDialogState.None;

                    try
                    {
                        puzzles.Observe(normalized, now);
                    }
                    catch (Exception observeError)
                    {
                        // 판독 예외 하나가 이 프레임의 제출·다람쥐 처리 전체를 막지 않게 한다.
                        if (puzzleObserveErrorAt == TimeSpan.MinValue || now - puzzleObserveErrorAt >= TimeSpan.FromSeconds(10))
                        {
                            puzzleObserveErrorAt = now;
                            log.Write($"[{now:hh\\:mm\\:ss}] 허풍선 판독 예외(계속 진행): {observeError.Message}");
                        }
                    }
                    // 수리 창이 판 오른쪽을 덮고 있으면 그쪽 덩어리는 다람쥐로 보지 않는다(예전 인자는 글귀가 보일 때 늘 false라 쓰이지 않았다).
                    squirrels.Observe(normalized, now, dialog != RepairDialog.None);
                    squirrelRecorder.Observe(normalized, now, squirrels.IsOpen);
                    bool puzzleOpen = puzzles.IsOpen;
                    bool squirrelOpen = squirrels.IsOpen;
                    // 전체 판독이 끝난 시각(시계)으로 잰다. 찍힌 시각으로 재면 전체 판독이 0.5초 가까이 걸릴 때 빠른 판독이 영영 안 돈다.
                    squirrelFullAt = squirrelOpen ? clock.Elapsed : TimeSpan.MinValue;
                    if (!squirrelOpen)
                        squirrelFastFrames = 0;
                    if (squirrels.JustOpened)
                    {
                        input?.ReleaseAll();
                        squirrelWaitSince = now;
                        log.Write($"[{now:hh\\:mm\\:ss}] 다람쥐 야바위 감지. 도토리를 든 다람쥐를 따라갑니다.");
                        framePump?.ResetStats();
                        squirrelFastFramesForStats = 0;
                        squirrelAlarmSince = TimeSpan.MinValue;
                        SaveSquirrelSample(normalized, 0, 0, "감지");
                    }
                    if (squirrelOpen && squirrels.ClickCount == 0
                        && (squirrelAlarmSince == TimeSpan.MinValue || now - squirrelAlarmSince >= TimeSpan.FromSeconds(2)))
                    {
                        squirrelAlarmSince = now;
                        AlertSound.PlayPing();
                        log.Write($"[{now:hh\\:mm\\:ss}] 다람쥐 알림");
                    }
                    if (!squirrelOpen)
                        squirrelAlarmSince = TimeSpan.MinValue;
                    if (squirrelOpen && squirrels.Status != lastSquirrelStatus)
                    {
                        lastSquirrelStatus = squirrels.Status;
                        log.Write($"[{now:hh\\:mm\\:ss}] {squirrels.Status}");
                    }
                    else if (!squirrelOpen)
                    {
                        lastSquirrelStatus = null;
                        squirrelWaitSince = TimeSpan.MinValue;
                    }
                    string? puzzleRecord = null;
                    try
                    {
                        puzzleRecord = puzzleArchive.Observe(normalized, now, puzzleOpen, puzzles.OpenAttempt, puzzles.Readings);
                    }
                    catch (Exception archiveError)
                    {
                        if (puzzleObserveErrorAt == TimeSpan.MinValue || now - puzzleObserveErrorAt >= TimeSpan.FromSeconds(10))
                        {
                            puzzleObserveErrorAt = now;
                            log.Write($"[{now:hh\\:mm\\:ss}] 허풍선 기록 예외(계속 진행): {archiveError.Message}");
                        }
                    }
                    if (puzzleArchive.JustOpened || (puzzleOpen && puzzleEpisodeStart == TimeSpan.MinValue))
                        puzzleEpisodeStart = puzzles.OpenedAt != TimeSpan.MinValue && puzzles.OpenedAt <= now ? puzzles.OpenedAt : now;
                    else if (!puzzleOpen && !puzzleArchive.Capturing)
                        puzzleEpisodeStart = TimeSpan.MinValue;
                    // 허풍선은 판 전체가 60초다. 판 시계가 70초를 넘었으면 옛 판 시계가 남은 것이다(새 판으로 본다).
                    if (puzzleEpisodeStart != TimeSpan.MinValue && now - puzzleEpisodeStart > PuzzleEpisodeStale)
                    {
                        log.Write($"[{now:hh\\:mm\\:ss}] 허풍선 판 시계가 {(now - puzzleEpisodeStart).TotalSeconds:0}초라 60초 판보다 깁니다. 옛 시계로 보고 지금부터 다시 셉니다.");
                        puzzleEpisodeStart = puzzleOpen ? now : TimeSpan.MinValue;
                    }
                    puzzleBusy = puzzleOpen || squirrelOpen || puzzleArchive.Capturing;
                    // 판의 남은시간을 읽는다(12/7 01:27 판은 60초가 아니라 15초로 시작해 시간 초과로 끊겼다).
                    // 15초 판이면 열린 뒤 10초(남은 5초)에 읽은 만큼 넣는다. 60초 판은 남은 5초를 두 번 읽으면 넣는다.
                    if (puzzleArchive.JustOpened || !puzzleOpen)
                        puzzleClock.Reset();
                    puzzleClock.Update(now, puzzleOpen && puzzleTimer.TryRead(normalized, out int secondsRead) ? secondsRead : null);
                    // 짧은 판에서 틀려 새 글자가 뜨면 남은 5초까지 다시 읽는다(첫 답 마감이 이미 지났어도 곧바로 넣지 않음).
                    if (puzzleOpen && puzzleArchive.JustRestarted && puzzleClock.Short)
                    {
                        puzzleClock.NewRound(now);
                        log.Write($"[{now:hh\\:mm\\:ss}] 허풍선 짧은 판 새 글자 | 남은시간 {(puzzleClock.Current >= 0 ? $"{puzzleClock.Current}초" : "못 읽음")} | 최대 {PuzzleClock.ShortRoundRead.TotalSeconds:0.0}초 읽고 넣습니다.");
                    }
                    int puzzleSecondsLeft = puzzleClock.Current;
                    bool puzzleTimeUrgent = puzzleOpen && puzzleClock.Urgent(now);
                    if (puzzleClock.JustStarted)
                    {
                        log.Write($"[{now:hh\\:mm\\:ss}] 허풍선 남은시간 {puzzleClock.First}초"
                            + (puzzleClock.Short ? $" | 짧은 판(평소 60초). 확정이 안 나도 {PuzzleClock.ShortFirstRead.TotalSeconds:0.0}초 뒤 읽은 만큼 넣고, 틀리면 새 글자를 {PuzzleClock.ShortRoundRead.TotalSeconds:0.0}초 읽고 다시 넣습니다." : ""));
                    }
                    // 남은시간 0초인 판이 10초 넘게 그대로면 게임이 멈춘 것이다(접속 끊김 등). 더 넣지 않고 멈춰 알린다.
                    if (puzzleOpen && puzzleClock.Frozen(now))
                    {
                        input?.ReleaseAll();
                        bool frozenWatch = KeepWatching(now, "허풍선 남은시간 0초인 판이 10초 넘게 그대로입니다. 기록은 마감하고");
                        if (!frozenWatch)
                        {
                            hotkey.ForcePause();
                            autoPaused = true;
                            disconnectPaused = true;
                        }
                        puzzleClock.Reset();
                        if (!frozenWatch)
                            log.Write($"[{now:hh\\:mm\\:ss}] [자동 일시정지] 허풍선 남은시간 0초인 판이 10초 넘게 그대로입니다(게임이 멈췄거나 접속이 끊김). 화면을 확인한 뒤 F11로 재개하세요.");
                        try
                        {
                            string? closedRecord = puzzleArchive.FinishNow("시간초과", "남은시간 0초인 판이 10초 넘게 그대로라 기록을 마감함");
                            if (closedRecord is { Length: > 0 })
                                log.Write($"[{now:hh\\:mm\\:ss}] 멈춘 판의 허풍선 기록을 마감했습니다. {closedRecord}");
                        }
                        catch (Exception finishError)
                        {
                            log.Write($"[{now:hh\\:mm\\:ss}] 허풍선 기록 마감 오류: {finishError.Message}");
                        }
                        puzzleEpisodeStart = TimeSpan.MinValue;
                        if (!frozenWatch)
                            AlertSound.Play();
                        Thread.Sleep(100);
                        continue;
                    }
                    if (puzzleRecord is { Length: > 0 })
                        log.Write($"[{now:hh\\:mm\\:ss}] {puzzleRecord}");
                    if (puzzleArchive.JustOpened || puzzleArchive.JustRestarted)
                    {
                        puzzleRepairHold = TimeSpan.Zero;
                        puzzleRepairSince = TimeSpan.MinValue;
                        puzzleRepairLogged = false;
                        puzzleDeliverAnswer = null;
                        puzzleDeliverAt = TimeSpan.MinValue;
                        puzzleDeliverAttempt = -1;
                        puzzleDeliverSends = 0;
                    }
                    if (puzzleArchive.JustOpened)
                    {
                        // 12/11: 자동 풀이가 믿을 만해져 허풍선이 뜰 때는 알람을 울리지 않는다(멈춤·끊김 알람은 그대로).
                        log.Write($"[{now:hh\\:mm\\:ss}] 허풍선 1회차 감지. 글자가 안정되면 바로 입력합니다.");
                        if (puzzleGuard.NoteOpening(now))
                        {
                            if (PuzzleGuard.Enabled)
                            {
                                log.Write($"[{now:hh\\:mm\\:ss}] [허풍선 경계] 10분 안에 허풍선이 {puzzleGuard.Count}번 떴습니다({puzzleGuard.Describe(now)}). 이 판을 끝까지 처리한 뒤 국내성비서로 국내성에 가서 멈춥니다.");
                                puzzleGuardPending = true;
                            }
                            else
                            {
                                log.Write($"[{now:hh\\:mm\\:ss}] [허풍선 빈도] 10분 안에 허풍선이 {puzzleGuard.Count}번 떴습니다({puzzleGuard.Describe(now)}). 경계 규칙이 꺼져 있어 피신하지 않고 계속합니다(데이터 수집 중).");
                            }
                            puzzleGuard.Clear();
                        }
                    }
                    else if (puzzleArchive.JustRestarted)
                    {
                        string fresh = puzzleArchive.RestartReason is null ? "" : " | " + puzzleArchive.RestartReason;
                        log.Write($"[{now:hh\\:mm\\:ss}] 허풍선 {puzzleArchive.EpisodeAttempt}회차 | 새 미니게임 | 이전 글자는 사용하지 않음{fresh}");
                    }
                    if (puzzleOpen && puzzles.OpenError is string puzzleError && !puzzleOcrErrorLogged)
                    {
                        // 멈추지 않는다. 마감에 판독된 만큼(빈 자리는 '가')이라도 넣는다.
                        puzzleOcrErrorLogged = true;
                        log.Write($"[{now:hh\\:mm\\:ss}] 허풍선 글자 인식 오류가 났습니다. 멈추지 않고 마감에 읽은 만큼 넣습니다. {puzzleError}");
                    }
                    else if (!puzzleOpen)
                    {
                        puzzleOcrErrorLogged = false;
                    }

                    // 허풍선 판이 떠 있어도 본다. 12/7 01:27: 허풍선 시간이 다 되자 서버 연결이 끊겨 판 위에 확인 창이 떴는데
                    // 판이 멈춘 채 화면에 남아 이 검사를 건너뛰었고, 5시간 동안 멈춘 판에 '가가가가가가'를 넣었다(입력칸 0칸, 기록 영상 11GB).
                    // 판이 떠 있을 때는 잘못 걸려 멈추면 시간 초과가 되므로 1.5초 동안 계속 보여야 멈춘다.
                    TimeSpan confirmHold = puzzleOpen || squirrelOpen ? TimeSpan.FromMilliseconds(1500) : TimeSpan.FromMilliseconds(700);
                    if (hud.HasSystemConfirmDialog(normalized, squirrelOpen))
                    {
                        if (systemConfirmSince == TimeSpan.MinValue)
                        {
                            systemConfirmSince = now;
                        }
                        else if (now - systemConfirmSince >= confirmHold && !KeepWatching(now, "서버 연결 확인 창이 보입니다."))
                        {
                            input.ReleaseAll();
                            hotkey.ForcePause();
                            autoPaused = true;
                            disconnectPaused = true;
                            systemConfirmSince = TimeSpan.MinValue;
                            log.Write($"[{now:hh\\:mm\\:ss}] [자동 일시정지] 서버 연결 확인 창이 떠 있습니다{(puzzleOpen ? "(허풍선 판 위)" : squirrelOpen ? "(다람쥐 판 위)" : "")}. 판이 남아 있어도 자동 재개하지 않습니다. 직접 고른 뒤 F11로 재개하세요.");
                            if (puzzleOpen)
                            {
                                try
                                {
                                    string? closedRecord = puzzleArchive.FinishNow("접속끊김", "판 위에 서버 연결 확인 창이 떠 기록을 마감함");
                                    if (closedRecord is { Length: > 0 })
                                        log.Write($"[{now:hh\\:mm\\:ss}] 접속이 끊겨 허풍선 기록을 마감했습니다. {closedRecord}");
                                }
                                catch (Exception finishError)
                                {
                                    log.Write($"[{now:hh\\:mm\\:ss}] 허풍선 기록 마감 오류: {finishError.Message}");
                                }
                                puzzleEpisodeStart = TimeSpan.MinValue;
                            }
                            AlertSound.Play();
                            Thread.Sleep(100);
                            continue;
                        }
                        // 처음 본 프레임부터 키를 보내지 않는다. 0.7초를 기다리는 동안 Enter가 나가 확인을 누르면 안 된다.
                        input.ReleaseAll();
                        Thread.Sleep(100);
                        continue;
                    }
                    else
                    {
                        systemConfirmSince = TimeSpan.MinValue;
                    }

                    bool unknownDialog = !puzzleOpen
                        && !squirrelOpen
                        && !worldMap
                        && dialog == RepairDialog.None
                        && !returnConfirm
                        && map != WallAtlas.Smith
                        && (screen.IsDialogPanelOpen(normalized)
                            || (WallAtlas.IsWall(map) && hud.HasCenterParchmentDialog(normalized)));
                    // 허풍선 위에 수리 문구가 아닌 NPC 대화창(PREV/NEXT/QUIT)이 떠 있다. 이 창이 키보드를 잡아 입력칸에 아무것도 들어가지 않는다.
                    // 12/12 04:02: 수리 창 QUIT 클릭이 창이 닫히는 순간 뒤의 NPC에 들어가 대화창이 열렸고, 수리 문구가 아니라서 그대로 17초가 지나 접속이 끊겼다.
                    // 수리 창을 QUIT로 닫는 순간에도 글귀가 지워진 빈 두루마리가 한 프레임쯤 남는다(12/12 00:56, 03:43 판).
                    // 그걸 NPC 창으로 보고 바로 누르면 클릭이 닫힌 창 뒤의 NPC에 들어간다. 0.7초 넘게 계속 떠 있을 때만 NPC 창으로 본다.
                    bool npcPanelSeen = puzzleOpen
                        && !squirrelOpen
                        && dialog == RepairDialog.None
                        && screen.IsDialogPanelOpen(normalized);
                    if (!npcPanelSeen)
                        npcPanelSince = TimeSpan.MinValue;
                    else if (npcPanelSince == TimeSpan.MinValue)
                        npcPanelSince = now;
                    bool npcDialogOverPuzzle = npcPanelSeen && now - npcPanelSince >= TimeSpan.FromMilliseconds(700);

                    if (unknownDialog)
                    {
                        if (unknownDialogSince == TimeSpan.MinValue)
                            unknownDialogSince = now;
                        else if (now - unknownDialogSince >= TimeSpan.FromMilliseconds(700) && !KeepWatching(now, "수리 창 외의 팝업/대화창이 보입니다."))
                        {
                            input.ReleaseAll();
                            hotkey.ForcePause();
                            autoPaused = true;
                            unknownDialogSince = TimeSpan.MinValue;
                            log.Write($"[{now:hh\\:mm\\:ss}] [자동 일시정지] 수리 창 외의 팝업/대화창이 감지되어 이동을 멈추고 일시정지합니다. 직접 처리한 뒤 게임 창에서 F11 키를 눌러 재개하세요.");
                            AlertSound.Play();
                            Thread.Sleep(100);
                            continue;
                        }
                    }
                    else
                    {
                        unknownDialogSince = TimeSpan.MinValue;
                    }

                    if (worldMap || dialog != RepairDialog.None || returnConfirm || smithyDialog != SmithyDialogState.None || unknownDialog || puzzleOpen || squirrelOpen || puzzleArchive.Capturing)
                    {
                        lastKnownMap = null;
                        lastKnownX = null;
                        lastKnownY = null;
                        lastKnownAt = TimeSpan.MinValue;
                    }
                    else if (map is not null && x is not null && y is not null)
                    {
                        lastKnownMap = map;
                        lastKnownX = x;
                        lastKnownY = y;
                        lastKnownAt = now;
                    }
                    else if (lastKnownAt != TimeSpan.MinValue && now - lastKnownAt <= TimeSpan.FromMilliseconds(600))
                    {
                        map ??= lastKnownMap;
                        x ??= lastKnownX;
                        y ??= lastKnownY;
                    }

                    int walkableCount = 0;
                    int blockedScanCount = 0;
                    bool largeOverlay = false;
                    if (map is not null
                        && WallAtlas.IsWall(map)
                        && x is int px
                        && y is int py
                        && !worldMap
                        && dialog == RepairDialog.None
                        && !returnConfirm
                        && !unknownDialog
                        && !puzzleOpen
                        && !squirrelOpen
                        && !puzzleArchive.Capturing)
                    {
                        List<TileScan> scans = vision.Scan(normalized, map, px, py);
                        largeOverlay = vision.HasLargeOverlay;
                        if (!largeOverlay)
                        {
                            pilot.ObserveTerrain(map, scans, now);
                            foreach (TileScan scan in scans)
                            {
                                if (scan.Walkable)
                                    walkableCount++;
                                else
                                    blockedScanCount++;
                            }
                        }
                        if (walkableCount + blockedScanCount == 0
                            && vision.LastSkipReason.StartsWith("대화창", StringComparison.Ordinal))
                        {
                            if (dialogFreezeMap != map || dialogFreezeX != px || dialogFreezeY != py || dialogFreezeSince == TimeSpan.MinValue)
                            {
                                dialogFreezeMap = map;
                                dialogFreezeX = px;
                                dialogFreezeY = py;
                                dialogFreezeSince = now;
                            }
                            else if (now - dialogFreezeSince >= TimeSpan.FromSeconds(2) && !KeepWatching(now, "같은 자리에서 대화창이 2초 넘게 남아 있습니다."))
                            {
                                input.ReleaseAll();
                                hotkey.ForcePause();
                                autoPaused = true;
                                dialogFreezeSince = TimeSpan.MinValue;
                                log.Write($"[{now:hh\\:mm\\:ss}] [자동 일시정지] 같은 자리에서 대화창이 2초 이상 남아 이동을 멈춥니다. 창을 닫은 뒤 F11 키를 눌러 재개하세요.");
                                AlertSound.Play();
                                Thread.Sleep(100);
                                continue;
                            }
                        }
                        else
                        {
                            dialogFreezeSince = TimeSpan.MinValue;
                        }
                    }
                    else
                    {
                        dialogFreezeSince = TimeSpan.MinValue;
                    }

                    if (largeOverlay)
                    {
                        if (overlayPopupSince == TimeSpan.MinValue)
                            overlayPopupSince = now;
                        else if (now - overlayPopupSince >= TimeSpan.FromMilliseconds(500) && !KeepWatching(now, "화면 중앙에 미확인 팝업이 보입니다."))
                        {
                            input.ReleaseAll();
                            hotkey.ForcePause();
                            autoPaused = true;
                            overlayPopupSince = TimeSpan.MinValue;
                            log.Write($"[{now:hh\\:mm\\:ss}] [자동 일시정지] 화면 중앙에 미확인 팝업/허풍선 창({vision.LastOverlayReason})이 감지되어 이동을 즉시 멈추고 일시정지합니다. 직접 처리한 뒤 게임 창에서 F11 키를 눌러 재개하세요.");
                            AlertSound.Play();
                            Thread.Sleep(100);
                            continue;
                        }
                    }
                    else
                    {
                        overlayPopupSince = TimeSpan.MinValue;
                    }

                    if (!worldMap
                        && dialog == RepairDialog.None
                        && !returnConfirm
                        && smithyDialog == SmithyDialogState.None
                        && !unknownDialog
                        && !largeOverlay
                        && !puzzleOpen
                        && !squirrelOpen
                        && !puzzleArchive.Capturing
                        && map is null
                        && x is null
                        && y is null)
                    {
                        if (hudLostSince == TimeSpan.MinValue)
                            hudLostSince = now;
                        else if (now - hudLostSince >= TimeSpan.FromSeconds(5) && !KeepWatching(now, "게임 화면/좌표 HUD가 5초 넘게 안 보입니다."))
                        {
                            input.ReleaseAll();
                            hotkey.ForcePause();
                            autoPaused = true;
                            hudLostSince = TimeSpan.MinValue;
                            log.Write($"[{now:hh\\:mm\\:ss}] [자동 일시정지] 게임 화면/좌표 HUD가 5초 이상 사라졌습니다(연결 끊김 또는 대형 팝업 의심). 화면을 확인한 뒤 F11 키를 눌러 재개하세요.");
                            AlertSound.Play();
                            Thread.Sleep(100);
                            continue;
                        }
                    }
                    else
                    {
                        hudLostSince = TimeSpan.MinValue;
                    }

                    counter.Observe(screen, normalized, now);
                    if (map is not null && !worldMap && dialog == RepairDialog.None && !returnConfirm && !unknownDialog && !largeOverlay && !puzzleOpen && !squirrelOpen && !puzzleArchive.Capturing)
                        counter.ObserveStock(stock, now, allowAutoCancel: !pilot.IsSupplying || !pilot.InBuyPhase);
                    if (map == WallAtlas.Guknae && stock == BrickStock.Absent && !counter.NeedsBricks)
                    {
                        if (townEmptySince == TimeSpan.MinValue)
                            townEmptySince = now;
                        else if (now - townEmptySince >= TimeSpan.FromSeconds(2))
                            counter.EnsureSupply(now);
                    }
                    else
                    {
                        townEmptySince = TimeSpan.MinValue;
                    }

                    bool unknownInterior = map is null
                        && x is <= 20
                        && y is <= 20
                        && hud.LastDiagnostic.StartsWith("제목:", StringComparison.Ordinal)
                        && !hud.LastDiagnostic.StartsWith("제목:-", StringComparison.Ordinal);
                    // 미니게임이 다 끝난 뒤에만 국내성으로 간다(판 도중에 멈추거나 자리를 뜨지 않는다).
                    bool minigameBusy = puzzleOpen || puzzleArchive.Capturing || squirrelOpen;
                    if (puzzleGuardPending && !minigameBusy)
                    {
                        puzzleGuardPending = false;
                        if (!pilot.Retreating)
                        {
                            pilot.RequestRetreat();
                            puzzleGuardStartedAt = now;
                            log.Write($"[{now:hh\\:mm\\:ss}] [허풍선 경계] 국내성비서를 사용합니다.");
                            AlertSound.PlayPing();
                        }
                    }
                    (int X, int Y)? guknaeSecretary = null;
                    if ((counter.NeedsBricks || pilot.Retreating) && screen.TryFindGuknaeSecretary(normalized, out int secretaryX, out int secretaryY))
                        guknaeSecretary = (secretaryX, secretaryY);
                    var view = new FieldView(
                        map,
                        x,
                        y,
                        counter.NeedsBricks,
                        UiBlocked: unknownDialog || largeOverlay,
                        now,
                        RepairDialogOpen: dialog != RepairDialog.None,
                        NpcDialogOverPuzzle: npcDialogOverPuzzle,
                        WorldMapOpen: worldMap,
                        SmithyDialog: smithyDialog,
                        Stock: stock,
                        ReturnConfirmOpen: returnConfirm,
                        PuzzleOpen: puzzleOpen || puzzleArchive.Capturing,
                        SquirrelOpen: squirrelOpen,
                        UnknownInterior: unknownInterior,
                        GuknaeSecretaryAt: guknaeSecretary);

                    FieldCommand command = pilot.Decide(view);
                    if (!options.DryRun && pilot.Retreating && !puzzleGuardPaused && !minigameBusy
                        && (pilot.RetreatArrived || now - puzzleGuardStartedAt >= TimeSpan.FromSeconds(60)))
                    {
                        input?.ReleaseAll();
                        hotkey.ForcePause();
                        autoPaused = true;
                        puzzleGuardPaused = true;
                        puzzleGuardAlarmAt = clock.Elapsed;
                        puzzleGuardAlarms = 1;
                        log.Write(pilot.RetreatArrived
                            ? $"[{now:hh\\:mm\\:ss}] [일시정지] [허풍선 경계] 국내성에 도착해 멈췄습니다. 확인 뒤 F11로 다시 켜면 만리장성으로 돌아갑니다."
                            : $"[{now:hh\\:mm\\:ss}] [일시정지] [허풍선 경계] 60초 안에 국내성에 도착하지 못해 그 자리에서 멈췄습니다(국내성비서 확인 필요). F11로 다시 켜세요.");
                        AlertSound.Play();
                        continue;
                    }
                    // 미니게임이 떠 있는 동안은 구매 멈춤을 미룬다(멈추면 자동 재개와 번갈아 판을 처리하지 못한다).
                    if (!options.DryRun && pilot.PurchaseNeedsUser && !puzzleOpen && !puzzleArchive.Capturing && !squirrelOpen)
                    {
                        input?.ReleaseAll();
                        hotkey.ForcePause();
                        autoPaused = true;
                        log.Write($"[{now:hh\\:mm\\:ss}] [일시정지] 벽돌 수량이 입력되지 않았습니다. 수량 칸에 100을 직접 입력한 뒤 F11로 재개하세요.");
                        AlertSound.Play();
                        continue;
                    }
                    if (wasInBuy && !pilot.InBuyPhase)
                        counter.MarkSupplied();
                    wasInBuy = pilot.InBuyPhase;

                    bool focused = IsTargetFront(targetWindow);
                    if (!focused && !options.DryRun && !warnedFocus)
                    {
                        warnedFocus = true;
                        log.Write("[포커스 대기] 게임 창이 활성 상태가 아니라 키 입력을 잠시 보류합니다.");
                    }
                    else if (focused)
                    {
                        warnedFocus = false;
                    }

                    input.Apply(command);
                    bool repairBlocksPuzzle = dialog != RepairDialog.None || npcDialogOverPuzzle;
                    if (squirrelOpen && repairBlocksPuzzle)
                        squirrelCovered = true;
                    else if (squirrelCovered && squirrelOpen)
                    {
                        // 수리 창이 도토리를 가린 시간은 18초에서 빼지 않는다. 창이 닫힌 뒤부터 다시 센다.
                        squirrelCovered = false;
                        squirrelWaitSince = now;
                    }
                    else if (!squirrelOpen)
                        squirrelCovered = false;
                    if (!puzzleOpen)
                    {
                        puzzleRepairHold = TimeSpan.Zero;
                        puzzleRepairSince = TimeSpan.MinValue;
                        puzzleRepairLogged = false;
                    }
                    else if (repairBlocksPuzzle)
                    {
                        if (puzzleRepairSince == TimeSpan.MinValue)
                            puzzleRepairSince = now;
                        if (!puzzleRepairLogged)
                        {
                            puzzleRepairLogged = true;
                            log.Write(npcDialogOverPuzzle
                                ? $"[{now:hh\\:mm\\:ss}] 허풍선 위에 NPC 대화창이 열려 먼저 QUIT로 닫습니다(닫힐 때까지 넣지 않음)."
                                : $"[{now:hh\\:mm\\:ss}] 허풍선 중 수리 창이 열려 수리를 먼저 넘깁니다.");
                        }
                    }
                    else if (puzzleRepairSince != TimeSpan.MinValue)
                    {
                        puzzleRepairHold += now - puzzleRepairSince;
                        puzzleRepairSince = TimeSpan.MinValue;
                        puzzleRepairLogged = false;
                    }
                    TimeSpan puzzleAge = now - puzzles.OpenedAt - puzzleRepairHold;
                    if (puzzleRepairSince != TimeSpan.MinValue)
                        puzzleAge -= now - puzzleRepairSince;

                    if (input is not null
                        && !repairBlocksPuzzle
                        && squirrels.TryGetClick(out int squirrelX, out int squirrelY, out string squirrelDetail)
                        && (focused || options.DryRun))
                    {
                        log.Write($"[{now:hh\\:mm\\:ss}] 다람쥐 야바위 클릭 ({squirrelX},{squirrelY}) | {squirrelDetail}");
                        log.Write($"[{now:hh\\:mm\\:ss}] 다람쥐 캡처 통계 | {PumpStats(now)}");
                        if (input.ClickScreen(squirrelX, squirrelY) || options.DryRun)
                        {
                            squirrels.ConfirmClick();
                            squirrelWaitSince = now;
                            squirrelClickAt = now;
                            squirrelAfterShot = 0;
                            squirrelLastClickAt = now;
                            squirrelLastX = squirrelX;
                            squirrelLastY = squirrelY;
                            SaveSquirrelSample(normalized, squirrelX, squirrelY, squirrelDetail);
                        }
                        else
                        {
                            log.Write($"[{now:hh\\:mm\\:ss}] 다람쥐 클릭이 나가지 않았습니다(게임 창이 앞에 없거나 화면 밖). 다시 누릅니다. ({squirrelX},{squirrelY}) {input.LastClickNote}");
                        }
                    }
                    else if (input is not null
                        && squirrelOpen
                        && squirrels.ClickCount == 0
                        && (!repairBlocksPuzzle || now - squirrels.OpenedAt >= SquirrelRepairGiveUp)
                        && SquirrelTooLate(squirrels, now, out string lateWhy))
                    {
                        // 멈추지 않는다. 시간 초과보다 틀린 클릭이 낫다. 결과는 클릭 뒤 사진과 다람쥐 영상으로 남는다.
                        // 판은 열린 뒤 약 30초에 끝난다(23:14 판: 열림 +27초에 남은시간 3초). 섞임은 보통 6초라
                        // 섞임 시작 8.5초 뒤, 또는 열린 지 20초가 지나도 못 고르면 그때 가장 그럴듯한 자리를 누른다.
                        squirrelWaitSince = TimeSpan.MinValue;
                        if (!focused && !options.DryRun)
                            input.BringToFront();
                        // 수리 창이 22초가 넘도록 안 닫히면(QUIT/NEXT로 안 닫히는 창) 창을 무시하고 가려지지 않은 1번 자리를 누른다.
                        if (squirrels.TryGetFallbackClick(out int lastX, out int lastY, out string lastDetail, leftOnly: repairBlocksPuzzle))
                        {
                            log.Write($"[{now:hh\\:mm\\:ss}] 다람쥐 {lateWhy} 확실한 자리가 없어 마지막 클릭 ({lastX},{lastY}) | {lastDetail}");
                            log.Write($"[{now:hh\\:mm\\:ss}] 다람쥐 캡처 통계 | {PumpStats(now)}");
                            if (input.ClickScreen(lastX, lastY) || options.DryRun)
                            {
                                squirrels.ConfirmClick();
                                squirrelWaitSince = now;
                                squirrelClickAt = now;
                                squirrelAfterShot = 0;
                                squirrelLastClickAt = now;
                                squirrelLastX = lastX;
                                squirrelLastY = lastY;
                                SaveSquirrelSample(normalized, lastX, lastY, lastDetail, "-마지막클릭");
                            }
                            else
                            {
                                log.Write($"[{now:hh\\:mm\\:ss}] 다람쥐 마지막 클릭이 나가지 않았습니다(게임 창이 앞에 없거나 화면 밖). 다음 프레임에 다시 누릅니다. ({lastX},{lastY}) {input.LastClickNote}");
                            }
                        }
                        else
                        {
                            log.Write($"[{now:hh\\:mm\\:ss}] 다람쥐 마지막 클릭 자리를 정하지 못했습니다. {squirrels.Status}");
                        }
                    }
                    // 클릭이 받아지면 0.8초 안에 판 글귀가 사라진다(12/5 19:15, 19:38, 21:11, 23:14, 23:37 모두).
                    // 2초가 지나도 판이 그대로면 클릭이 게임에 닿지 않은 것이다. 같은 자리를 최대 2번 더 누른다.
                    if (squirrels.JustOpened)
                    {
                        squirrelRetryClicks = 0;
                        squirrelLastClickAt = TimeSpan.MinValue;
                    }
                    if (input is not null
                        && squirrelOpen
                        && squirrels.ClickCount >= 1
                        && squirrelRetryClicks < 2
                        && squirrelLastClickAt != TimeSpan.MinValue
                        && now - squirrelLastClickAt >= TimeSpan.FromSeconds(2)
                        && !repairBlocksPuzzle)
                    {
                        squirrelLastClickAt = now;
                        if (!focused && !options.DryRun)
                            input.BringToFront();
                        bool resent = input.ClickScreen(squirrelLastX, squirrelLastY);
                        if (resent)
                            squirrelRetryClicks++;
                        log.Write($"[{now:hh\\:mm\\:ss}] 다람쥐 클릭 뒤 2초가 지나도 판이 그대로라 같은 자리를 다시 누릅니다 ({squirrelLastX},{squirrelLastY}) | {(resent ? $"재클릭 {squirrelRetryClicks}회" : "클릭이 나가지 않음")}");
                    }
                    // 허풍선: 멈추지 않는다. 판이 열려 있는 동안 어떻게든 답을 넣고 결과(성공/실패)를 받아 기록한다.
                    string? puzzleAnswer = null;
                    string puzzleDetail = "";
                    string puzzleKind = "";
                    // 판 전체 시계로 비상 마감을 건다. 회차마다 15초를 다시 세면 3회차는 60초 안에 못 넣는다.
                    TimeSpan episodeAge = puzzleEpisodeStart == TimeSpan.MinValue ? TimeSpan.Zero : now - puzzleEpisodeStart;
                    bool episodeForce = puzzleOpen && episodeAge >= PuzzleEpisodeForce;
                    bool roundLate = puzzleAge >= PuzzleDeadline
                        || (episodeAge >= PuzzleEpisodeSoft && puzzleAge >= TimeSpan.FromSeconds(4))
                        || episodeForce
                        || puzzleTimeUrgent;
                    // 수리 창이 판을 막고 있어도 판 46초가 넘었거나 남은시간이 마감이면 그대로 넣는다(입력칸은 수리 창 아래쪽에 있다).
                    // NPC 대화창은 마감이어도 넣지 않는다. 키보드를 잡고 있어 칸에 안 들어가고, 넣는 1~2초 동안 QUIT를 못 누른다(12/12 04:02).
                    bool puzzleBlocked = (repairBlocksPuzzle && !episodeForce && !puzzleTimeUrgent) || npcDialogOverPuzzle;
                    int puzzleTries = episodeAge >= PuzzleEpisodeOneTry ? 1 : episodeAge >= PuzzleEpisodeForce ? 2 : 3;
                    // 남은시간이 짧으면 한 번에 넣는다(한 번 더 치는 데 약 5초).
                    if (puzzleTimeUrgent || (puzzleSecondsLeft >= 0 && puzzleSecondsLeft <= PuzzleClock.SubmitSecondsLeft))
                        puzzleTries = 1;
                    else if (puzzleClock.Short)
                        puzzleTries = puzzleSecondsLeft >= 12 ? Math.Min(puzzleTries, 2) : 1;
                    else if (puzzleSecondsLeft >= 0 && puzzleSecondsLeft <= 12)
                        puzzleTries = Math.Min(puzzleTries, 2);
                    string lateLabel = puzzleTimeUrgent
                        ? (puzzleSecondsLeft >= 0 ? $"남은시간 {puzzleSecondsLeft}초 마감" : $"{puzzleClock.First}초 판 마감")
                        : puzzleAge >= PuzzleDeadline
                        ? $"{PuzzleDeadline.TotalSeconds:0}초 마감"
                        : $"판 {episodeAge.TotalSeconds:0}초 비상 마감";
                    if (input is not null && puzzleOpen && !puzzleBlocked && puzzleArchive.CanAutoType)
                    {
                        if (puzzles.TryCommittedAnswer(now, out string committed, out string committedDetail))
                        {
                            puzzleAnswer = committed;
                            puzzleDetail = committedDetail;
                            puzzleKind = "입력";
                        }
                        else if (roundLate)
                        {
                            // 이 회차 합성 판독이 뒤에서 돌고 있으면 잠깐 기다려 결과를 쓴다(12/9 20:09 판 2회차는 0.3초 차이로 맞는 판독을 버렸다).
                            // 합성이 아직 하나도 없으면 0.9초, 있으면 0.5초까지. 남은시간이 3초 이하면 0.4초까지만.
                            double waitLimit = puzzleSecondsLeft is >= 0 and <= PuzzleClock.ShortSubmitSecondsLeft ? 0.4 : puzzles.HasComposite ? 0.5 : 0.9;
                            if (puzzles.WaitBackground(TimeSpan.FromSeconds(waitLimit), out double waited))
                                log.Write($"[{clock.Elapsed:hh\\:mm\\:ss}] 허풍선 마감 때 돌던 합성 판독을 {waited:0.00}초 기다려 받았습니다.");
                            if (puzzles.TryCurrentAnswer(now, out string current, out string currentDetail))
                            {
                                puzzleAnswer = current;
                                puzzleDetail = currentDetail;
                                puzzleKind = $"{lateLabel} 입력";
                            }
                            else if (puzzles.TryBestGuess(out string best, out string bestDetail))
                            {
                                puzzleAnswer = best;
                                puzzleDetail = "확정 전 | " + bestDetail;
                                puzzleKind = $"{lateLabel}, 확정 전 입력";
                            }
                            else
                            {
                                puzzleAnswer = puzzles.FallbackAnswer(out puzzleDetail);
                                puzzleKind = $"{lateLabel}, 판독 부족 채운 답 입력";
                            }
                        }
                    }

                    if (puzzleAnswer is not null && input is not null)
                    {
                        if (!focused && !options.DryRun)
                            log.Write($"[{now:hh\\:mm\\:ss}] 허풍선 게임 창이 앞에 없어 창을 앞으로 가져와 넣습니다.");
                        log.Write($"[{now:hh\\:mm\\:ss}] 허풍선 {puzzleArchive.EpisodeAttempt}회차 {puzzleKind} {puzzleAnswer} | 판독 {puzzleAge.TotalSeconds:0.0}초 | 판 {episodeAge.TotalSeconds:0}초 | {puzzleDetail}");
                        // 방금 화면에서 입력칸이 비어 있으면 넣기 전에 백스페이스를 보내지 않는다(제출 시간 줄이기).
                        input.PuzzleFieldKnownEmpty = PuzzleField.CountCells(normalized) == 0;
                        PuzzleSend sent = SendPuzzleAnswer(puzzleAnswer, 0, out string sendNote, out PuzzleAfterOk sentAfter, puzzleTries);
                        log.Write($"[{clock.Elapsed:hh\\:mm\\:ss}] 허풍선 {sendNote} | 걸린 시간(초) {sendTiming.Trim()}");
                        puzzleArchive.NoteAutoTyped(puzzleAnswer, $"{sent} | {sendNote} | {puzzleDetail}");
                        puzzleDeliverAnswer = puzzleAnswer;
                        puzzleDeliverAt = clock.Elapsed;
                        puzzleDeliverAttempt = puzzles.OpenAttempt;
                        puzzleDeliverSends = 1;
                        puzzleDeliverResult = sent;
                        if (sentAfter == PuzzleAfterOk.Cleared || sent == PuzzleSend.Retried)
                            puzzleRestartCheckAt = clock.Elapsed + TimeSpan.FromSeconds(puzzleClock.Short ? 1.2 : 2.5);
                    }
                    else if (!puzzleOpen)
                    {
                        puzzleDeliverAnswer = null;
                        puzzleDeliverSends = 0;
                        puzzleRestartCheckAt = TimeSpan.MinValue;
                    }

                    // OK 뒤 입력칸이 비었거나 RETRY를 눌렀는데 실패 횟수 변화를 못 봤으면, 새 글자로 다시 읽는다.
                    if (puzzleOpen
                        && puzzleRestartCheckAt != TimeSpan.MinValue
                        && clock.Elapsed >= puzzleRestartCheckAt)
                    {
                        puzzleRestartCheckAt = TimeSpan.MinValue;
                        if (puzzles.OpenAttempt == puzzleDeliverAttempt)
                        {
                            log.Write($"[{now:hh\\:mm\\:ss}] 허풍선 제출 뒤 입력칸이 비었는데 실패 횟수 변화를 못 봤습니다. 새 글자로 보고 다시 읽습니다.");
                            puzzles.ForceRestart(now);
                        }
                    }

                    // 같은 회차인데 판이 그대로면(제출이 안 받아졌거나 반응을 못 봤으면) 방식을 바꿔 계속 넣는다.
                    if (input is not null
                        && puzzleOpen
                        && !puzzleBlocked
                        && puzzleDeliverSends >= 1
                        && puzzleDeliverAnswer is not null
                        && puzzles.OpenAttempt == puzzleDeliverAttempt
                        && puzzleRestartCheckAt == TimeSpan.MinValue
                        && clock.Elapsed - puzzleDeliverAt >= (puzzleDeliverResult == PuzzleSend.Sent ? TimeSpan.FromSeconds(6) : TimeSpan.FromSeconds(1)))
                    {
                        string again = puzzles.TryCurrentAnswer(now, out string latest, out _) ? latest : puzzleDeliverAnswer;
                        int escalation = puzzleDeliverSends;
                        string why = puzzleDeliverResult == PuzzleSend.Sent
                            ? "제출 뒤 6초 동안 판과 실패 횟수가 그대로"
                            : $"앞 제출 결과 {puzzleDeliverResult}";
                        log.Write($"[{now:hh\\:mm\\:ss}] 허풍선 {puzzleArchive.EpisodeAttempt}회차 {escalation + 1}번째 제출 | {why} | {again}");
                        PuzzleSend resent = SendPuzzleAnswer(again, escalation, out string resendNote, out PuzzleAfterOk resentAfter, puzzleTries);
                        log.Write($"[{clock.Elapsed:hh\\:mm\\:ss}] 허풍선 {resendNote}");
                        puzzleDeliverAnswer = again;
                        puzzleDeliverAt = clock.Elapsed;
                        puzzleDeliverSends++;
                        puzzleDeliverResult = resent;
                        if (resentAfter == PuzzleAfterOk.Cleared || resent == PuzzleSend.Retried)
                            puzzleRestartCheckAt = clock.Elapsed + TimeSpan.FromSeconds(puzzleClock.Short ? 1.2 : 2.5);
                    }

                    bool shouldLog = command.Reason != lastReason
                        || command.Hold != lastHold
                        || command.Tap is not null
                        || command.Click is not null
                        || map != lastLoggedMap
                        || lastHeartbeatAt == TimeSpan.MinValue
                        || now - lastHeartbeatAt >= TimeSpan.FromSeconds(1);

                    if (shouldLog)
                    {
                        lastReason = command.Reason;
                        lastHold = command.Hold;
                        lastLoggedMap = map;
                        lastHeartbeatAt = now;
                        string coord = x is int cx && y is int cy ? $"{cx},{cy}" : "-";
                        string keyText = command.Click is ClickTarget clk
                            ? $"Click({clk.X},{clk.Y})"
                            : command.Tap is FieldKey tap
                                ? $"Tap:{tap}"
                                : command.Hold is FieldKey hold
                                    ? $"Hold:{hold}{(command.Dash ? "+Dash" : "")}"
                                    : "None";
                        string focusTag = focused || options.DryRun ? "" : " [비활성창]";
                        string scanTag = walkableCount + blockedScanCount > 0 ? $" | 길:{walkableCount}/벽:{blockedScanCount}" : "";
                        string adjTag = map is not null && WallAtlas.IsWall(map) && x is int wallX && y is int wallY
                            ? $" | 주변:{pilot.DescribeAdjacent(map, wallX, wallY, now)}"
                            : "";
                        string visionSkipTag = walkableCount + blockedScanCount == 0 && !string.IsNullOrEmpty(vision.LastSkipReason)
                            ? $" | 시야:{vision.LastSkipReason}"
                            : "";
                        string hudDiagTag = (map is null || x is null || y is null) && !worldMap && !string.IsNullOrEmpty(hud.LastDiagnostic)
                            ? $" | HUD:{hud.LastDiagnostic}"
                            : "";
                        log.Write($"[{now:hh\\:mm\\:ss}] {map ?? (worldMap ? "지역지도" : "미확인")} ({coord}) | {keyText} | 목표:{pilot.CurrentTargetSummary} | 재고:{stock} | 막힘:{pilot.LearnedBlockedCount}{adjTag}{scanTag}{visionSkipTag}{hudDiagTag}{focusTag} | {command.Reason}");
                    }
                }
                catch (Exception tickError)
                {
                    input.ReleaseAll();
                    log.WriteError($"[프레임 처리 예외] {tickError}");
                    Thread.Sleep(250);
                }

                hotkeyWatcher.SleepInterruptible(puzzleBusy ? 20 : 100, cts.Token);
            }
        }
        finally
        {
            input?.Dispose();
            framePump?.Dispose();
            capturer?.Dispose();
            counter.Complete();
        }

        log.Write($"실시간 종료 | 벽돌 {counter.Consumed}개 소모 | 재구매 {counter.Refills}회");
        return 0;
    }

    // 다람쥐 판 위 수리 창이 이 시간까지 안 닫히면 창을 무시하고 마지막 클릭을 한다.
    private static readonly TimeSpan SquirrelRepairGiveUp = TimeSpan.FromSeconds(22);

    private static bool SquirrelTooLate(SquirrelTracker squirrels, TimeSpan now, out string why)
    {
        why = "";
        if (squirrels.ShuffleStartedAt != TimeSpan.MinValue && now - squirrels.ShuffleStartedAt >= TimeSpan.FromSeconds(8.5))
        {
            why = $"섞임 시작 {(now - squirrels.ShuffleStartedAt).TotalSeconds:0.0}초가 지나도";
            return true;
        }
        if (now - squirrels.OpenedAt >= TimeSpan.FromSeconds(20))
        {
            why = $"판이 열린 지 {(now - squirrels.OpenedAt).TotalSeconds:0.0}초가 지나도";
            return true;
        }
        return false;
    }

    // 허풍선 판은 60초다. 15초까지 확정되지 않으면 그때의 답을 넣어, 막혀도 다시 넣을 시간을 남긴다.
    private static readonly TimeSpan PuzzleDeadline = TimeSpan.FromSeconds(15);
    // 판 전체 시계(감지부터). 60초는 1~3회차를 합친 시간이다.
    // 38초가 넘으면 회차 판독 4초만 지나도 넣고, 46초가 넘으면 수리 창이 있어도 바로 넣는다(한 제출 안의 시도는 2번).
    // 52초가 넘으면 시도 1번으로 OK까지 누른다.
    private static readonly TimeSpan PuzzleEpisodeSoft = TimeSpan.FromSeconds(38);
    private static readonly TimeSpan PuzzleEpisodeForce = TimeSpan.FromSeconds(46);
    private static readonly TimeSpan PuzzleEpisodeOneTry = TimeSpan.FromSeconds(52);
    private static readonly TimeSpan PuzzleEpisodeStale = TimeSpan.FromSeconds(70);

    // 판독은 모두 1920×1080 기준이다.
    // Windows: 게임 화면이 다른 크기(창 모드, 1920×1080이 아닌 모니터의 전체 화면 등)면 1920×1080으로 늘이거나 줄인다.
    //   클릭은 WinBridge.TryMapPoint가 같은 비율로 되돌린다. 예전에는 가운데만 잘라 붙이고 클릭은 비율로 보내서 둘이 어긋났다.
    // 맥: 창을 1920×1080으로 맞춘 뒤 찍으므로(mac_fit) 크기가 다를 때만 예전처럼 위·가운데에 붙인다(맥에서 시험한 동작 그대로).
    private static Mat PlaceFrame(Mat raw, Mat destination)
    {
        if (raw.Width == 1920 && raw.Height == 1080)
            return raw;

        if (!OperatingSystem.IsMacOS())
        {
            InterpolationFlags interpolation = raw.Width > 1920 || raw.Height > 1080 ? InterpolationFlags.Area : InterpolationFlags.Linear;
            Cv2.Resize(raw, destination, new Size(1920, 1080), 0, 0, interpolation);
            return destination;
        }

        destination.Create(1080, 1920, MatType.CV_8UC3);
        destination.SetTo(new Scalar(0, 0, 0));
        int width = Math.Min(raw.Width, 1920);
        int height = Math.Min(raw.Height, 1080);
        int sourceX = raw.Width > 1920 ? (raw.Width - 1920) / 2 : 0;
        int destX = raw.Width < 1920 ? (1920 - raw.Width) / 2 : 0;
        using var source = new Mat(raw, new Rect(sourceX, 0, width, height));
        using var target = new Mat(destination, new Rect(destX, 0, width, height));
        source.CopyTo(target);
        return destination;
    }

    private static bool IsTargetFront(nint targetWindow) =>
        targetWindow == 0 || (OperatingSystem.IsMacOS() ? MacBridge.IsFront(targetWindow) : WinBridge.IsFront(targetWindow));

    // --capture-bench: 게임 창을 30번 찍어 평균 시간을 잰다. 클릭이나 키 입력은 보내지 않는다.
    public static int CaptureBench()
    {
        nint window = FindTargetWindow(null);
        if (window == 0)
        {
            Console.Error.WriteLine("게임 창을 찾지 못했습니다.");
            return 1;
        }
        using var capturer = new WindowCapturer(window);
        using var frame = new Mat();
        var clock = Stopwatch.StartNew();
        int ok = 0;
        for (int i = 0; i < 30; i++)
            ok += capturer.TryCapture(frame) ? 1 : 0;
        Console.WriteLine($"캡처 {ok}/30 평균 {clock.Elapsed.TotalMilliseconds / 30:0.0}ms 크기 {frame.Width}x{frame.Height} | {DescribeClientRect(window)}");
        return ok == 30 ? 0 : 4;
    }

    // --where (Windows): 게임 창 위치·배율과, 1920 좌표가 화면 어디를 누르게 되는지 보여 준다. 입력은 보내지 않는다.
    public static int WhereWindows()
    {
        WinBridge.EnableDpiAwareness();
        nint window = FindTargetWindow(null);
        if (window == 0)
        {
            Console.WriteLine("실패 게임 창을 찾지 못했습니다.");
            return 4;
        }
        Console.WriteLine($"게임 창 {GetWindowTitle(window)} | {DescribeClientRect(window)}");
        using var frame = new Mat();
        using var capturer = new WindowCapturer(window);
        if (!capturer.TryCapture(frame) || frame.Empty())
        {
            Console.WriteLine("실패 게임 창을 캡처하지 못했습니다.");
            return 4;
        }
        int status = 0;
        foreach ((string label, int x, int y) in new[] { ("다람쥐 예시", 851, 461), ("허풍선 입력칸", 860, 932), ("허풍선 OK", 644, 987), ("화면 왼쪽 위", 0, 0), ("화면 오른쪽 아래", 1919, 1079) })
        {
            if (!WinBridge.TryMapPoint(window, x, y, out int screenX, out int screenY))
            {
                Console.WriteLine($"실패 {label} ({x},{y}) 좌표를 구하지 못했습니다.");
                status = 4;
                continue;
            }
            Console.WriteLine($"{label} ({x},{y}) -> 화면 ({screenX},{screenY})");
        }
        Console.WriteLine($"캡처 {frame.Width}x{frame.Height} | 초점 {(WinBridge.IsFront(window) ? "게임 창" : "다른 창")}");
        return status;
    }

    public static int Snapshot()
    {
        WinBridge.EnableDpiAwareness();
        nint window = FindTargetWindow(null);
        if (window == 0)
        {
            Console.Error.WriteLine("게임 창을 찾지 못했습니다.");
            return 1;
        }

        if (OperatingSystem.IsMacOS())
        {
            Console.WriteLine(MacBridge.Fit(window));
            Thread.Sleep(700);
            nint fitted = FindTargetWindow(null);
            if (fitted != 0)
                window = fitted;
        }
        else if (OperatingSystem.IsWindows())
        {
            Console.WriteLine(WinBridge.Fit(window));
        }

        using var raw = new Mat();
        using var capturer = new WindowCapturer(window);
        if (!capturer.TryCapture(raw) || raw.Empty())
        {
            Console.Error.WriteLine($"캡처에 실패했습니다. {DescribeClientRect(window)}");
            return 1;
        }

        using var frame = new Mat();
        Mat normalized = PlaceFrame(raw, frame);

        using var hud = new HudReader();
        hud.Read(normalized, out string? map, out int? x, out int? y);
        string dir = Path.Combine(Directory.GetCurrentDirectory(), ".work", "live-capture");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "snapshot.png");
        Cv2.ImWrite(path, normalized);
        string coord = x is int cx && y is int cy ? $"{cx},{cy}" : "-";
        string diagnostic = hud.LastDiagnostic.Length > 0 ? $" | {hud.LastDiagnostic}" : "";
        Console.WriteLine($"캡처 {raw.Width}x{raw.Height} | 정규화 {normalized.Width}x{normalized.Height} | 맵 {map ?? "-"} | 좌표 {coord} | {DescribeClientRect(window)}{diagnostic}");
        Console.WriteLine(path);
        return map is null ? 3 : 0;
    }

    private static bool WindowOpen(nint window) =>
        OperatingSystem.IsMacOS() ? MacBridge.IsAlive(window) : IsWindow(window);

    private static nint FindTargetWindow(string? titleFilter)
    {
        if (OperatingSystem.IsMacOS())
            return MacBridge.Find(titleFilter);

        nint consoleWindow = GetConsoleWindow();
        uint currentPid = (uint)Environment.ProcessId;

        bool IsCandidate(nint hWnd, out string title)
        {
            title = "";
            if (hWnd == 0 || hWnd == consoleWindow || !IsWindowVisible(hWnd))
                return false;
            GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == currentPid)
                return false;
            title = GetWindowTitle(hWnd);
            return !string.IsNullOrWhiteSpace(title);
        }

        int MatchPriority(string title)
        {
            if (!string.IsNullOrWhiteSpace(titleFilter))
                return title.Contains(titleFilter, StringComparison.OrdinalIgnoreCase) ? 0 : -1;

            for (int i = 0; i < DefaultWindowKeywords.Length; i++)
            {
                if (title.Contains(DefaultWindowKeywords[i], StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return -1;
        }

        nint fg = GetForegroundWindow();
        if (IsCandidate(fg, out string fgTitle) && MatchPriority(fgTitle) >= 0)
            return fg;

        nint bestWindow = 0;
        int bestPriority = int.MaxValue;
        EnumWindows((hWnd, _) =>
        {
            if (!IsCandidate(hWnd, out string title))
                return true;

            int priority = MatchPriority(title);
            if (priority >= 0 && priority < bestPriority)
            {
                bestPriority = priority;
                bestWindow = hWnd;
                if (priority == 0)
                    return false;
            }
            return true;
        }, 0);
        return bestWindow;
    }

    private static string DescribeClientRect(nint hWnd)
    {
        if (OperatingSystem.IsMacOS())
            return MacBridge.Describe(hWnd);
        if (hWnd == 0)
            return "(창 없음)";
        return WinBridge.Describe(hWnd);
    }

    private static readonly double[] SquirrelAfterSeconds = [0.3, 0.8, 1.5, 3.0];

    // suffix가 붙은 파일은 이름이 yyyyMMdd-HHmmss 가 아니어서 정지화면 점검(SquirrelTracker.Check)이 건너뛴다.
    private static void SaveSquirrelSample(Mat frame, int x, int y, string detail, string suffix = "")
    {
        try
        {
            string dir = Path.Combine(RunData.Root, "다람쥐");
            Directory.CreateDirectory(dir);
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss") + suffix;
            string json = Path.Combine(dir, stamp + ".json");
            string jpg = Path.Combine(dir, stamp + ".jpg");
            if (!Cv2.ImEncode(".jpg", frame, out byte[] encoded))
                return;
            File.WriteAllBytes(jpg, encoded);
            File.WriteAllText(json, "{\"시각\":\"" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\",\"클릭X\":" + x + ",\"클릭Y\":" + y + ",\"설명\":\"" + detail.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\",\"화면\":\"" + Path.GetFileName(jpg) + "\"}" + Environment.NewLine);
        }
        catch
        {
        }
    }

    private sealed class LiveLogger : IDisposable
    {
        private readonly StreamWriter? writer;

        public string LogPath { get; }

        public LiveLogger(string logPath)
        {
            LogPath = logPath;
            try
            {
                if (File.Exists(logPath) && new FileInfo(logPath).Length > 5 * 1024 * 1024)
                {
                    // 기록은 지우지 않는다. 예전에는 .old 하나를 덮어써서 그 전 기록이 사라졌다.
                    string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                    string oldPath = Path.Combine(Path.GetDirectoryName(logPath) ?? "", $"{Path.GetFileNameWithoutExtension(logPath)}-{stamp}{Path.GetExtension(logPath)}");
                    if (!File.Exists(oldPath))
                        File.Move(logPath, oldPath);
                }
                writer = new StreamWriter(logPath, append: true, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
                {
                    AutoFlush = true
                };
            }
            catch
            {
                writer = null;
            }
        }

        public void Write(string line)
        {
            Console.WriteLine(line);
            WriteFile(line);
        }

        public void WriteError(string line)
        {
            Console.Error.WriteLine(line);
            WriteFile(line);
        }

        private void WriteFile(string line)
        {
            try
            {
                writer?.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {line}");
            }
            catch
            {
            }
        }

        public void Dispose() => writer?.Dispose();
    }

    private static string GetWindowTitle(nint hWnd)
    {
        if (OperatingSystem.IsMacOS())
            return MacBridge.Title(hWnd);
        int length = GetWindowTextLengthW(hWnd);
        if (length <= 0)
            return "";
        var sb = new StringBuilder(length + 1);
        _ = GetWindowTextW(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }

    // 맥은 MacBridge, Windows는 WinBridge로 찍는다. 둘 다 상태가 없어 메인 루프와 미리캡처 스레드가 함께 불러도 된다.
    private sealed class WindowCapturer : IDisposable
    {
        private readonly nint window;

        public WindowCapturer(nint window) => this.window = window;

        public bool TryCapture(Mat output)
        {
            if (OperatingSystem.IsMacOS())
                return window != 0 && MacBridge.Capture(window, output);
            return WinBridge.Capture(window, output);
        }

        public void Dispose()
        {
        }
    }

    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("kernel32.dll")]
    private static extern nint GetConsoleWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint hWnd, StringBuilder buffer, int maxCount);

}
