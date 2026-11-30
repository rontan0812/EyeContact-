using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using GazeTrainingCore;

namespace EyeContact
{
    /// <summary>手で描いた AOI(図に対する 0〜1。図 = 視線を測ったモニタ全体)。</summary>
    public sealed class AoiItem
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public bool IsCircle { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public string ColorHex { get; set; } = "#FF5252";
    }

    /// <summary>基本統計(有効な点だけ。座標は 0〜1)。</summary>
    public sealed record GazeStats(int ValidPoints, int TotalRows, double MeanX, double MeanY,
        double VarX, double VarY, double SdX, double SdY, double Cov, double DurationSec);

    /// <summary>AOI 1 つの結果。</summary>
    public sealed record AoiResult(AoiItem Aoi, double DwellSec, double Rate);

    /// <summary>
    /// 分析(「どこをどれだけ見たか」だけ)。固視の検出や信頼区間などの研究用の計算は持たない(必要なら旧システムを使う)。
    /// 読み込みは GazeDataLoader、AOI の判定は AoiAnalyzer(GazeAnalysisCore)。
    /// </summary>
    public static class GazeAnalysis
    {
        /// <summary>AOI の色の順番(作った順に使う)。</summary>
        public static readonly string[] Palette = { "#FF5252", "#40C4FF", "#69F0AE", "#FFD740", "#E040FB", "#FF6E40", "#B2FF59", "#18FFFF" };

        public static GazeStats Stats(GazeLoadResult data)
        {
            var p = data.Points;
            int n = p.Count;
            if (n == 0) return new GazeStats(0, data.TotalRows, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, 0);
            double mx = p.Average(q => q.X), my = p.Average(q => q.Y);
            double vx = p.Sum(q => (q.X - mx) * (q.X - mx)) / n;
            double vy = p.Sum(q => (q.Y - my) * (q.Y - my)) / n;
            double cov = p.Sum(q => (q.X - mx) * (q.Y - my)) / n;
            return new GazeStats(n, data.TotalRows, mx, my, vx, vy, Math.Sqrt(vx), Math.Sqrt(vy), cov, data.DurationSec);
        }

        /// <summary>AOI を AoiAnalyzer に渡す形にする。図の大きさは 1000 × (1000 × 縦/横) とする。</summary>
        private static (List<AoiDefinition> Defs, GazeCanvasMapper Mapper) ToDefinitions(IReadOnlyList<AoiItem> aois, double aspect)
        {
            const double w = 1000;
            double h = w * aspect;
            var mapper = new GazeCanvasMapper(w, h);
            mapper.SetMediaSize(w, h);   // 図 = モニタ全体なので、0〜1 をそのまま図に伸ばす
            var defs = aois.Select(a => new AoiDefinition
            {
                Id = a.Id,
                Name = a.Name,
                ShapeType = a.IsCircle ? AoiShapeKind.Circle : AoiShapeKind.Rectangle,
                BoundingBox = new AoiRect(a.X * w, a.Y * h, a.Width * w, a.Height * h),
            }).ToList();
            return (defs, mapper);
        }

        /// <summary>
        /// AOI ごとの滞在時間(視線の点が AOI の中にあった時間。欠測はまたがない)と滞在率(有効な点のうち AOI の中にあった割合)。
        /// </summary>
        public static List<AoiResult> AoiResults(GazeLoadResult data, IReadOnlyList<AoiItem> aois, double aspect)
        {
            var list = new List<AoiResult>();
            if (aois.Count == 0) return list;
            var (defs, mapper) = ToDefinitions(aois, aspect);
            var segments = AoiAnalyzer.BuildSegments(data.Points, defs, mapper, data.MedianIntervalSec);
            var dwell = AoiAnalyzer.ComputeDwellTimes(segments);
            var rates = AoiAnalyzer.ComputeHitRates(data.Points, defs, mapper);
            foreach (var a in aois)
                list.Add(new AoiResult(a, dwell.GetValueOrDefault(a.Id), rates.GetValueOrDefault(a.Id)));
            return list;
        }

        /// <summary>AOI のタイムライン(いつどの AOI を見ていたか)。AoiId が null の区間は AOI の外。</summary>
        public static List<GazeSegment> Timeline(GazeLoadResult data, IReadOnlyList<AoiItem> aois, double aspect)
        {
            if (aois.Count == 0 || data.Points.Count == 0) return new List<GazeSegment>();
            var (defs, mapper) = ToDefinitions(aois, aspect);
            return AoiAnalyzer.BuildSegments(data.Points, defs, mapper, data.MedianIntervalSec);
        }

        /// <summary>
        /// ヒートマップの密度(cols × rows、0〜1 に正規化)。点ごとに、ガウスでぼかした重みを足す(ぼかしの幅は図の幅の約 3%)。
        /// </summary>
        public static double[,] Density(IReadOnlyList<GazePointData> pts, int cols, int rows, double sigmaFraction = 0.03)
        {
            var grid = new double[rows, cols];
            if (pts.Count == 0) return grid;
            var counts = new double[rows, cols];
            foreach (var p in pts)
            {
                int c = Math.Clamp((int)(p.X * cols), 0, cols - 1);
                int r = Math.Clamp((int)(p.Y * rows), 0, rows - 1);
                counts[r, c] += 1;
            }
            double sigma = Math.Max(1, sigmaFraction * cols);
            int rad = (int)Math.Ceiling(sigma * 3);
            var k = new double[2 * rad + 1];
            for (int i = -rad; i <= rad; i++) k[i + rad] = Math.Exp(-(i * i) / (2 * sigma * sigma));
            // 横・縦の順にぼかす(分けて計算すると速い)
            var tmp = new double[rows, cols];
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                {
                    double s = 0;
                    for (int i = -rad; i <= rad; i++) { int cc = c + i; if (cc >= 0 && cc < cols) s += counts[r, cc] * k[i + rad]; }
                    tmp[r, c] = s;
                }
            double max = 0;
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                {
                    double s = 0;
                    for (int i = -rad; i <= rad; i++) { int rr = r + i; if (rr >= 0 && rr < rows) s += tmp[rr, c] * k[i + rad]; }
                    grid[r, c] = s;
                    if (s > max) max = s;
                }
            if (max > 0)
                for (int r = 0; r < rows; r++)
                    for (int c = 0; c < cols; c++) grid[r, c] /= max;
            return grid;
        }
    }

    /// <summary>
    /// AOI の保存と読込(JSON)。旧システムの AOI セット(tobiiEyetrackerAnalysis.AoiSet、0〜1 の座標)と同じ形なので、
    /// どちらで作った AOI も、別の人・別の回に読み込んで使い回せる。
    /// </summary>
    public static class AoiPersistence
    {
        public sealed class AoiSetFile
        {
            public string Format { get; set; } = "tobiiEyetrackerAnalysis.AoiSet";
            public int Version { get; set; } = 1;
            public List<AoiSetEntry> Aois { get; set; } = new();
        }

        public sealed class AoiSetEntry
        {
            public int Id { get; set; }
            public string Name { get; set; } = "";
            public string ShapeType { get; set; } = "Rectangle";
            public double X { get; set; }
            public double Y { get; set; }
            public double Width { get; set; }
            public double Height { get; set; }
            public List<double[]>? PolygonPoints { get; set; }
            public bool IsEnabled { get; set; } = true;
            public double? ActiveStart { get; set; }
            public double? ActiveEnd { get; set; }
            public string? ColorHex { get; set; }
            public List<AoiSetEntry>? SubRegions { get; set; }
        }

        private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

        public static void Save(string path, IEnumerable<AoiItem> aois)
        {
            var file = new AoiSetFile
            {
                Aois = aois.Select(a => new AoiSetEntry
                {
                    Id = a.Id, Name = a.Name, ShapeType = a.IsCircle ? "Circle" : "Rectangle",
                    X = a.X, Y = a.Y, Width = a.Width, Height = a.Height, ColorHex = a.ColorHex,
                }).ToList(),
            };
            File.WriteAllText(path, JsonSerializer.Serialize(file, Json));
        }

        /// <summary>読み込む。多角形・部分領域(旧システムの顔の AOI など)は外枠の四角として読む。</summary>
        public static List<AoiItem> Load(string path)
        {
            var file = JsonSerializer.Deserialize<AoiSetFile>(File.ReadAllText(path), Json)
                       ?? throw new InvalidDataException("AOI のファイルとして読めませんでした。");
            var list = new List<AoiItem>();
            int id = 1;
            foreach (var e in file.Aois)
            {
                if (!e.IsEnabled) continue;
                string color = e.ColorHex ?? GazeAnalysis.Palette[(id - 1) % GazeAnalysis.Palette.Length];
                // 旧システムは "#AARRGGBB" で書くことがある。そのまま使える。
                list.Add(new AoiItem
                {
                    Id = id, Name = string.IsNullOrWhiteSpace(e.Name) ? $"AOI {id}" : e.Name,
                    IsCircle = e.ShapeType == "Circle",
                    X = e.X, Y = e.Y, Width = Math.Max(0, e.Width), Height = Math.Max(0, e.Height), ColorHex = color,
                });
                id++;
            }
            return list;
        }
    }
}
