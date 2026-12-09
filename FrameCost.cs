using System.Diagnostics;
using OpenCvSharp;

// --frame-cost <영상>: 실전 루프의 전체 판독(0.5초마다 도는 쪽)을 녹화 프레임마다 돌려 단계별 시간을 잰다. 게임에 입력을 보내지 않는다.
// 12월 9일 20:50 Windows 보기 모드 다람쥐 판은 녹화가 0.5초마다 한 장(13.8초 37장)뿐이었다. 전체 판독이 0.5초 가까이 걸리면
// 빠른 판독 조건(마지막 전체 판독 뒤 0.5초 안)이 끝내 서지 않아 전체 판독만 돈다. 어느 단계가 느린지 찾는 용도다.
static class FrameCost
{
    public static int Run(string video)
    {
        using var capture = new VideoCapture(video);
        if (!capture.IsOpened())
        {
            Console.WriteLine($"영상을 열 수 없습니다: {video}");
            return 2;
        }
        using var screen = new RepairScreen();
        using var hud = new HudReader();
        using var puzzles = new CharacterPuzzleReader("live");
        puzzles.BackgroundComposite = true;
        puzzles.WarmUp();
        var puzzleTimer = new PuzzleTimer();
        using var squirrels = new SquirrelTracker();
        var times = new Dictionary<string, List<double>>();
        void Time(string name, Action action)
        {
            long t0 = Stopwatch.GetTimestamp();
            action();
            double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            if (!times.TryGetValue(name, out var list))
                times[name] = list = [];
            list.Add(ms);
        }

        using var frame = new Mat();
        var clock = Stopwatch.StartNew();
        int n = 0;
        while (capture.Read(frame) && !frame.Empty())
        {
            if (frame.Width != 1920 || frame.Height != 1080)
                continue;
            TimeSpan now = clock.Elapsed;
            long all = Stopwatch.GetTimestamp();
            string? map = null;
            Time("ReadDialog", () => screen.ReadDialog(frame, readText: !squirrels.IsOpen));
            Time("ReadStock", () => screen.ReadStock(frame));
            Time("hud.Read", () => hud.Read(frame, out map, out _, out _));
            Time("ShowsPrompt", () => squirrels.ShowsPrompt(frame));
            Time("HasCenterParchment", () => hud.HasCenterParchmentDialog(frame));
            Time("IsWorldMap", () => hud.IsWorldMap(frame));
            Time("IsReturnConfirm", () => hud.IsReturnConfirmDialog(frame));
            Time("HasSystemConfirm", () => hud.HasSystemConfirmDialog(frame));
            Time("IsDialogPanelOpen", () => screen.IsDialogPanelOpen(frame));
            Time("puzzles.Observe", () => puzzles.Observe(frame, now));
            Time("puzzleTimer.TryRead", () => puzzleTimer.TryRead(frame, out _));
            Time("squirrels.Observe", () => squirrels.Observe(frame, now));
            Time("Guknae", () => screen.TryFindGuknaeSecretary(frame, out _, out _));
            Time("(합계)", () => { });
            times["(합계)"][^1] = Stopwatch.GetElapsedTime(all).TotalMilliseconds;
            n++;
        }
        Console.WriteLine($"프레임 {n}장 | 단계별 평균/최대 ms");
        foreach (var (name, list) in times.OrderByDescending(kv => kv.Value.Average()))
            Console.WriteLine($"{name,-22} 평균 {list.Average(),7:0.0}  최대 {list.Max(),7:0.0}");
        return 0;
    }
}
