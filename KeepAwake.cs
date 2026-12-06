using System.Diagnostics;

// 30시간 무인 실행 동안 컴퓨터가 잠자기·디스플레이 끄기로 들어가지 않게 한다.
// 화면이 꺼지거나 잠기면 캡처가 실패하고 허풍선·다람쥐를 시간 안에 못 넣는다.
// 맥: caffeinate -w <이 프로그램 pid>. 이 프로그램이 끝나거나 죽으면 caffeinate도 스스로 끝난다.
// Windows: SetThreadExecutionState. 이 프로그램이 끝나면 Windows가 저절로 풀어 준다. Start와 Dispose는 같은(메인) 스레드에서 부른다.
sealed class KeepAwake : IDisposable
{
    private readonly Process? process;
    private readonly bool windowsHeld;

    private KeepAwake(Process? process, bool windowsHeld = false)
    {
        this.process = process;
        this.windowsHeld = windowsHeld;
    }

    public static KeepAwake Start(Action<string> log)
    {
        if (OperatingSystem.IsWindows())
        {
            bool held = WinBridge.KeepAwake(true);
            log(held
                ? "[잠자기 방지] 실행 중에는 Windows 잠자기·화면 끄기를 막습니다(프로그램이 끝나면 풀림). 화면 보호기 암호 잠금은 따로 꺼 두세요."
                : "[잠자기 방지] Windows 잠자기 방지를 켜지 못했습니다. 전원 설정에서 잠자기와 화면 끄기를 '안 함'으로 두세요.");
            return new KeepAwake(null, held);
        }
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
        if (windowsHeld)
            WinBridge.KeepAwake(false);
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
