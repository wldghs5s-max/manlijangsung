using System.Diagnostics;

// 30시간 무인 실행 동안 맥이 잠자기·디스플레이 끄기로 들어가지 않게 한다.
// 지금은 게임(디스플레이)과 Claude 앱(시스템)이 잠자기를 막고 있지만, 둘 중 하나가 꺼지면 맥이 잠들 수 있다.
// 화면이 꺼지거나 잠기면 캡처가 실패하고 허풍선·다람쥐를 시간 안에 못 넣는다.
// caffeinate -w <이 프로그램 pid>: 이 프로그램이 끝나거나 죽으면 caffeinate도 스스로 끝난다.
sealed class KeepAwake : IDisposable
{
    private readonly Process? process;

    private KeepAwake(Process? process) => this.process = process;

    public static KeepAwake Start(Action<string> log)
    {
        if (!OperatingSystem.IsMacOS() || !File.Exists("/usr/bin/caffeinate"))
            return new KeepAwake(null);
        try
        {
            var info = new ProcessStartInfo("/usr/bin/caffeinate", $"-d -i -m -s -w {Environment.ProcessId}")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            Process? started = Process.Start(info);
            log(started is null
                ? "[잠자기 방지] caffeinate를 시작하지 못했습니다. 시스템 설정에서 잠자기를 꺼 두세요."
                : $"[잠자기 방지] caffeinate pid {started.Id} (디스플레이·시스템 잠자기 방지, 이 프로그램이 끝나면 같이 끝남)");
            return new KeepAwake(started);
        }
        catch (Exception ex)
        {
            log($"[잠자기 방지] caffeinate 실행 실패: {ex.Message}");
            return new KeepAwake(null);
        }
    }

    public void Dispose()
    {
        try
        {
            if (process is { HasExited: false })
                process.Kill();
        }
        catch
        {
        }
        process?.Dispose();
    }
}
