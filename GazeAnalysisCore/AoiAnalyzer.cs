using System.Collections.Generic;
using System.Linq;

namespace tobiiEyetrackerAnalysis
{
    // ============================================================
    // AOI(注視領域)判定・滞在分析ロジック(UI非依存)。
    // MainWindow.xaml.cs から純粋関数として切り出したもの。
    // WPFの型(System.Windows.Rect/Point/Brush等)には一切依存しない。
    // ============================================================

    public enum AoiShapeKind { Rectangle, Circle }

    /// <summary>矩形領域(UI非依存)。</summary>
    public readonly struct AoiRect
    {
        public double X { get; }
        public double Y { get; }
        public double Width { get; }
        public double Height { get; }

        public AoiRect(double x, double y, double width, double height)
        {
            X = x; Y = y; Width = width; Height = height;
        }

        public bool Contains(double px, double py) =>
            px >= X && px <= X + Width && py >= Y && py <= Y + Height;
    }

    /// <summary>点(UI非依存)。多角形AOIの頂点に使う。</summary>
    public readonly struct AoiPoint
    {
        public double X { get; }
        public double Y { get; }

        public AoiPoint(double x, double y)
        {
            X = x; Y = y;
        }
    }

    /// <summary>AOI1件の定義(UI非依存)。MainWindow側の AoiData から変換して使う。</summary>
    public class AoiDefinition
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public AoiShapeKind ShapeType { get; set; }
        public AoiRect BoundingBox { get; set; }
        public List<AoiPoint>? PolygonPoints { get; set; }
        public bool IsEnabled { get; set; } = true;
        public List<AoiDefinition>? SubRegions { get; set; }
        public double? ActiveStart { get; set; }
        public double? ActiveEnd { get; set; }
    }

    /// <summary>視線が「どのAOI(またはAOI外)に何秒間いたか」を表す1区間。</summary>
    public class GazeSegment
    {
        public int? AoiId { get; set; }
        public double StartTime { get; set; }
        public double EndTime { get; set; }
        public double Duration => EndTime - StartTime;
    }

    /// <summary>AOI滞在の分析(UI非依存)。MainWindowのイベントハンドラから呼ばれる純粋計算処理。</summary>
    public static class AoiAnalyzer
    {
        /// <summary>指定時刻にこのAOIが有効(時間制限なし、または範囲内)かどうか。</summary>
        public static bool IsAoiActiveAtTime(AoiDefinition aoi, double time)
        {
            if (!aoi.ActiveStart.HasValue) return true;
            if (time < 0) return true;
            return time >= aoi.ActiveStart.Value && (!aoi.ActiveEnd.HasValue || time <= aoi.ActiveEnd.Value);
        }

        /// <summary>キャンバス座標の点がAOI内にあるか。</summary>
        public static bool PointInAoi(double canvasX, double canvasY, AoiDefinition aoi)
        {
            if (aoi.SubRegions != null)
                return aoi.SubRegions.Any(sub => PointInAoi(canvasX, canvasY, sub));

            if (aoi.PolygonPoints != null && aoi.PolygonPoints.Count > 2)
            {
                // レイキャスティング法
                bool inside = false;
                int j = aoi.PolygonPoints.Count - 1;
                for (int i = 0; i < aoi.PolygonPoints.Count; i++)
                {
                    var pi = aoi.PolygonPoints[i]; var pj = aoi.PolygonPoints[j];
                    if ((pi.Y > canvasY) != (pj.Y > canvasY) &&
                        canvasX < (pj.X - pi.X) * (canvasY - pi.Y) / (pj.Y - pi.Y) + pi.X)
                        inside = !inside;
                    j = i;
                }
                return inside;
            }

            if (aoi.ShapeType == AoiShapeKind.Circle)
            {
                double cx = aoi.BoundingBox.X + aoi.BoundingBox.Width / 2;
                double cy = aoi.BoundingBox.Y + aoi.BoundingBox.Height / 2;
                double rx = aoi.BoundingBox.Width / 2, ry = aoi.BoundingBox.Height / 2;
                if (rx <= 0 || ry <= 0) return false;
                double dx = (canvasX - cx) / rx, dy = (canvasY - cy) / ry;
                return dx * dx + dy * dy <= 1.0;
            }

            return aoi.BoundingBox.Contains(canvasX, canvasY);
        }

        /// <summary>サンプル1点が属するAOIのIdを返す。どれにも属さなければnull(「AOI外」)。重複時は先勝ち。</summary>
        public static int? ClassifyAoi(GazePointData p, IEnumerable<AoiDefinition> aois, GazeCanvasMapper mapper)
        {
            mapper.ToCanvas(p.X, p.Y, out double cx, out double cy);
            foreach (var aoi in aois)
            {
                if (!IsAoiActiveAtTime(aoi, p.TimeSec)) continue;
                if (PointInAoi(cx, cy, aoi)) return aoi.Id;
            }
            return null;
        }

        /// <summary>
        /// サンプル1点が属するAOIのIdを返す(動的AOI対応版、段階2)。registryを、そのサンプルの
        /// 時刻(p.TimeSec)におけるtimelineの実効位置に解決してから判定する。timelineが空、または
        /// registry中のAOIがtimelineに時系列データを持たない場合は、そのAOIはregistryの矩形の
        /// まま判定される(静的AOIの挙動は不変)。
        /// </summary>
        public static int? ClassifyAoi(
            GazePointData p,
            IReadOnlyList<AoiDefinition> registry,
            IReadOnlyList<AoiTimedEntry> timeline,
            GazeCanvasMapper mapper)
        {
            // timelineが空(動的AOIを1つも使っていないデータ)なら、既存の静的判定にそのまま委譲する。
            // AoiTimeResolver.ResolveAtTimeも同じ場合にregistryをそのまま返すため結果は同じだが、
            // 「本当に同一のコードパスを通る」ことを明示的に保証するためあえて分岐する。
            if (timeline.Count == 0) return ClassifyAoi(p, registry, mapper);
            var resolved = AoiTimeResolver.ResolveAtTime(registry, timeline, p.TimeSec);
            return ClassifyAoi(p, resolved, mapper);
        }

        /// <summary>
        /// サンプル列を「どのAOI(またはAOI外)に何秒間いたか」の区間列に変換する。
        /// </summary>
        /// <param name="enableGapSplit">
        /// false にすると欠測を跨いでセグメントを連結する(旧実装の挙動)。検証・比較用。通常は true。
        /// </param>
        public static List<GazeSegment> BuildSegments(
            List<GazePointData> pts,
            IEnumerable<AoiDefinition> aois,
            GazeCanvasMapper mapper,
            double medianIntervalSec,
            bool enableGapSplit = true)
        {
            var segments = new List<GazeSegment>();
            if (pts.Count == 0) return segments;

            var activeAois = aois as IReadOnlyList<AoiDefinition> ?? aois.ToList();

            int? currentAoi = ClassifyAoi(pts[0], activeAois, mapper);
            double segStart = pts[0].TimeSec;
            double gapThreshold = GazeFilters.GapThreshold(medianIntervalSec);

            for (int i = 1; i < pts.Count; i++)
            {
                int? aoiId = ClassifyAoi(pts[i], activeAois, mapper);

                // 欠測(トラッキングロス)を跨いだ場合は、直前サンプルでセグメントを閉じる。
                // そうしないと欠測時間も注視時間として計上され、滞在時間が水増しされる。
                bool isGap = enableGapSplit && (pts[i].TimeSec - pts[i - 1].TimeSec) > gapThreshold;

                if (isGap)
                {
                    segments.Add(new GazeSegment
                    {
                        AoiId = currentAoi,
                        StartTime = segStart,
                        EndTime = pts[i - 1].TimeSec + medianIntervalSec
                    });
                    currentAoi = aoiId;
                    segStart = pts[i].TimeSec;
                }
                else if (aoiId != currentAoi)
                {
                    segments.Add(new GazeSegment { AoiId = currentAoi, StartTime = segStart, EndTime = pts[i].TimeSec });
                    currentAoi = aoiId;
                    segStart = pts[i].TimeSec;
                }
            }
            segments.Add(new GazeSegment { AoiId = currentAoi, StartTime = segStart, EndTime = pts[^1].TimeSec + medianIntervalSec });
            return segments;
        }

        /// <summary>
        /// <see cref="BuildSegments(List{GazePointData}, IEnumerable{AoiDefinition}, GazeCanvasMapper, double, bool)"/>
        /// の動的AOI対応版(段階2)。各サンプルを、そのサンプル自身の時刻におけるtimelineの実効位置
        /// (顔・色スキャンで動いたAOIの位置)で判定する。timelineが空ならAoiTimeResolverが
        /// registryをそのまま返すため、静的AOIのみのデータでは既存の結果と完全に一致する。
        /// </summary>
        public static List<GazeSegment> BuildSegments(
            List<GazePointData> pts,
            IReadOnlyList<AoiDefinition> registry,
            IReadOnlyList<AoiTimedEntry> timeline,
            GazeCanvasMapper mapper,
            double medianIntervalSec,
            bool enableGapSplit = true)
        {
            // timelineが空(動的AOIなし)なら既存の静的実装にそのまま委譲する(結果を完全一致させる)。
            if (timeline.Count == 0) return BuildSegments(pts, registry, mapper, medianIntervalSec, enableGapSplit);

            var segments = new List<GazeSegment>();
            if (pts.Count == 0) return segments;

            int? currentAoi = ClassifyAoi(pts[0], registry, timeline, mapper);
            double segStart = pts[0].TimeSec;
            double gapThreshold = GazeFilters.GapThreshold(medianIntervalSec);

            for (int i = 1; i < pts.Count; i++)
            {
                int? aoiId = ClassifyAoi(pts[i], registry, timeline, mapper);

                bool isGap = enableGapSplit && (pts[i].TimeSec - pts[i - 1].TimeSec) > gapThreshold;

                if (isGap)
                {
                    segments.Add(new GazeSegment
                    {
                        AoiId = currentAoi,
                        StartTime = segStart,
                        EndTime = pts[i - 1].TimeSec + medianIntervalSec
                    });
                    currentAoi = aoiId;
                    segStart = pts[i].TimeSec;
                }
                else if (aoiId != currentAoi)
                {
                    segments.Add(new GazeSegment { AoiId = currentAoi, StartTime = segStart, EndTime = pts[i].TimeSec });
                    currentAoi = aoiId;
                    segStart = pts[i].TimeSec;
                }
            }
            segments.Add(new GazeSegment { AoiId = currentAoi, StartTime = segStart, EndTime = pts[^1].TimeSec + medianIntervalSec });
            return segments;
        }

        /// <summary>AOIごとの滞在率(サンプル数ベース、0〜1の割合)。</summary>
        public static Dictionary<int, double> ComputeHitRates(
            List<GazePointData> pts,
            IEnumerable<AoiDefinition> aois,
            GazeCanvasMapper mapper)
        {
            var result = new Dictionary<int, double>();
            foreach (var aoi in aois)
            {
                int hits = pts.Count(p =>
                {
                    if (!IsAoiActiveAtTime(aoi, p.TimeSec)) return false;
                    mapper.ToCanvas(p.X, p.Y, out double cx, out double cy);
                    return PointInAoi(cx, cy, aoi);
                });
                result[aoi.Id] = pts.Count > 0 ? hits / (double)pts.Count : 0.0;
            }
            return result;
        }

        /// <summary>
        /// <see cref="ComputeHitRates(List{GazePointData}, IEnumerable{AoiDefinition}, GazeCanvasMapper)"/>
        /// の動的AOI対応版(段階2)。各サンプルをそれぞれの時刻でのtimeline実効位置と照合する。
        /// 既存実装と同じく「AOIごとに独立してヒット判定する」方式(AOI同士が重なっている場合、
        /// 1点が複数AOIのヒットとして数えられ得る。ClassifyAoiの「先勝ち・重複なし」とは異なる)
        /// を維持する。
        /// </summary>
        public static Dictionary<int, double> ComputeHitRates(
            List<GazePointData> pts,
            IReadOnlyList<AoiDefinition> registry,
            IReadOnlyList<AoiTimedEntry> timeline,
            GazeCanvasMapper mapper)
        {
            // timelineが空(動的AOIなし)なら既存の静的実装にそのまま委譲する(結果を完全一致させる)。
            if (timeline.Count == 0) return ComputeHitRates(pts, registry, mapper);

            var hitCounts = registry.ToDictionary(a => a.Id, _ => 0);

            foreach (var p in pts)
            {
                var resolved = AoiTimeResolver.ResolveAtTime(registry, timeline, p.TimeSec);
                mapper.ToCanvas(p.X, p.Y, out double cx, out double cy);
                foreach (var aoi in resolved)
                {
                    if (!IsAoiActiveAtTime(aoi, p.TimeSec)) continue;
                    if (PointInAoi(cx, cy, aoi)) hitCounts[aoi.Id]++;
                }
            }

            var result = new Dictionary<int, double>();
            foreach (var a in registry)
                result[a.Id] = pts.Count > 0 ? hitCounts[a.Id] / (double)pts.Count : 0.0;
            return result;
        }

        /// <summary>AOIごとの合計滞在時間[秒](セグメントベース)。「AOI外」(AoiId==null)は含まない。</summary>
        public static Dictionary<int, double> ComputeDwellTimes(List<GazeSegment> segments)
        {
            var result = new Dictionary<int, double>();
            foreach (var seg in segments)
            {
                if (!seg.AoiId.HasValue) continue;
                result[seg.AoiId.Value] = result.GetValueOrDefault(seg.AoiId.Value, 0) + seg.Duration;
            }
            return result;
        }
    }
}
