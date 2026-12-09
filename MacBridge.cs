using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

static class MacBridge
{
    private const int Capacity = 8192 * 8192 * 3;
    private static readonly object Gate = new();
    private static byte[]? buffer;
    private static bool loaded;

    public static nint Find(string? titleFilter)
    {
        Ensure();
        int rc = mac_find(titleFilter ?? "", out uint windowId, out _);
        return rc == 0 ? (nint)windowId : 0;
    }

    public static bool IsAlive(nint windowId)
    {
        if (windowId == 0)
            return false;
        Ensure();
        return mac_alive((uint)windowId) != 0;
    }

    public static bool IsFront(nint windowId)
    {
        if (windowId == 0)
            return true;
        Ensure();
        return mac_front((uint)windowId) != 0;
    }

    public static string Title(nint windowId)
    {
        Ensure();
        byte[] text = new byte[512];
        return mac_title((uint)windowId, text, text.Length) == 0 ? Decode(text) : "";
    }

    public static string Describe(nint windowId)
    {
        Ensure();
        byte[] text = new byte[256];
        mac_describe((uint)windowId, text, text.Length);
        return Decode(text);
    }

    public static string Fit(nint windowId)
    {
        Ensure();
        byte[] text = new byte[512];
        mac_fit((uint)windowId, text, text.Length);
        return Decode(text);
    }

    public static bool Capture(nint windowId, OpenCvSharp.Mat output)
    {
        Ensure();
        lock (Gate)
        {
            buffer ??= new byte[Capacity];
            int rc = mac_capture((uint)windowId, buffer, buffer.Length, out int width, out int height);
            if (rc != 0 || width <= 0 || height <= 0)
                return false;
            int bytes = width * height * 3;
            output.Create(height, width, OpenCvSharp.MatType.CV_8UC3);
            Marshal.Copy(buffer, 0, output.Data, bytes);
            return true;
        }
    }

    public static bool Click(nint windowId, int x, int y)
    {
        Ensure();
        return mac_click1920((uint)windowId, x, y) == 0;
    }

    public static bool TryMapPoint(nint windowId, int x, int y, out double screenX, out double screenY)
    {
        Ensure();
        int rc = mac_map_point((uint)windowId, x, y, out screenX, out screenY);
        return rc == 0;
    }

    public static bool ClickPlaceSelfTest()
    {
        Ensure();
        return mac_selftest_click_place() == 0;
    }

    public static void Wake(nint windowId)
    {
        if (windowId == 0)
            return;
        Ensure();
        mac_activate((uint)windowId);
        mac_move1920((uint)windowId, 180, 480);
    }

    public static void FocusTitleBar(nint windowId)
    {
        if (windowId == 0)
            return;
        Ensure();
        mac_click_titlebar((uint)windowId);
    }

    public static void SendWindowsKey(ushort virtualKey, bool keyUp)
    {
        int code = MacKeyCode(virtualKey);
        if (code < 0)
            return;
        Ensure();
        mac_key(code, keyUp ? 1 : 0);
    }

    public static short KeyState(int virtualKey)
    {
        int code = virtualKey switch
        {
            0x7A => 0x67,
            0x77 => 0x64, // F8(종료)
            _ => -1
        };
        if (code < 0)
            return 0;
        Ensure();
        return mac_key_down(code) != 0 ? unchecked((short)0x8000) : (short)0;
    }

    public static bool TryUseHangul(out string message)
    {
        Ensure();
        byte[] text = new byte[256];
        int code = mac_hangul(text, text.Length);
        message = Decode(text);
        return code == 0;
    }

    // 입력기를 거치지 않고 클립보드 + Cmd+V로 글자를 붙여 넣는다. 클립보드는 쓰기만 한다(읽으면 macOS 26이 허용 창을 띄움).
    public static bool PasteText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return false;
        Ensure();
        return mac_paste_text(text) == 0;
    }

    // 눌린 채 남았을 수 있는 Cmd·Shift·Ctrl·Option을 모두 뗀다.
    public static void ReleaseModifiers()
    {
        Ensure();
        mac_release_modifiers();
    }

    // 마지막으로 클릭을 막은 까닭(덮은 창 주인·이름·층). 로그용. 맥이 아니면 빈 글자.
    public static string BlockReason()
    {
        if (!OperatingSystem.IsMacOS())
            return "";
        Ensure();
        byte[] text = new byte[256];
        mac_block_reason(text, text.Length);
        return Decode(text);
    }

    // 접근성이 본 키보드 초점 앱 pid(입력 없음). 모르면 0(그때는 층 0 맨 위 창으로 판단한다).
    public static int FocusedPid()
    {
        Ensure();
        return mac_focused_pid();
    }

    // 시험용(입력 없음): 1920 좌표를 누르면 게임 창에 닿는지. 1 닿음, 0 다른 창이 덮음, -1 좌표 못 구함.
    public static int ClickAllowed(nint windowId, int x, int y)
    {
        Ensure();
        return mac_click_allowed((uint)windowId, x, y);
    }

    public static string UseEnglish()
    {
        Ensure();
        byte[] text = new byte[256];
        mac_english(text, text.Length);
        return Decode(text);
    }

    public static void CommitHangul()
    {
        Ensure();
        mac_commit_hangul();
    }

    public static bool TypeHangul(nint windowId, char syllable)
    {
        if (windowId == 0 || syllable is < '\uAC00' or > '\uD7A3')
            return false;
        Ensure();
        return mac_type_unichar((uint)windowId, syllable) == 0;
    }

    public static void Beep()
    {
        try
        {
            Ensure();
            mac_beep();
        }
        catch (Exception)
        {
        }
    }

    private static int MacKeyCode(ushort virtualKey)
    {
        if (virtualKey is >= (ushort)'A' and <= (ushort)'Z')
            return LetterCodes[virtualKey - 'A'];
        return virtualKey switch
        {
            0x26 => 0x7E,
            0x28 => 0x7D,
            0x25 => 0x7B,
            0x27 => 0x7C,
            0x0D => 0x24,
            0x1B => 0x35,
            0x08 => 0x33,
            0x10 => 0x38,
            0x30 => 0x1D,
            0x31 => 0x12,
            0x32 => 0x13,
            0x33 => 0x14,
            0x34 => 0x15,
            0x35 => 0x17,
            0x36 => 0x16,
            0x37 => 0x1A,
            0x38 => 0x1C,
            0x39 => 0x19,
            0x69 => 0x5C,
            _ => -1
        };
    }

    private static readonly int[] LetterCodes =
    [
        0x00, 0x0B, 0x08, 0x02, 0x0E, 0x03, 0x05, 0x04, 0x22, 0x26,
        0x28, 0x25, 0x2E, 0x2D, 0x1F, 0x23, 0x0C, 0x0F, 0x01, 0x11,
        0x20, 0x09, 0x0D, 0x07, 0x10, 0x06
    ];

    private static void Ensure()
    {
        if (loaded)
            return;
        lock (Gate)
        {
            if (loaded)
                return;
            string path = Compile();
            NativeLibrary.SetDllImportResolver(typeof(MacBridge).Assembly, (name, _, _) =>
                name == "libMacBridge" ? NativeLibrary.Load(path) : IntPtr.Zero);
            loaded = true;
        }
    }

    private static string Compile()
    {
        string root = Directory.GetCurrentDirectory();
        string source = Path.Combine(root, "tools", "MacBridge.m");
        string binary = Path.Combine(root, ".work", "tools", "libMacBridge.dylib");
        if (!File.Exists(source))
            throw new FileNotFoundException("맥 입력 보조 소스 tools/MacBridge.m 이 없습니다.", source);
        if (File.Exists(binary) && File.GetLastWriteTimeUtc(binary) >= File.GetLastWriteTimeUtc(source))
            return binary;

        Directory.CreateDirectory(Path.GetDirectoryName(binary)!);
        var compile = Process.Start(new ProcessStartInfo(
            "clang",
            $"-dynamiclib -fobjc-arc -O2 -framework AppKit -framework ApplicationServices -framework Carbon -framework CoreGraphics -framework AudioToolbox -o \"{binary}\" \"{source}\"")
        {
            RedirectStandardError = true,
            UseShellExecute = false
        }) ?? throw new InvalidOperationException("clang을 시작하지 못했습니다.");
        string error = compile.StandardError.ReadToEnd();
        compile.WaitForExit();
        if (compile.ExitCode != 0)
            throw new InvalidOperationException($"맥 입력 보조 프로그램 컴파일에 실패했습니다. {error}");
        return binary;
    }

    private static string Decode(byte[] text)
    {
        int length = Array.IndexOf(text, (byte)0);
        if (length < 0)
            length = text.Length;
        return Encoding.UTF8.GetString(text, 0, length);
    }

    [DllImport("libMacBridge", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mac_find([MarshalAs(UnmanagedType.LPUTF8Str)] string titleFilter, out uint windowId, out int pid);

    [DllImport("libMacBridge", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mac_alive(uint windowId);

    [DllImport("libMacBridge", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mac_front(uint windowId);

    [DllImport("libMacBridge", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mac_describe(uint windowId, byte[] buffer, int length);

    [DllImport("libMacBridge", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mac_title(uint windowId, byte[] buffer, int length);

    [DllImport("libMacBridge", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mac_fit(uint windowId, byte[] message, int messageLen);

    [DllImport("libMacBridge", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mac_capture(uint windowId, byte[] bgr, int capacity, out int width, out int height);

    [DllImport("libMacBridge", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mac_click1920(uint windowId, int x, int y);

    [DllImport("libMacBridge", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mac_map_point(uint windowId, int x, int y, out double screenX, out double screenY);

    [DllImport("libMacBridge", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mac_selftest_click_place();

    [DllImport("libMacBridge", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mac_click_titlebar(uint windowId);

    [DllImport("libMacBridge", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mac_activate(uint windowId);

    [DllImport("libMacBridge", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mac_move1920(uint windowId, int x, int y);

    [DllImport("libMacBridge", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mac_key(int keyCode, int keyUp);

    [DllImport("libMacBridge", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mac_key_down(int keyCode);

    [DllImport("libMacBridge", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mac_hangul(byte[] message, int messageLen);

    [DllImport("libMacBridge", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mac_english(byte[] message, int messageLen);

    [DllImport("libMacBridge", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mac_commit_hangul();

    [DllImport("libMacBridge", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mac_paste_text([MarshalAs(UnmanagedType.LPUTF8Str)] string text);

    [DllImport("libMacBridge", CallingConvention = CallingConvention.Cdecl)]
    private static extern void mac_release_modifiers();

    [DllImport("libMacBridge", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mac_click_allowed(uint windowId, int x, int y);

    [DllImport("libMacBridge", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mac_block_reason(byte[] buffer, int length);

    [DllImport("libMacBridge", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mac_focused_pid();

    [DllImport("libMacBridge", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mac_type_unichar(uint windowId, ushort syllable);

    [DllImport("libMacBridge", CallingConvention = CallingConvention.Cdecl)]
    private static extern void mac_beep();
}
