using System.Collections.Concurrent;
using System.Text.Json;
using OpenCvSharp;

// 다람쥐 판을 영상으로 남긴다. 12/5 23:14 판은 추적이 판 구석으로 튀어 26초까지 고르지 못했는데,
// 정지화면 두 장뿐이라 원인을 다시 돌려 볼 수 없었다. 이제 판이 열린 동안의 프레임을 모두 남긴다.
// 저장은 별도 스레드에서 한다(빠른 판독 루프를 늦추지 않게). 줄이 차면 프레임을 버리고 버린 수를 기록한다.
// 파일: 봉황기록/다람쥐/<시각>/clip.avi(1920x1080, 30fps로 표시되지만 실제 시각은 times.json)
sealed class SquirrelRecorder : IDisposable
{
    private const int QueueLimit = 48;
    private static readonly TimeSpan Tail = TimeSpan.FromSeconds(3);

    // Gen: 몇 번째 녹화의 프레임인지. 판이 금방 다시 열려도 이전 판의 닫기 표시가 새 파일을 닫지 않게 한다.
    private readonly BlockingCollection<(Mat Frame, double Seconds, int Gen)> queue = new(QueueLimit);
    private readonly Thread worker;
    private readonly object gate = new();
    private VideoWriter? writer;
    private string? dir;
    private readonly List<double> times = [];
    private int dropped;
    private int generation;
    private bool active;
    private TimeSpan closedAt = TimeSpan.MinValue;
    private TimeSpan lastAdded = TimeSpan.MinValue;

    public SquirrelRecorder()
    {
        worker = new Thread(Run) { IsBackground = true, Name = "squirrel-recorder" };
        worker.Start();
    }

    public string? Folder => dir;

    // 루프마다 부른다. open이면 녹화하고, 닫힌 뒤 3초까지 더 남긴 다음 파일을 닫는다.
    public void Observe(Mat frame, TimeSpan now, bool open)
    {
        if (open && !active)
            Start();
        if (!active)
            return;
        if (open)
            closedAt = TimeSpan.MinValue;
        else if (closedAt == TimeSpan.MinValue)
            closedAt = now;
        else if (now - closedAt >= Tail)
        {
            Stop();
            return;
        }
        if (frame.Width != 1920 || frame.Height != 1080 || now == lastAdded)
            return;
        lastAdded = now;
        Mat copy = frame.Clone();
        if (!queue.TryAdd((copy, now.TotalSeconds, generation)))
        {
            copy.Dispose();
            dropped++;
        }
    }

    private void Start()
    {
        active = true;
        closedAt = TimeSpan.MinValue;
        dropped = 0;
        string id = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string folder = Path.Combine(RunData.Root, "다람쥐", id);
        Directory.CreateDirectory(folder);
        lock (gate)
        {
            // 이전 판의 파일이 아직 안 닫혔으면 먼저 닫는다.
            Close();
            generation++;
            dir = folder;
            times.Clear();
            writer = new VideoWriter(Path.Combine(folder, "clip.avi"), VideoWriter.FourCC('M', 'J', 'P', 'G'), 30, new Size(1920, 1080), true);
            if (!writer.IsOpened())
            {
                writer.Dispose();
                writer = null;
            }
        }
    }

    private void Stop()
    {
        active = false;
        // 남은 프레임을 다 쓴 뒤 닫도록 표시 프레임을 넣는다. 줄이 막혀 있어도 봇을 멈추지 않는다(0.2초만 기다린다).
        var marker = new Mat();
        if (!queue.TryAdd((marker, -1, generation), 200))
        {
            marker.Dispose();
            lock (gate)
                Close();
        }
    }

    private void Run()
    {
        foreach ((Mat frame, double seconds, int gen) in queue.GetConsumingEnumerable())
        {
            try
            {
                lock (gate)
                {
                    if (gen != generation)
                        continue;
                    if (seconds < 0)
                    {
                        Close();
                        continue;
                    }
                    if (writer is not null)
                    {
                        writer.Write(frame);
                        times.Add(seconds);
                    }
                }
            }
            catch
            {
            }
            finally
            {
                frame.Dispose();
            }
        }
    }

    private void Close()
    {
        if (writer is null || dir is null)
            return;
        writer.Release();
        writer.Dispose();
        writer = null;
        try
        {
            File.WriteAllText(Path.Combine(dir, "times.json"),
                JsonSerializer.Serialize(new { 프레임수 = times.Count, 버린프레임 = dropped, 시각 = times }));
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (active)
            Stop();
        queue.CompleteAdding();
        worker.Join(TimeSpan.FromSeconds(5));
        lock (gate)
            Close();
    }
}
