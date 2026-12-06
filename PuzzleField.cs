using OpenCvSharp;

// 허풍선 입력칸에 실제로 들어간 글자 칸 수를 화면에서 센다.
// 19:48 실전에서 "여귀세슬두우"를 쳤는데 입력칸에는 "여귀세ㅅ"만 남고 그 뒤 키·클릭이 반영되지 않았다.
// 봇은 칸을 보지 않고 OK를 눌렀고, 같은 답을 다시 쳐도 칸은 그대로였다. 그래서 OK 전에 칸 수를 확인한다.
// 칸 자리는 1920x1080 기준 x=756부터 25픽셀 간격, 글자는 y 916~947의 검은 글씨다.
// 커서(세로줄)는 각 칸 시작 3픽셀 앞에 그려져서 칸 범위(시작+1 ~ 시작+19)에 들어오지 않는다.
static class PuzzleField
{
    private const int Left = 756;
    private const int Pitch = 25;
    private const int Top = 916;
    private const int Bottom = 948;
    private const int Dark = 90;
    private const int FilledPixels = 15;
    private const int MaxCells = 8;

    // 왼쪽부터 글자가 이어진 칸 수. originX/Y는 frame이 1920x1080 화면의 어디를 자른 것인지다.
    public static int CountCells(Mat frame, int originX = 0, int originY = 0)
    {
        if (frame.Empty() || frame.Type() != MatType.CV_8UC3)
            return -1;
        int count = 0;
        for (int i = 0; i < MaxCells; i++)
        {
            int x0 = Left + (Pitch * i) + 1 - originX;
            int x1 = Left + (Pitch * i) + 19 - originX;
            int y0 = Top - originY;
            int y1 = Bottom - originY;
            if (x0 < 0 || y0 < 0 || x1 >= frame.Width || y1 > frame.Height)
                return count;
            int dark = 0;
            for (int y = y0; y < y1; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    Vec3b p = frame.At<Vec3b>(y, x);
                    if (Math.Max(p.Item0, Math.Max(p.Item1, p.Item2)) < Dark)
                        dark++;
                }
            }
            if (dark < FilledPixels)
                break;
            count++;
        }
        return count;
    }

    // Verification의 그림은 1920x1080 화면에서 (740,905)부터 380x60을 자른 실전 녹화 프레임이다.
    public static void Check(List<string> failures)
    {
        (string File, int Cells)[] samples =
        [
            ("Verification/puzzle-field-6-a.png", 6),
            ("Verification/puzzle-field-6-b.png", 6),
            ("Verification/puzzle-field-0.png", 0),
            ("Verification/puzzle-field-4-stuck.png", 4)
        ];
        foreach ((string file, int cells) in samples)
        {
            string path = Path.Combine(Directory.GetCurrentDirectory(), file);
            if (!System.IO.File.Exists(path))
            {
                failures.Add("허풍선 입력칸 점검 그림이 없습니다: " + file);
                continue;
            }
            using Mat crop = Cv2.ImRead(path, ImreadModes.Color);
            int read = CountCells(crop, 740, 905);
            if (read != cells)
                failures.Add($"허풍선 입력칸 칸 수를 잘못 셉니다: {file} 기대 {cells}칸, 읽음 {read}칸");
        }
    }
}
