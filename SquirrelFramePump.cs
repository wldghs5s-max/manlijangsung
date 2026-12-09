using System.Diagnostics;
using OpenCvSharp;

// 다람쥐 판 동안 캡처를 별도 스레드에서 미리 해 둔다(맥·Windows). 12월 6일에 넣었다.
// Windows 화면 복사(BitBlt 1920×1080 + 색 변환)도 한 장에 수십 ms라 같은 이득이 있다.
//
// 실전 녹화(times.json)를 보면 섞이는 동안 프레임 간격이 약 50ms(초당 약 20장)였다.
// 다람쥐 판독 12ms + 고정 대기 5ms를 빼면 캡처(CGWindowListCreateImage + 색 변환)가 약 30ms다.
// 캡처와 판독이 한 줄로 번갈아 돌아서 둘을 더한 만큼 느렸다. 캡처를 따로 돌리면 판독하는 동안 다음 캡처가 진행된다.
//
// 줄은 4장까지만 둔다. 전체 판독(0.5초마다 수리 창·좌표 확인)이 쓰는 화면이 0.1초 넘게 묵지 않게 하려는 것이다.
// 꽉 차면 가장 오래된 장을 버리고 버린 수를 센다. 메인 루프가 0.3초 동안 가져가지 않으면(일시정지 등) 스스로 멈추고 줄을 비운다.
sealed class SquirrelFramePump : IDisposable
{
    private const int Limit = 4;
    private static readonly TimeSpan Idle = TimeSpan.FromMilliseconds(300);

    private readonly Func<Mat, bool> capture;
    private readonly Stopwatch clock;
    private readonly Thread thread;
    private readonly object gate = new();
    private readonly Queue<(Mat Frame, TimeSpan At)> queue = new();
    private TimeSpan wantedAt = TimeSpan.MinValue;
    private volatile bool disposed;

    // 찍을 때마다(줄에 넣기 전, 이 스레드에서) 부른다. 메인 루프가 느려 줄에서 버려지는 프레임도 궤적 판독은 받게 한다.
    // 프레임은 읽기만 해야 한다. 예외는 삼킨다.
    public Action<Mat>? Tap { get; set; }

    public int Captured { get; private set; }
    public int Dropped { get; private set; }
    public int Failed { get; private set; }
    public double CaptureMs { get; private set; }

    // capture: 게임 창을 찍는 함수. 점검(--pump-test)에서는 가짜 캡처를 끼운다.
    public SquirrelFramePump(Func<Mat, bool> capture, Stopwatch clock)
    {
        this.capture = capture;
        this.clock = clock;
        thread = new Thread(Run) { IsBackground = true, Name = "squirrel-frame-pump" };
        thread.Start();
    }

    public void ResetStats()
    {
        lock (gate)
        {
            Captured = 0;
            Dropped = 0;
            Failed = 0;
            CaptureMs = 0;
        }
    }

    // 메인 루프가 다람쥐 판 동안 프레임마다 부른다. 새 프레임이 timeoutMs 안에 안 오면 false(그때는 직접 캡처한다).
    public bool TryTake(Mat destination, out TimeSpan capturedAt, int timeoutMs)
    {
        capturedAt = TimeSpan.Zero;
        lock (gate)
        {
            wantedAt = clock.Elapsed;
            Monitor.PulseAll(gate);
            if (queue.Count == 0)
                Monitor.Wait(gate, timeoutMs);
            if (queue.Count == 0)
                return false;
            (Mat frame, TimeSpan at) = queue.Dequeue();
            frame.CopyTo(destination);
            frame.Dispose();
            capturedAt = at;
            return true;
        }
    }

    // 다람쥐 판이 아니면 부른다. 줄을 비우고 캡처를 멈춘다.
    public void Stop()
    {
        lock (gate)
        {
            wantedAt = TimeSpan.MinValue;
            Clear();
        }
    }

    private void Run()
    {
        while (!disposed)
        {
            bool want;
            lock (gate)
            {
                want = wantedAt != TimeSpan.MinValue && clock.Elapsed - wantedAt < Idle;
                if (!want)
                {
                    if (wantedAt != TimeSpan.MinValue)
                    {
                        wantedAt = TimeSpan.MinValue;
                        Clear();
                    }
                    Monitor.Wait(gate, 20);
                    continue;
                }
            }

            var frame = new Mat();
            long started = Stopwatch.GetTimestamp();
            bool ok;
            try
            {
                ok = capture(frame) && !frame.Empty();
            }
            catch
            {
                ok = false;
            }
            TimeSpan at = clock.Elapsed;
            double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (ok && Tap is Action<Mat> tap)
            {
                try
                {
                    tap(frame);
                }
                catch
                {
                }
            }
            lock (gate)
            {
                if (!ok || wantedAt == TimeSpan.MinValue)
                {
                    frame.Dispose();
                    if (!ok)
                        Failed++;
                }
                else
                {
                    Captured++;
                    CaptureMs += ms;
                    if (queue.Count >= Limit)
                    {
                        queue.Dequeue().Frame.Dispose();
                        Dropped++;
                    }
                    queue.Enqueue((frame, at));
                    Monitor.PulseAll(gate);
                }
            }
            if (!ok)
                Thread.Sleep(10);
        }
    }

    private void Clear()
    {
        while (queue.Count > 0)
            queue.Dequeue().Frame.Dispose();
    }

    // --pump-test: 가짜 캡처(30ms)와 판독(평소 12ms, 10장마다 전체 판독 80ms)으로 줄의 동작을 확인한다. 게임 창은 건드리지 않는다.
    public static int SelfTest()
    {
        var clock = Stopwatch.StartNew();
        int counter = 0;
        bool Fake(Mat m)
        {
            Thread.Sleep(30);
            m.Create(4, 4, MatType.CV_8UC3);
            m.SetTo(new Scalar(Interlocked.Increment(ref counter) % 256));
            return true;
        }
        using var pump = new SquirrelFramePump(Fake, clock);
        using var frame = new Mat();
        int taken = 0, backwards = 0, timeouts = 0;
        TimeSpan last = TimeSpan.MinValue, first = TimeSpan.Zero;
        var start = clock.Elapsed;
        while (clock.Elapsed - start < TimeSpan.FromSeconds(3))
        {
            if (!pump.TryTake(frame, out TimeSpan at, 150))
            {
                timeouts++;
                continue;
            }
            if (taken == 0)
                first = at;
            if (at <= last)
                backwards++;
            last = at;
            taken++;
            Thread.Sleep(taken % 10 == 0 ? 80 : 12);
        }
        double fps = taken / (last - first).TotalSeconds;
        Console.WriteLine($"미리캡처 점검 | 3초 동안 {taken}장 초당 {fps:0.0}장 | 버림 {pump.Dropped} | 시각 역행 {backwards} | 시간초과 {timeouts} | 캡처 {pump.Captured}장");
        // 가져가지 않으면 0.3초 뒤 스스로 멈춰야 한다.
        int before = pump.Captured;
        Thread.Sleep(700);
        int idleCaptured = pump.Captured - before;
        Console.WriteLine($"가져가지 않은 0.7초 동안 캡처 {idleCaptured}장 (0.3초 뒤 멈춰야 하므로 12장 이하)");
        bool ok = fps >= 28 && backwards == 0 && timeouts == 0 && idleCaptured <= 12;
        Console.WriteLine(ok ? "미리캡처 점검 통과" : "미리캡처 점검 실패");
        return ok ? 0 : 1;
    }

    public void Dispose()
    {
        disposed = true;
        lock (gate)
            Monitor.PulseAll(gate);
        thread.Join(500);
        lock (gate)
            Clear();
    }
}
