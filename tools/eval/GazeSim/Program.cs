using System.Globalization;
using System.Text.Json;
using GazeTrainingCore;

// ============================================================
//  模擬の視線で「狙った標的を選べるか」を数える(採点表 C4・C5 の計算)。
//  ・視線 = 狙った標的の中心 + 較正の残りずれ(端ほど大きい) + ゆらぎ + 欠測(瞬き)。画面の外に出た点は取れない(null)
//  ・課題は GazeTrainingCore の SymbolCancellationTask / MemoryMatchTask を、アプリと同じ設定(視線のときの端の扱い・累積注視)で動かす
//  ・どの版にも同じ決まり・同じ乱数の種で測る。種を変えた 5 組の平均と幅を出す
//  使い方: dotnet run -- [記号抹消の列] [行] [神経衰弱の列] [行]   (既定はアプリの既定 10×6・4×4)
// ============================================================

int symCols = args.Length > 0 ? int.Parse(args[0]) : 10, symRows = args.Length > 1 ? int.Parse(args[1]) : 6;
int memCols = args.Length > 2 ? int.Parse(args[2]) : 4, memRows = args.Length > 3 ? int.Parse(args[3]) : 4;

const double Hz = 60, TrialSec = 4.0;
const int Groups = 5, SeedsPerGroup = 20;

var report = new Dictionary<string, object>();
foreach (var (game, cond) in new[] { ("symbol", "edge"), ("memory", "edge"), ("symbol", "squint"), ("memory", "squint") })
{
    var groupStats = new List<(double Ok, double Wrong, double Sec)>();
    for (int g = 0; g < Groups; g++)
    {
        int ok = 0, wrong = 0, n = 0; double secSum = 0; int secN = 0;
        for (int s = 0; s < SeedsPerGroup; s++)
        {
            int seed = 1000 * g + s;
            foreach (var (r, c) in Positions(game == "symbol" ? symRows : memRows, game == "symbol" ? symCols : memCols, cond))
            {
                var outcome = game == "symbol"
                    ? RunSymbol(symCols, symRows, r, c, seed, cond)
                    : RunMemory(memCols, memRows, r, c, seed, cond);
                n++;
                if (outcome.Hit == true) { ok++; secSum += outcome.Sec; secN++; }
                else if (outcome.Hit == false) wrong++;
            }
        }
        groupStats.Add(((double)ok / n, (double)wrong / n, secN > 0 ? secSum / secN : double.NaN));
    }
    report[$"{game}_{cond}"] = new
    {
        ok_mean = Math.Round(groupStats.Average(x => x.Ok), 3),
        ok_min = Math.Round(groupStats.Min(x => x.Ok), 3),
        ok_max = Math.Round(groupStats.Max(x => x.Ok), 3),
        wrong_mean = Math.Round(groupStats.Average(x => x.Wrong), 3),
        wrong_max = Math.Round(groupStats.Max(x => x.Wrong), 3),
        sec_mean = Math.Round(groupStats.Where(x => !double.IsNaN(x.Sec)).DefaultIfEmpty((0, 0, double.NaN)).Average(x => x.Sec), 2),
    };
}
report["settings"] = new { symCols, symRows, memCols, memRows, edgeMargin = GazePipeline.EdgeMarginNorm, edgeHit = GazePipeline.EdgeHitExpandNorm, trialSec = TrialSec, hz = Hz, groups = Groups, seedsPerGroup = SeedsPerGroup };
Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));

// ---- 狙う位置: edge = 四隅と上下左右の端の真ん中 / squint = 内側の標的 ----
static IEnumerable<(int R, int C)> Positions(int rows, int cols, string cond)
{
    if (cond == "edge")
    {
        int mr = rows / 2, mc = cols / 2;
        return new[] { (0, 0), (0, cols - 1), (rows - 1, 0), (rows - 1, cols - 1), (0, mc), (rows - 1, mc), (mr, 0), (mr, cols - 1) };
    }
    return new[] { (1, 1), (1, cols - 2), (rows - 2, 1), (rows - 2, cols - 2), (rows / 2, cols / 2) };
}

static (bool? Hit, double Sec) RunSymbol(int cols, int rows, int r, int c, int seed, string cond)
{
    var src = new SimSource();
    var input = GazePipeline.Wrap(src);
    var task = new SymbolCancellationTask(new SymbolCancellationTaskDefinition { Columns = cols, Rows = rows, DurationSec = 1000, RandomSeed = seed }, input);
    GazePipeline.Attach(input, task);
    task.Start(DateTime.Now);
    var cells = task.BuildResult().Cells;
    var aim = cells.First(x => x.Row == r && x.Column == c);
    var gaze = new GazeModel(aim.CenterX, aim.CenterY, seed, cond);
    for (int i = 0; i < TrialSecSteps(); i++)
    {
        double t = i / 60.0;
        src.Set(gaze.Sample(t), t);
        task.Tick(GazePipeline.SessionTime(input, t));
        var now = task.BuildResult().Cells;
        var fired = now.FirstOrDefault(x => x.State != CancellationCellState.Present);
        if (fired != null) return (fired.Index == aim.Index, t);
    }
    return (null, 0);
}

static (bool? Hit, double Sec) RunMemory(int cols, int rows, int r, int c, int seed, string cond)
{
    var src = new SimSource();
    var input = GazePipeline.Wrap(src);
    var task = new MemoryMatchTask(new MemoryMatchTaskDefinition { Columns = cols, Rows = rows, RandomSeed = seed }, input);
    GazePipeline.Attach(input, task);
    task.Start(DateTime.Now);
    var cards = task.BuildResult().Cards;
    var aim = cards.First(x => x.Row == r && x.Column == c);
    var gaze = new GazeModel(aim.X + aim.W / 2, aim.Y + aim.H / 2, seed, cond);
    for (int i = 0; i < TrialSecSteps(); i++)
    {
        double t = i / 60.0;
        src.Set(gaze.Sample(t), t);
        task.Tick(GazePipeline.SessionTime(input, t));
        var fired = task.BuildResult().Cards.FirstOrDefault(x => x.State != MemoryCardState.FaceDown);
        if (fired != null) return (fired.Index == aim.Index, t);
    }
    return (null, 0);
}

static int TrialSecSteps() => (int)(4.0 * 60);

/// <summary>ならし(アプリと同じ GazeSmoother)を通した視線を返す入力元。</summary>
sealed class SimSource : IPointerSource
{
    private readonly GazeSmoother _smoother = GazePipeline.CreateSmoother();
    private (double X, double Y)? _cur;
    public void Set((double X, double Y)? raw, double t)
    {
        if (raw is { } p) _smoother.Add(t, p.X, p.Y);
        _cur = _smoother.Get(t);
    }
    public (double X, double Y)? GetCurrent() => _cur;
}

/// <summary>
/// 模擬の視線(決まりはどの版でも同じ)。
/// ・較正の残りずれ: 向きは乱数、大きさ 0.015 + 0.035 × (中心からの距離 / 0.7)。上の端(y &lt; 0.25)はさらに 0.02 下にずれる(上を見にくい)
/// ・ゆらぎ: 横 0.010・縦 0.016(画面に対する割合。60 Hz)
/// ・欠測: edge = 約 3 秒ごとに 0.15 秒の瞬き / squint(目を細める) = 0.05〜0.15 秒の途切れが 35% と、さらに 0.02 下へのずれ
/// ・画面の外(0〜1 の外)に出た点は取れない(null)
/// </summary>
sealed class GazeModel
{
    private readonly double _x, _y, _bx, _by;
    private readonly Random _rng;
    private readonly string _cond;
    private double _gapUntil = -1, _nextBlink;

    public GazeModel(double x, double y, int seed, string cond)
    {
        _x = x; _y = y; _cond = cond;
        _rng = new Random(seed * 7919 + (int)(x * 1000) * 31 + (int)(y * 1000));
        double d = Math.Min(1, Math.Sqrt((x - 0.5) * (x - 0.5) + (y - 0.5) * (y - 0.5)) / 0.7);
        double mag = 0.015 + 0.035 * d;
        double ang = _rng.NextDouble() * 2 * Math.PI;
        _bx = mag * Math.Cos(ang);
        _by = mag * Math.Sin(ang) + (y < 0.25 ? 0.02 : 0) + (cond == "squint" ? 0.02 : 0);
        _nextBlink = 0.5 + _rng.NextDouble() * 3;
    }

    public (double X, double Y)? Sample(double t)
    {
        if (t < _gapUntil) return null;
        if (_cond == "squint" && _rng.NextDouble() < 0.06) { _gapUntil = t + 0.05 + _rng.NextDouble() * 0.1; return null; }
        if (t >= _nextBlink) { _gapUntil = t + 0.15; _nextBlink = t + 2.5 + _rng.NextDouble() * 1.5; return null; }
        double gx = _x + _bx + Gauss() * 0.010, gy = _y + _by + Gauss() * 0.016;
        if (gx < 0 || gx > 1 || gy < 0 || gy > 1) return null;
        return (gx, gy);
    }

    private double Gauss()
    {
        double u1 = 1 - _rng.NextDouble(), u2 = _rng.NextDouble();
        return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
    }
}
