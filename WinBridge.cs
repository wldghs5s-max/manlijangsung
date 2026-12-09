using System.Runtime.InteropServices;
using System.Text;
using OpenCvSharp;

// Windows에서 게임 창을 다루는 보조(MacBridge의 Windows 쪽).
//
// 좌표는 모두 물리 픽셀이다. 프로그램 시작 때 모니터별 DPI 인식을 켠다(EnableDpiAwareness).
// 켜지 않으면 Windows 배율이 125%·150%일 때 창 크기·좌표가 논리 픽셀로 돌아와 캡처가 잘리고 클릭이 빗나간다.
//
// 화면 판독은 1920×1080 기준이다. 게임 화면(클라이언트 영역)이 1920×1080이 아니면
// LiveRunner.PlaceFrame이 프레임을 1920×1080으로 늘이거나 줄이고, 클릭은 MapPoint가 같은 비율로 되돌린다.
// (맥 MacBridge.m의 Point1920과 같은 방식이다.)
static class WinBridge
{
    public const int FrameWidth = 1920;
    public const int FrameHeight = 1080;

    public static void EnableDpiAwareness()
    {
        if (!OperatingSystem.IsWindows())
            return;
        try
        {
            // -4: DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2. 이미 정해졌으면 false가 오고 그대로 둔다.
            if (!SetProcessDpiAwarenessContext(new nint(-4)))
                _ = SetProcessDPIAware();
        }
        catch (EntryPointNotFoundException)
        {
            _ = SetProcessDPIAware();
        }
        catch
        {
        }
    }

    // 게임 화면(클라이언트 영역)의 화면 좌표와 크기. 최소화됐거나 창이 없으면 false.
    public static bool TryClientArea(nint window, out int x, out int y, out int width, out int height)
    {
        x = y = width = height = 0;
        if (window == 0)
        {
            width = GetSystemMetrics(SmCxScreen);
            height = GetSystemMetrics(SmCyScreen);
            return width > 0 && height > 0;
        }
        if (!IsWindow(window) || IsIconic(window) || !GetClientRect(window, out NativeRect rect))
            return false;
        var origin = new NativePoint(0, 0);
        if (!ClientToScreen(window, ref origin))
            return false;
        x = origin.X;
        y = origin.Y;
        width = rect.Right - rect.Left;
        height = rect.Bottom - rect.Top;
        return width > 0 && height > 0;
    }

    // 게임 화면을 1920×1080으로 맞춘다(맥 mac_fit과 같은 역할).
    // - 이미 1920×1080이면 그대로 둔다.
    // - 전체 화면(모니터를 꽉 채움)이거나 최대화 상태면 건드리지 않고 비율로 맞춰 읽는다.
    // - 창 모드이고 모니터 작업 영역에 들어가면 창 크기를 바꿔 내용이 1920×1080이 되게 한다.
    public static string Fit(nint window)
    {
        if (window == 0)
            return "게임 창 없이 주 모니터 전체를 읽습니다.";
        if (!TryClientArea(window, out int x, out int y, out int width, out int height))
            return IsIconic(window) ? "게임 창이 최소화되어 있습니다. 창을 띄운 뒤 F11을 다시 누르세요." : "게임 창 영역을 읽지 못해 크기를 맞추지 못했습니다.";
        if (width == FrameWidth && height == FrameHeight)
            return $"게임 화면은 이미 1920×1080입니다. 위치 ({x},{y}) | {DescribeMonitor(window)}";

        nint monitor = MonitorFromWindow(window, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        bool haveMonitor = monitor != 0 && GetMonitorInfoW(monitor, ref info);
        string scaled = $"게임 화면 {width}×{height}를 1920×1080 비율로 맞춰 읽고, 클릭도 같은 비율로 보냅니다.";
        if (!haveMonitor)
            return scaled;

        NativeRect mon = info.Monitor;
        NativeRect work = info.Work;
        bool fullScreen = x == mon.Left && y == mon.Top && width == mon.Right - mon.Left && height == mon.Bottom - mon.Top;
        if (fullScreen)
            return $"게임이 모니터 전체({width}×{height})를 씁니다. {scaled} 글자·좌표 판독이 가장 정확한 것은 1920×1080입니다.";
        if (IsZoomed(window))
            return $"게임 창이 최대화되어 있습니다. {scaled} 1920×1080 전체 화면이나 1920×1080 창 모드를 권장합니다.";

        int style = GetWindowLongW(window, GwlStyle);
        int exStyle = GetWindowLongW(window, GwlExStyle);
        uint dpi = GetDpiForWindowSafe(window);
        var want = new NativeRect { Left = 0, Top = 0, Right = FrameWidth, Bottom = FrameHeight };
        bool adjusted = dpi > 0
            ? AdjustWindowRectExForDpi(ref want, style, false, exStyle, dpi)
            : AdjustWindowRectEx(ref want, style, false, exStyle);
        if (!adjusted)
            return scaled;

        int outerWidth = want.Right - want.Left;
        int outerHeight = want.Bottom - want.Top;
        int workWidth = work.Right - work.Left;
        int workHeight = work.Bottom - work.Top;
        if (outerWidth > workWidth || outerHeight > workHeight)
            return $"모니터 작업 영역({workWidth}×{workHeight})이 1920×1080 게임 창({outerWidth}×{outerHeight})보다 작아 창 크기를 바꾸지 않습니다. {scaled} 게임을 1920×1080 전체 화면으로 두면 가장 정확합니다.";

        if (!GetWindowRect(window, out NativeRect outer))
            return scaled;
        int left = Math.Clamp(outer.Left, work.Left, work.Right - outerWidth);
        int top = Math.Clamp(outer.Top, work.Top, work.Bottom - outerHeight);
        if (!SetWindowPos(window, 0, left, top, outerWidth, outerHeight, SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder))
            return $"게임 창 크기를 1920×1080으로 바꾸지 못했습니다(오류 {Marshal.GetLastWin32Error()}). {scaled}";

        Thread.Sleep(300);
        if (TryClientArea(window, out int fx, out int fy, out int fw, out int fh) && fw == FrameWidth && fh == FrameHeight)
            return $"게임 창을 내용 1920×1080으로 맞췄습니다. 위치 ({fx},{fy}) (이전 {width}×{height})";
        return $"게임 창 크기를 바꿨지만 내용이 {fw}×{fh}입니다(게임이 크기를 고정했을 수 있음). 그 크기를 1920×1080 비율로 맞춰 읽습니다.";
    }

    public static string Describe(nint window)
    {
        if (window == 0)
            return "(주 모니터 전체)";
        if (!IsWindow(window))
            return "(창 없음)";
        if (IsIconic(window))
            return "(최소화됨)";
        if (!TryClientArea(window, out int x, out int y, out int width, out int height))
            return "(영역 조회 실패)";
        string scale = width == FrameWidth && height == FrameHeight ? "" : " → 1920×1080 비율 맞춤";
        return $"({x},{y}) {width}x{height}{scale} | {DescribeMonitor(window)}";
    }

    private static string DescribeMonitor(nint window)
    {
        uint dpi = GetDpiForWindowSafe(window);
        return dpi > 0 ? $"배율 {dpi * 100 / 96}%" : "배율 알 수 없음";
    }

    // 게임 화면을 BGR 프레임으로 찍는다. 화면 DC에서 클라이언트 영역을 32비트로 복사한 뒤 3채널로 바꾼다.
    // (예전 24비트 GetDIBits는 폭×3이 4의 배수가 아니면 줄마다 4바이트 맞춤이 생겨 화면이 비스듬히 밀리고 버퍼를 넘쳤다.)
    // 화면에서 그대로 찍으므로 다른 창이 게임 위를 덮으면 그 창이 찍힌다. 게임을 맨 앞에 두고, 콘솔은 다른 모니터에 둔다.
    public static bool Capture(nint window, Mat output)
    {
        if (!TryClientArea(window, out int srcX, out int srcY, out int width, out int height))
            return false;

        nint screenDc = GetDC(0);
        if (screenDc == 0)
            return false;
        nint memoryDc = 0;
        nint bitmap = 0;
        nint previous = 0;
        try
        {
            memoryDc = CreateCompatibleDC(screenDc);
            if (memoryDc == 0)
                return false;
            var info = new BitmapInfo
            {
                Header = new BitmapInfoHeader
                {
                    Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                    Width = width,
                    Height = -height,
                    Planes = 1,
                    BitCount = 32,
                    Compression = 0
                }
            };
            bitmap = CreateDIBSection(screenDc, ref info, DibRgbColors, out nint bits, 0, 0);
            if (bitmap == 0 || bits == 0)
                return false;
            previous = SelectObject(memoryDc, bitmap);
            if (!BitBlt(memoryDc, 0, 0, width, height, screenDc, srcX, srcY, SrcCopy))
                return false;
            _ = GdiFlush();
            using Mat bgra = Mat.FromPixelData(height, width, MatType.CV_8UC4, bits);
            Cv2.CvtColor(bgra, output, ColorConversionCodes.BGRA2BGR);
            return true;
        }
        finally
        {
            if (previous != 0)
                SelectObject(memoryDc, previous);
            if (bitmap != 0)
                DeleteObject(bitmap);
            if (memoryDc != 0)
                DeleteDC(memoryDc);
            _ = ReleaseDC(0, screenDc);
        }
    }

    // 1920×1080 판독 좌표를 화면 좌표로 바꾼다(PlaceFrame의 늘이기·줄이기를 되돌린다).
    public static bool TryMapPoint(nint window, int x, int y, out int screenX, out int screenY)
    {
        screenX = screenY = 0;
        if (!TryClientArea(window, out int left, out int top, out int width, out int height))
            return false;
        screenX = left + Math.Clamp((int)Math.Round(x * (width / (double)FrameWidth)), 0, width - 1);
        screenY = top + Math.Clamp((int)Math.Round(y * (height / (double)FrameHeight)), 0, height - 1);
        return true;
    }

    // 게임 창(또는 같은 프로세스의 창: 입력기 후보창 등)이 키보드 초점을 가졌는지.
    public static bool IsFront(nint window)
    {
        if (window == 0)
            return true;
        nint foreground = GetForegroundWindow();
        if (foreground == 0)
            return false;
        if (foreground == window)
            return true;
        _ = GetWindowThreadProcessId(window, out uint gamePid);
        _ = GetWindowThreadProcessId(foreground, out uint foregroundPid);
        return gamePid != 0 && gamePid == foregroundPid;
    }

    // 게임 창을 앞으로 가져온다. 배경 프로세스의 SetForegroundWindow는 Windows가 막는 경우가 있어
    // 현재 앞 창의 입력 스레드에 잠깐 붙은 뒤 부른다.
    public static bool BringToFront(nint window)
    {
        if (window == 0 || IsFront(window))
            return true;
        if (IsIconic(window))
            ShowWindow(window, SwRestore);

        nint foreground = GetForegroundWindow();
        uint foregroundThread = foreground == 0 ? 0 : GetWindowThreadProcessId(foreground, out _);
        uint currentThread = GetCurrentThreadId();
        bool attached = foregroundThread != 0 && foregroundThread != currentThread
            && AttachThreadInput(currentThread, foregroundThread, true);
        try
        {
            BringWindowToTop(window);
            SetForegroundWindow(window);
        }
        finally
        {
            if (attached)
                AttachThreadInput(currentThread, foregroundThread, false);
        }
        Thread.Sleep(80);
        return IsFront(window);
    }

    // 1920×1080 좌표를 누른다. 그 자리를 다른 프로그램 창이 덮고 있으면 누르지 않고 까닭을 돌려준다(맥 PostLeftClick과 같은 규칙).
    public static bool Click(nint window, int x, int y, bool doubleClick, out string blockReason)
    {
        blockReason = "";
        if (!TryMapPoint(window, x, y, out int screenX, out int screenY))
        {
            blockReason = "게임 창 영역을 읽지 못함(최소화되었거나 닫힘)";
            return false;
        }
        if (window != 0 && !PointOwnedByGame(window, screenX, screenY, out string owner))
        {
            blockReason = $"다른 창이 덮음({owner}) 화면 ({screenX},{screenY})";
            return false;
        }
        SendMouseClick(screenX, screenY);
        if (doubleClick)
        {
            Thread.Sleep(60);
            SendMouseClick(screenX, screenY);
        }
        return true;
    }

    private static bool PointOwnedByGame(nint window, int screenX, int screenY, out string owner)
    {
        owner = "";
        nint hit = WindowFromPoint(new NativePoint(screenX, screenY));
        if (hit == 0)
        {
            owner = "창 없음";
            return false;
        }
        _ = GetWindowThreadProcessId(window, out uint gamePid);
        _ = GetWindowThreadProcessId(hit, out uint hitPid);
        if (gamePid != 0 && gamePid == hitPid)
            return true;
        nint root = GetAncestor(hit, GaRoot);
        owner = $"{Title(root == 0 ? hit : root)} pid {hitPid}";
        return false;
    }

    public static string Title(nint window)
    {
        int length = GetWindowTextLengthW(window);
        if (length <= 0)
            return "";
        var text = new StringBuilder(length + 1);
        _ = GetWindowTextW(window, text, text.Capacity);
        return text.ToString();
    }

    private static void SendMouseClick(int screenX, int screenY)
    {
        var inputs = new List<Input>();
        // 게임이 마우스가 지나가는 것을 보도록 60픽셀씩 옮긴 뒤 정확한 자리로 절대 이동한다.
        if (GetCursorPos(out NativePoint current))
        {
            int dx = screenX - current.X;
            int dy = screenY - current.Y;
            while (dx != 0 || dy != 0)
            {
                int stepX = Math.Clamp(dx, -60, 60);
                int stepY = Math.Clamp(dy, -60, 60);
                inputs.Add(Mouse(stepX, stepY, MouseEventFMove));
                dx -= stepX;
                dy -= stepY;
            }
        }

        // 가상 데스크톱(모든 모니터) 기준 0~65535. 보조 모니터가 위·왼쪽에 있어 원점이 음수여도 맞게 계산한다.
        int originX = GetSystemMetrics(SmXVirtualScreen);
        int originY = GetSystemMetrics(SmYVirtualScreen);
        int width = Math.Max(2, GetSystemMetrics(SmCxVirtualScreen));
        int height = Math.Max(2, GetSystemMetrics(SmCyVirtualScreen));
        int absoluteX = (int)Math.Round((screenX - originX) * 65535.0 / (width - 1));
        int absoluteY = (int)Math.Round((screenY - originY) * 65535.0 / (height - 1));
        inputs.Add(Mouse(absoluteX, absoluteY, MouseEventFMove | MouseEventFAbsolute | MouseEventFVirtualDesk));
        inputs.Add(Mouse(0, 0, MouseEventFLeftDown));
        inputs.Add(Mouse(0, 0, MouseEventFLeftUp));
        _ = SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<Input>());
    }

    public static void SendKey(ushort virtualKey, bool keyUp, bool extended = false)
    {
        uint flags = (keyUp ? KeyEventFKeyUp : 0u) | (extended ? KeyEventFExtendedKey : 0u);
        var input = Keyboard(virtualKey, (ushort)MapVirtualKeyW(virtualKey, 0), flags);
        _ = SendInput(1, [input], Marshal.SizeOf<Input>());
    }

    // 눌린 채 남았을 수 있는 Shift·Ctrl·Alt·Win을 뗀다. 눌려 있는 것만 뗀다(Alt만 떼면 메뉴가 열릴 수 있다).
    public static void ReleaseModifiers()
    {
        ushort[] keys = [0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0x5B, 0x5C];
        foreach (ushort key in keys)
        {
            if ((GetAsyncKeyState(key) & 0x8000) != 0)
                SendKey(key, keyUp: true, extended: key is 0xA3 or 0xA5 or 0x5B or 0x5C);
        }
    }

    // 클립보드에 글자를 넣고 Ctrl+V를 보낸다. 입력기(한/영 상태)를 거치지 않는다.
    // 클립보드 원래 내용은 되돌리지 않는다. 무인 실행 뒤 클립보드에는 마지막 답이 남는다.
    public static bool PasteText(string text)
    {
        if (string.IsNullOrEmpty(text) || !SetClipboardText(text))
            return false;
        Thread.Sleep(50);
        SendKey(VkControl, keyUp: false);
        Thread.Sleep(40);
        SendKey(VkV, keyUp: false);
        Thread.Sleep(70);
        SendKey(VkV, keyUp: true);
        Thread.Sleep(40);
        SendKey(VkControl, keyUp: true);
        Thread.Sleep(150);
        return true;
    }

    // 글자를 유니코드 입력(VK_PACKET)으로 보낸다. 입력기를 거치지 않고 게임에 완성 글자가 WM_CHAR로 간다.
    public static void TypeUnicode(string text)
    {
        foreach (char ch in text)
        {
            Input down = Keyboard(0, ch, KeyEventFUnicode);
            Input up = Keyboard(0, ch, KeyEventFUnicode | KeyEventFKeyUp);
            _ = SendInput(1, [down], Marshal.SizeOf<Input>());
            Thread.Sleep(40);
            _ = SendInput(1, [up], Marshal.SizeOf<Input>());
            Thread.Sleep(60);
        }
    }

    // 게임 창 입력기를 한글(true) 또는 영문(false)으로 바꾼다. 다른 프로세스 창이라 ImmGetContext는 쓸 수 없어서
    // 입력기 기본 창에 WM_IME_CONTROL을 보낸다. 바꾼 뒤 다시 읽어 실제로 바뀌었는지 돌려준다.
    public static bool TrySetHangul(nint window, bool hangul, out string note)
    {
        note = "";
        if (window == 0)
        {
            note = "게임 창 없음";
            return false;
        }
        nint ime = ImeWindow(window);
        if (ime == 0)
        {
            note = "입력기 창을 찾지 못함";
            return false;
        }
        if (hangul)
            _ = ImeControl(ime, ImcSetOpenStatus, 1, out _);
        if (!ImeControl(ime, ImcGetConversionMode, 0, out nint mode))
        {
            note = "입력기 응답 없음";
            return false;
        }
        int current = (int)mode;
        int wanted = hangul ? current | ImeCModeNative : current & ~ImeCModeNative;
        if (wanted != current)
            _ = ImeControl(ime, ImcSetConversionMode, wanted, out _);
        Thread.Sleep(30);
        if (!ImeControl(ime, ImcGetConversionMode, 0, out nint after))
        {
            note = "입력기 응답 없음";
            return false;
        }
        bool nowHangul = ((int)after & ImeCModeNative) != 0;
        note = nowHangul ? "한글" : "영문";
        return nowHangul == hangul;
    }

    private static nint ImeWindow(nint window)
    {
        uint thread = GetWindowThreadProcessId(window, out _);
        nint focus = 0;
        var gui = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        if (thread != 0 && GetGUIThreadInfo(thread, ref gui))
            focus = gui.Focus;
        nint ime = ImmGetDefaultIMEWnd(focus != 0 ? focus : window);
        return ime != 0 ? ime : ImmGetDefaultIMEWnd(window);
    }

    private static bool ImeControl(nint imeWindow, int command, nint value, out nint result)
    {
        nint ok = SendMessageTimeoutW(imeWindow, WmImeControl, command, value, SmtoAbortIfHung, 300, out result);
        return ok != 0;
    }

    private static bool SetClipboardText(string text)
    {
        bool opened = false;
        for (int i = 0; i < 10 && !opened; i++)
        {
            opened = OpenClipboard(0);
            if (!opened)
                Thread.Sleep(20);
        }
        if (!opened)
            return false;
        nint memory = 0;
        try
        {
            if (!EmptyClipboard())
                return false;
            int bytes = (text.Length + 1) * 2;
            memory = GlobalAlloc(GmemMoveable, (nuint)bytes);
            if (memory == 0)
                return false;
            nint target = GlobalLock(memory);
            if (target == 0)
                return false;
            try
            {
                Marshal.Copy(text.ToCharArray(), 0, target, text.Length);
                Marshal.WriteInt16(target, text.Length * 2, 0);
            }
            finally
            {
                _ = GlobalUnlock(memory);
            }
            if (SetClipboardData(CfUnicodeText, memory) == 0)
                return false;
            memory = 0; // 클립보드가 가져갔다.
            return true;
        }
        finally
        {
            if (memory != 0)
                _ = GlobalFree(memory);
            _ = CloseClipboard();
        }
    }

    // 무인 실행 동안 Windows가 잠자기·화면 끄기로 들어가지 않게 한다. 부른 스레드가 살아 있는 동안 유지된다.
    public static bool KeepAwake(bool on)
    {
        uint flags = on ? EsContinuous | EsSystemRequired | EsDisplayRequired : EsContinuous;
        return SetThreadExecutionState(flags) != 0;
    }

    private static Input Mouse(int x, int y, uint flags) => new()
    {
        Type = InputMouse,
        Data = new InputUnion { Mouse = new MouseInput { X = x, Y = y, Flags = flags } }
    };

    private static Input Keyboard(ushort virtualKey, ushort scanCode, uint flags) => new()
    {
        Type = InputKeyboard,
        Data = new InputUnion { Keyboard = new KeyboardInput { VirtualKey = virtualKey, ScanCode = scanCode, Flags = flags } }
    };

    private static uint GetDpiForWindowSafe(nint window)
    {
        try
        {
            return GetDpiForWindow(window);
        }
        catch (EntryPointNotFoundException)
        {
            return 0;
        }
    }

    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;
    private const uint SrcCopy = 0x00CC0020;
    private const uint DibRgbColors = 0;
    private const uint MonitorDefaultToNearest = 2;
    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private const int SwRestore = 9;
    private const uint GaRoot = 2;
    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;
    private const uint KeyEventFExtendedKey = 0x0001;
    private const uint KeyEventFKeyUp = 0x0002;
    private const uint KeyEventFUnicode = 0x0004;
    private const uint MouseEventFMove = 0x0001;
    private const uint MouseEventFLeftDown = 0x0002;
    private const uint MouseEventFLeftUp = 0x0004;
    private const uint MouseEventFVirtualDesk = 0x4000;
    private const uint MouseEventFAbsolute = 0x8000;
    private const ushort VkControl = 0x11;
    private const ushort VkV = 0x56;
    private const uint WmImeControl = 0x0283;
    private const int ImcGetConversionMode = 0x0001;
    private const int ImcSetConversionMode = 0x0002;
    private const int ImcSetOpenStatus = 0x0006;
    private const int ImeCModeNative = 0x0001;
    private const uint SmtoAbortIfHung = 0x0002;
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;
    private const uint EsSystemRequired = 0x00000001;
    private const uint EsDisplayRequired = 0x00000002;
    private const uint EsContinuous = 0x80000000;

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(nint value);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDPIAware();

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint window);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(nint window);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint window, int command);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint window, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(nint window, ref NativePoint point);

    [DllImport("user32.dll")]
    private static extern int GetWindowLongW(nint window, int index);

    [DllImport("user32.dll")]
    private static extern bool AdjustWindowRectEx(ref NativeRect rect, int style, bool menu, int exStyle);

    [DllImport("user32.dll")]
    private static extern bool AdjustWindowRectExForDpi(ref NativeRect rect, int style, bool menu, int exStyle, uint dpi);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(nint window);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint attach, uint attachTo, bool on);

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(nint window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint window, StringBuilder buffer, int maxCount);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint code, uint mapType);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);

    [DllImport("imm32.dll")]
    private static extern nint ImmGetDefaultIMEWnd(nint window);

    [DllImport("user32.dll")]
    private static extern nint SendMessageTimeoutW(nint window, uint message, nint wParam, nint lParam, uint flags, uint timeout, out nint result);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(nint owner);

    [DllImport("user32.dll")]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    private static extern nint SetClipboardData(uint format, nint memory);

    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();

    [DllImport("kernel32.dll")]
    private static extern nint GlobalAlloc(uint flags, nuint bytes);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalLock(nint memory);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(nint memory);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalFree(nint memory);

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint window, nint dc);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint dc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint dc);

    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint usage, out nint bits, nint section, uint offset);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint dc, nint obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint obj);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(nint destDc, int x, int y, int width, int height, nint srcDc, int srcX, int srcY, uint rop);

    [DllImport("gdi32.dll")]
    private static extern bool GdiFlush();

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint(int x, int y)
    {
        public int X = x;
        public int Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public uint Size;
        public uint Flags;
        public nint Active;
        public nint Focus;
        public nint Capture;
        public nint MenuOwner;
        public nint MoveSize;
        public nint Caret;
        public NativeRect CaretRect;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public uint Colors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
        [FieldOffset(0)] public HardwareInput Hardware;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HardwareInput
    {
        public uint Msg;
        public ushort ParamL;
        public ushort ParamH;
    }
}
