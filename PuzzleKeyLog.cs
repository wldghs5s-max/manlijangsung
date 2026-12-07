using System.Runtime.InteropServices;
using System.Text;

// 보기 모드(--live --dry-run)에서 사람이 허풍선 답을 직접 칠 때, 그 판 기록 중에만 누른 키를 모은다.
// 녹화 속 입력창 글씨는 작아서 OCR이 ㅂ/ㅁ 받침 등을 헷갈리므로, 키를 두벌식으로 조합해 실제로 낸 답을 정답으로 쓴다.
// 판 기록(PuzzleArchive)이 열려 있을 때만 켜지고, 그 밖의 키는 보지도 남기지도 않는다.
sealed class PuzzleKeyRecorder : IDisposable
{
    public sealed record KeyEvent(long Ms, string Key);

    private const int VkBack = 0x08, VkEnter = 0x0D, VkShift = 0x10, VkEscape = 0x1B, VkSpace = 0x20, VkHangul = 0x15;
    private static readonly int[] Watched = [.. Enumerable.Range(0x41, 26), VkBack, VkEnter, VkEscape, VkSpace, VkHangul];
    private readonly Thread thread;
    private readonly CancellationTokenSource stop = new();
    private readonly object gate = new();
    private readonly List<KeyEvent> events = [];
    private readonly System.Diagnostics.Stopwatch clock = new();
    private volatile bool armed;

    public PuzzleKeyRecorder()
    {
        thread = new Thread(Loop) { IsBackground = true, Name = "PuzzleKeyRecorder" };
        thread.Start();
    }

    public void Begin()
    {
        lock (gate)
        {
            events.Clear();
            clock.Restart();
            armed = true;
        }
    }

    public List<KeyEvent> End()
    {
        lock (gate)
        {
            armed = false;
            var copy = new List<KeyEvent>(events);
            events.Clear();
            return copy;
        }
    }

    private void Loop()
    {
        var down = new bool[256];
        while (!stop.IsCancellationRequested)
        {
            if (!armed)
            {
                Array.Clear(down);
                Thread.Sleep(30);
                continue;
            }
            bool shift = (GetAsyncKeyState(VkShift) & 0x8000) != 0;
            foreach (int vk in Watched)
            {
                short s = GetAsyncKeyState(vk);
                bool isDown = (s & 0x8000) != 0;
                bool tapped = (s & 0x0001) != 0;
                if ((isDown && !down[vk]) || (!isDown && !down[vk] && tapped))
                {
                    string key = vk switch
                    {
                        VkBack => "BS",
                        VkEnter => "ENTER",
                        VkEscape => "ESC",
                        VkSpace => "SPACE",
                        VkHangul => "HANGUL",
                        _ => shift ? ((char)vk).ToString() : char.ToLowerInvariant((char)vk).ToString()
                    };
                    lock (gate)
                    {
                        if (armed)
                            events.Add(new KeyEvent(clock.ElapsedMilliseconds, key));
                    }
                }
                down[vk] = isDown;
            }
            Thread.Sleep(4);
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        if (thread.IsAlive)
            thread.Join(200);
        stop.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
}

// 두벌식 자판 키 → 한글 조합. Enter마다 그때까지 친 글을 낸 답으로 본다(게임은 Enter 뒤 입력창을 비운다).
static class Dubeolsik
{
    private const string Cho = "ㄱㄲㄴㄷㄸㄹㅁㅂㅃㅅㅆㅇㅈㅉㅊㅋㅌㅍㅎ";
    private const string Jung = "ㅏㅐㅑㅒㅓㅔㅕㅖㅗㅘㅙㅚㅛㅜㅝㅞㅟㅠㅡㅢㅣ";
    private const string Jong = "\0ㄱㄲㄳㄴㄵㄶㄷㄹㄺㄻㄼㄽㄾㄿㅀㅁㅂㅄㅅㅆㅇㅈㅊㅋㅌㅍㅎ";

    private static readonly Dictionary<char, char> Keys = new()
    {
        ['r'] = 'ㄱ', ['R'] = 'ㄲ', ['s'] = 'ㄴ', ['e'] = 'ㄷ', ['E'] = 'ㄸ', ['f'] = 'ㄹ', ['a'] = 'ㅁ', ['q'] = 'ㅂ', ['Q'] = 'ㅃ',
        ['t'] = 'ㅅ', ['T'] = 'ㅆ', ['d'] = 'ㅇ', ['w'] = 'ㅈ', ['W'] = 'ㅉ', ['c'] = 'ㅊ', ['z'] = 'ㅋ', ['x'] = 'ㅌ', ['v'] = 'ㅍ', ['g'] = 'ㅎ',
        ['k'] = 'ㅏ', ['o'] = 'ㅐ', ['O'] = 'ㅒ', ['i'] = 'ㅑ', ['j'] = 'ㅓ', ['p'] = 'ㅔ', ['P'] = 'ㅖ', ['u'] = 'ㅕ', ['h'] = 'ㅗ',
        ['y'] = 'ㅛ', ['n'] = 'ㅜ', ['b'] = 'ㅠ', ['m'] = 'ㅡ', ['l'] = 'ㅣ',
    };

    private static readonly Dictionary<(char, char), char> Vowels = new()
    {
        [('ㅗ', 'ㅏ')] = 'ㅘ', [('ㅗ', 'ㅐ')] = 'ㅙ', [('ㅗ', 'ㅣ')] = 'ㅚ', [('ㅜ', 'ㅓ')] = 'ㅝ', [('ㅜ', 'ㅔ')] = 'ㅞ', [('ㅜ', 'ㅣ')] = 'ㅟ', [('ㅡ', 'ㅣ')] = 'ㅢ',
    };

    private static readonly Dictionary<(char, char), char> Finals = new()
    {
        [('ㄱ', 'ㅅ')] = 'ㄳ', [('ㄴ', 'ㅈ')] = 'ㄵ', [('ㄴ', 'ㅎ')] = 'ㄶ', [('ㄹ', 'ㄱ')] = 'ㄺ', [('ㄹ', 'ㅁ')] = 'ㄻ', [('ㄹ', 'ㅂ')] = 'ㄼ',
        [('ㄹ', 'ㅅ')] = 'ㄽ', [('ㄹ', 'ㅌ')] = 'ㄾ', [('ㄹ', 'ㅍ')] = 'ㄿ', [('ㄹ', 'ㅎ')] = 'ㅀ', [('ㅂ', 'ㅅ')] = 'ㅄ',
    };

    private static bool IsVowel(char j) => Jung.Contains(j);

    // 키 목록 → (Enter로 낸 답들, Enter 없이 남은 글).
    public static (List<string> Submitted, string Pending) Compose(IEnumerable<string> keys)
    {
        var submitted = new List<string>();
        var done = new StringBuilder();
        var cur = new List<char>();
        bool hangul = true;
        foreach (string key in keys)
        {
            switch (key)
            {
                case "HANGUL":
                    Commit(done, cur);
                    hangul = !hangul;
                    continue;
                case "ENTER":
                    Commit(done, cur);
                    submitted.Add(done.ToString());
                    done.Clear();
                    continue;
                case "ESC":
                    continue;
                case "SPACE":
                    Commit(done, cur);
                    done.Append(' ');
                    continue;
                case "BS":
                    if (cur.Count > 0)
                        cur.RemoveAt(cur.Count - 1); // 조합 중이면 자모 하나를 지운다
                    else if (done.Length > 0)
                        done.Length--;
                    continue;
            }
            if (key.Length != 1)
                continue;
            char c = key[0];
            if (!hangul || !Keys.TryGetValue(c, out char jamo))
            {
                // 영문 상태이거나 두벌식에 없는 키(대문자 모음 등은 소문자로 본다)
                if (hangul && Keys.TryGetValue(char.ToLowerInvariant(c), out char lower))
                    jamo = lower;
                else
                {
                    Commit(done, cur);
                    done.Append(c);
                    continue;
                }
            }
            Feed(done, cur, jamo);
        }
        Commit(done, cur);
        return (submitted, done.ToString());
    }

    private static void Feed(StringBuilder done, List<char> cur, char jamo)
    {
        var next = new List<char>(cur) { jamo };
        if (Render(next) is not null)
        {
            cur.Add(jamo);
            return;
        }
        // 받침 뒤에 모음이 오면 마지막 자음이 다음 글자의 초성으로 넘어간다(갑+ㅏ → 가바).
        if (IsVowel(jamo) && cur.Count >= 3 && !IsVowel(cur[^1]))
        {
            char moved = cur[^1];
            cur.RemoveAt(cur.Count - 1);
            Commit(done, cur);
            cur.Add(moved);
            cur.Add(jamo);
            return;
        }
        Commit(done, cur);
        cur.Add(jamo);
    }

    private static void Commit(StringBuilder done, List<char> cur)
    {
        if (cur.Count == 0)
            return;
        done.Append(Render(cur) ?? string.Concat(cur));
        cur.Clear();
    }

    // 자모 목록이 한 글자로 묶이면 그 글자, 아니면 null.
    private static string? Render(List<char> j)
    {
        int i = 0;
        char? cho = null;
        if (i < j.Count && !IsVowel(j[i]))
            cho = j[i++];
        if (i >= j.Count)
            return cho is char lone && j.Count == 1 ? lone.ToString() : null;
        if (!IsVowel(j[i]))
            return null;
        char jung = j[i++];
        if (i < j.Count && IsVowel(j[i]))
        {
            if (!Vowels.TryGetValue((jung, j[i]), out jung))
                return null;
            i++;
        }
        if (cho is null)
            return i == j.Count ? jung.ToString() : null; // 초성 없는 모음만
        char jong = '\0';
        if (i < j.Count)
        {
            jong = j[i++];
            if (IsVowel(jong) || Jong.IndexOf(jong) <= 0)
                return null; // ㄸ·ㅃ·ㅉ는 받침이 못 된다
            if (i < j.Count)
            {
                if (!Finals.TryGetValue((jong, j[i]), out jong))
                    return null;
                i++;
            }
        }
        if (i != j.Count)
            return null;
        int code = 0xAC00 + (Cho.IndexOf(cho.Value) * 21 + Jung.IndexOf(jung)) * 28 + Math.Max(0, Jong.IndexOf(jong));
        return ((char)code).ToString();
    }

    public static int SelfTest()
    {
        (string keys, string want)[] cases =
        [
            ("tjdvndxotjrqusch ENTER", "성풍태석변초"),
            ("dnjs ENTER", "원"),
            ("dnls ENTER", "윈"),
            ("rkqtk ENTER", "갑사"),
            ("rkqt ENTER", "값"),
            ("dlfrdj ENTER", "읽어"),
            ("Tkd ENTER", "쌍"),
            ("dhkd ENTER", "왕"),
            ("qus BS BS ENTER", "ㅂ"),
            ("gksrmf BS ENTER", "한그"),
            ("rksk BS BS dmf ENTER", "가을"),
            ("dhks ENTER rkskek ENTER", "가나다"),
        ];
        int failures = 0;
        foreach ((string keys, string want) in cases)
        {
            var tokens = keys.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .SelectMany(t => t is "ENTER" or "BS" ? [t] : t.Select(ch => ch.ToString()));
            string got = Compose(tokens).Submitted.LastOrDefault() ?? "";
            bool ok = got == want;
            failures += ok ? 0 : 1;
            Console.WriteLine($"{(ok ? "통과" : "실패")} {keys} → {got} (기대 {want})");
        }
        return failures == 0 ? 0 : 4;
    }
}
