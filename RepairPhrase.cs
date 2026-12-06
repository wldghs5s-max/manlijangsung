using System.Diagnostics;
using System.Globalization;
using System.Text;
#if WINDOWS10_0_19041_0_OR_GREATER
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
#endif
using OpenCvSharp;

static class RepairPhrase
{
    public static bool MeansNoBricks(string? line) => FromLine(line) == RepairDialog.NoBrick;

    public static RepairDialog FromLine(string? line)
    {
        if (string.IsNullOrEmpty(line))
            return RepairDialog.None;
        if ((line.Contains('벽') || line.Contains('돌')) && line.Contains('없'))
            return RepairDialog.NoBrick;
        if (line.Contains("잘했") || line.Contains("사두") || line.Contains("부서졌"))
            return RepairDialog.BrickUsed;
        if (line.Contains("부서") || line.Contains("고쳐"))
            return RepairDialog.Crack;
        return RepairDialog.None;
    }
}

sealed class RepairLineReader : IDisposable
{
    private readonly string imagePath = Path.Combine(Path.GetTempPath(), "BonghwangWall", "repair-line.png");
#if !WINDOWS10_0_19041_0_OR_GREATER
    private Process? process;
    private StreamWriter? input;
    private StreamReader? output;
#else
    private OcrEngine? engine;
#endif

    public string? Read(Mat color)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(imagePath)!);
        if (!Cv2.ImWrite(imagePath, color))
            return null;
#if WINDOWS10_0_19041_0_OR_GREATER
        return ReadWindows();
#else
        return ReadMac();
#endif
    }

    public void Dispose()
    {
#if !WINDOWS10_0_19041_0_OR_GREATER
        try
        {
            if (process is { HasExited: false })
            {
                input?.WriteLine("EXIT");
                process.WaitForExit(1000);
            }
        }
        catch (IOException)
        {
        }
        if (process is { HasExited: false })
            process.Kill(entireProcessTree: true);
        process?.Dispose();
        process = null;
#endif
    }

#if WINDOWS10_0_19041_0_OR_GREATER
    private string ReadWindows()
    {
        engine ??= OpenEngine();
        using FileStream file = File.OpenRead(imagePath);
        using var random = file.AsRandomAccessStream();
        BitmapDecoder decoder = BitmapDecoder.CreateAsync(random).GetAwaiter().GetResult();
        using SoftwareBitmap bitmap = decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied).GetAwaiter().GetResult();
        OcrResult result = engine.RecognizeAsync(bitmap).GetAwaiter().GetResult();
        var text = new StringBuilder();
        foreach (OcrLine line in result.Lines)
        {
            foreach (OcrWord word in line.Words)
                text.Append(word.Text);
        }
        return text.ToString();
    }

    private static OcrEngine OpenEngine()
    {
        Language? language = OcrEngine.AvailableRecognizerLanguages
            .FirstOrDefault(item => item.LanguageTag.StartsWith("ko", StringComparison.OrdinalIgnoreCase));
        return language is null
            ? throw new InvalidOperationException("Windows에 한국어 광학 문자 인식이 없습니다.")
            : OcrEngine.TryCreateFromLanguage(language)
                ?? throw new InvalidOperationException("Windows 한국어 문자 인식기를 시작하지 못했습니다.");
    }
#else
    private string? ReadMac()
    {
        if (DateTime.UtcNow < skipUntil)
            return null;
        EnsureProcess();
        input!.WriteLine(imagePath);
        var glyphs = new List<(string Glyph, double X, double Y)>();
        string? failure = null;
        while (ReadLineWithin() is string line)
        {
            if (line == "END")
            {
                if (failure is not null)
                    throw new InvalidOperationException(failure);
                return Join(glyphs);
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

    // 보조 프로그램이 멈추면 ReadLine이 영원히 기다려 주 루프(F11·END 확인 포함)가 30시간 내내 멈춘다.
    // 첫 판독(Vision 모델 읽기)은 15초, 그 뒤는 4초까지 기다리고, 넘으면 보조 프로그램을 죽여 다음 판독에서 새로 띄운다.
    // 한 번 멈추면 30초 동안은 읽지 않는다(한 프레임에 여러 번 부르므로 그대로 두면 매번 시간 초과만큼 주 루프가 묶인다).
    private bool answeredOnce;
    private bool everAnswered;
    private DateTime skipUntil = DateTime.MinValue;

    private string? ReadLineWithin()
    {
        TimeSpan timeout = answeredOnce ? TimeSpan.FromSeconds(4) : everAnswered ? TimeSpan.FromSeconds(6) : TimeSpan.FromSeconds(15);
        Task<string?> pending = output!.ReadLineAsync();
        if (!((IAsyncResult)pending).AsyncWaitHandle.WaitOne(timeout))
        {
            KillProcess();
            skipUntil = DateTime.UtcNow.AddSeconds(30);
            throw new TimeoutException($"수리 문구 인식 보조 프로그램이 {timeout.TotalSeconds:0}초 동안 답하지 않았습니다. 30초 동안 읽지 않습니다.");
        }
        string? line = pending.GetAwaiter().GetResult();
        if (line is not null)
        {
            answeredOnce = true;
            everAnswered = true;
        }
        return line;
    }

    private void KillProcess()
    {
        try
        {
            if (process is { HasExited: false })
                process.Kill(entireProcessTree: true);
        }
        catch
        {
        }
        process?.Dispose();
        process = null;
        input = null;
        output = null;
        answeredOnce = false;
    }

    private void EnsureProcess()
    {
        if (process is { HasExited: false })
            return;
        process?.Dispose();
        answeredOnce = false;
        string binary = EnsureBinary();
        var start = new ProcessStartInfo(binary)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            // BOM 없는 UTF-8(Encoding.UTF8은 첫 줄 앞에 U+FEFF를 붙여 첫 판독이 실패한다).
            StandardInputEncoding = new UTF8Encoding(false)
        };
        process = Process.Start(start) ?? throw new InvalidOperationException("문자 인식 보조 프로그램을 시작하지 못했습니다.");
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        input = process.StandardInput;
        output = process.StandardOutput;
        input.AutoFlush = true;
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

    private static string Join(List<(string Glyph, double X, double Y)> glyphs)
    {
        return string.Concat(
            glyphs
                .GroupBy(glyph => Math.Round(glyph.Y * 20) / 20)
                .OrderByDescending(group => group.Key)
                .SelectMany(group => group.OrderBy(glyph => glyph.X).Select(glyph => glyph.Glyph)));
    }
#endif
}
