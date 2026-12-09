// 허풍선 경계(12월 6일 요청).
// 허풍선을 자주 틀린 뒤로 계정이 표적이 된 듯, 별일 없이도 허풍선이 계속 뜬다.
// 새 허풍선 판(1회차 감지)이 10분 안에 4번 이상 뜨면 국내성비서로 국내성에 간 뒤 멈추고 소리로 알린다
// (처음엔 2번이었으나 평소 빈도로도 걸릴 수 있어 사용자 요청으로 4번으로 올림).
// 같은 판 안의 2·3회차(틀린 뒤 새 문제)는 세지 않는다. 한 번 발동하면 기록을 비우고 다시 센다.
sealed class PuzzleGuard
{
    // 12/9 사용자 요청으로 끔: 허풍선 데이터 100개를 모으는 중이라 자주 떠도 국내성으로 피신하지 않고 계속 푼다.
    // 다시 켜려면 true로 바꾼다(빈도 기록은 꺼져 있어도 로그에 남긴다).
    public const bool Enabled = false;

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    public const int Limit = 4;

    private readonly List<TimeSpan> openings = [];

    public int Count => openings.Count;

    // 새 허풍선 판이 떴을 때 부른다. 10분 안에 Limit번 이상이면 true(발동).
    public bool NoteOpening(TimeSpan now)
    {
        openings.Add(now);
        openings.RemoveAll(t => now - t > Window);
        return openings.Count >= Limit;
    }

    public void Clear() => openings.Clear();

    public string Describe(TimeSpan now) =>
        string.Join(", ", openings.Select(t => $"{(now - t).TotalMinutes:0.0}분 전"));

    public static void Check(List<string> failures)
    {
        var guard = new PuzzleGuard();
        // 0, 3, 6분: 세 번까지는 발동하지 않는다.
        foreach (double minute in new[] { 0.0, 3, 6 })
        {
            if (guard.NoteOpening(TimeSpan.FromMinutes(minute)))
                failures.Add($"허풍선 경계: 10분 안에 {guard.Count}번으로는 발동하면 안 됩니다(4번부터).");
        }
        // 11분: 0분 기록은 10분이 지나 빠지고 3·6·11분 세 번이라 발동하지 않는다.
        if (guard.NoteOpening(TimeSpan.FromMinutes(11)))
            failures.Add("허풍선 경계: 10분이 지난 기록은 세지 않아야 합니다.");
        // 12분: 3·6·11·12분 네 번이라 발동한다.
        if (!guard.NoteOpening(TimeSpan.FromMinutes(12)))
            failures.Add("허풍선 경계: 10분 안에 네 번 뜨면 발동해야 합니다.");
        guard.Clear();
        if (guard.NoteOpening(TimeSpan.FromMinutes(13)))
            failures.Add("허풍선 경계: 발동 뒤에는 기록을 비우고 다시 세야 합니다.");
        // 정확히 10분 간격도 10분 안으로 센다: 13, 16, 19, 23분.
        guard.NoteOpening(TimeSpan.FromMinutes(16));
        guard.NoteOpening(TimeSpan.FromMinutes(19));
        if (!guard.NoteOpening(TimeSpan.FromMinutes(23)))
            failures.Add("허풍선 경계: 첫 기록과 정확히 10분 간격인 네 번째도 10분 안으로 셉니다.");
    }
}
