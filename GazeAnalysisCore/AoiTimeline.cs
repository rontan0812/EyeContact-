using System;
using System.Collections.Generic;
using System.Linq;

namespace tobiiEyetrackerAnalysis
{
    // ============================================================
    // 動的AOI(顔スキャン・色スキャンで得られる、時刻ごとに位置が変わるAOI)の
    // 時刻解決ロジック(UI非依存)。段階1まではMainWindow.xaml.cs側(WPF依存)に
    // あった補間処理(InterpolateTimedAoi)をこちらに移設し、描画(WPF側)と
    // 集計(AoiAnalyzer)の両方から同じ関数を呼ぶことで、見た目と数値が
    // 一致することを保証する。
    // ============================================================

    /// <summary>動的AOIの、ある時刻における検出矩形群1件分(顔/色スキャンのキーフレーム1つに対応)。
    /// UI非依存。Regionsの各要素のIdは、マージ前の元のトラックID。</summary>
    public class AoiTimedEntry
    {
        public double TimeSeconds { get; set; }
        public List<AoiDefinition> Regions { get; set; } = new();
    }

    /// <summary>
    /// 動的AOIの時系列データ(<see cref="AoiTimedEntry"/>の列、時刻昇順)から、指定時刻における
    /// 実効AOI矩形を解決する(UI非依存)。
    /// </summary>
    public static class AoiTimeResolver
    {
        /// <summary>timeline中で、指定時刻以下で最も遅いエントリのインデックスを二分探索で求める。
        /// timelineが空、または全エントリが指定時刻より後ならば-1。timelineは時刻昇順である前提
        /// (顔/色スキャンはスキャン開始から終了まで時刻順に記録するため、この前提は常に満たされる)。</summary>
        public static int FindFloorIndex(IReadOnlyList<AoiTimedEntry> timeline, double timeSeconds)
        {
            int lo = 0, hi = timeline.Count - 1, result = -1;
            while (lo <= hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (timeline[mid].TimeSeconds <= timeSeconds) { result = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            return result;
        }

        /// <summary>指定時刻における、各元トラックIDの補間済み矩形を返す(Id→AoiDefinition。
        /// 位置〔BoundingBox/PolygonPoints/ShapeType〕以外のフィールドは意味を持たない)。
        /// 描画側(WPF側のプレビュー)からも、集計側(<see cref="ResolveAtTime"/>経由)からも
        /// この関数を経由することで、同じ時刻には必ず同じ位置が使われることを保証する。</summary>
        public static Dictionary<int, AoiDefinition> InterpolateLeafBoxes(IReadOnlyList<AoiTimedEntry> timeline, double timeSeconds)
        {
            var result = new Dictionary<int, AoiDefinition>();
            if (timeline.Count == 0) return result;

            int idx = FindFloorIndex(timeline, timeSeconds);
            if (idx < 0) return result;

            var entryA = timeline[idx];
            if (idx + 1 >= timeline.Count)
            {
                foreach (var r in entryA.Regions) result[r.Id] = r;
                return result;
            }

            var entryB = timeline[idx + 1];
            double span = entryB.TimeSeconds - entryA.TimeSeconds;
            if (span <= 0)
            {
                foreach (var r in entryA.Regions) result[r.Id] = r;
                return result;
            }

            double alpha = Math.Clamp((timeSeconds - entryA.TimeSeconds) / span, 0, 1);
            foreach (var a in entryA.Regions)
            {
                var b = entryB.Regions.FirstOrDefault(r => r.Id == a.Id);
                if (b == null) { result[a.Id] = a; continue; }
                result[a.Id] = new AoiDefinition
                {
                    Id = a.Id,
                    Name = a.Name,
                    ShapeType = a.ShapeType,
                    IsEnabled = true,
                    PolygonPoints = a.PolygonPoints,
                    ActiveStart = a.ActiveStart,
                    ActiveEnd = a.ActiveEnd,
                    BoundingBox = new AoiRect(
                        a.BoundingBox.X + (b.BoundingBox.X - a.BoundingBox.X) * alpha,
                        a.BoundingBox.Y + (b.BoundingBox.Y - a.BoundingBox.Y) * alpha,
                        a.BoundingBox.Width  + (b.BoundingBox.Width  - a.BoundingBox.Width)  * alpha,
                        a.BoundingBox.Height + (b.BoundingBox.Height - a.BoundingBox.Height) * alpha)
                };
            }
            return result;
        }

        /// <summary>
        /// registry(現在のAOI登録一覧。呼び出し側で有効なものだけに絞って渡す想定、既存の
        /// 呼び出し規約と同じ)を、指定時刻における実効位置に解決したAOI定義リストに変換する。
        /// ・SubRegionsを持つAOI(手動マージ済みグループ)は、各サブ領域を個別に解決する
        ///   (サブ領域のIdは元トラックIdのままなので、timelineとそのまま突き合わせられる)。
        /// ・timeline上に元トラックIdが存在しないAOI(手動描画・JSON読込・静止画の顔登録など、
        ///   時系列データを持たない「静的AOI」)はregistryの矩形をそのまま使う(挙動不変)。
        /// ・timelineが空の場合はregistryをそのまま返す(動的AOIが1つも無いデータでは、
        ///   段階2導入前と完全に同じ結果になることを保証する)。
        /// </summary>
        public static List<AoiDefinition> ResolveAtTime(
            IReadOnlyList<AoiDefinition> registry,
            IReadOnlyList<AoiTimedEntry> timeline,
            double timeSeconds)
        {
            if (timeline.Count == 0) return registry.ToList();

            var leafBoxes = InterpolateLeafBoxes(timeline, timeSeconds);
            if (leafBoxes.Count == 0) return registry.ToList();

            return registry.Select(a => ResolveOne(a, leafBoxes)).ToList();
        }

        private static AoiDefinition ResolveOne(AoiDefinition a, Dictionary<int, AoiDefinition> leafBoxes)
        {
            if (a.SubRegions != null)
            {
                return new AoiDefinition
                {
                    Id = a.Id,
                    Name = a.Name,
                    ShapeType = a.ShapeType,
                    BoundingBox = a.BoundingBox,
                    PolygonPoints = a.PolygonPoints,
                    IsEnabled = a.IsEnabled,
                    ActiveStart = a.ActiveStart,
                    ActiveEnd = a.ActiveEnd,
                    SubRegions = a.SubRegions.Select(s => ResolveOne(s, leafBoxes)).ToList()
                };
            }

            if (leafBoxes.TryGetValue(a.Id, out var leaf))
            {
                return new AoiDefinition
                {
                    Id = a.Id,
                    Name = a.Name,
                    ShapeType = leaf.ShapeType,
                    BoundingBox = leaf.BoundingBox,
                    PolygonPoints = leaf.PolygonPoints,
                    IsEnabled = a.IsEnabled,
                    ActiveStart = a.ActiveStart,
                    ActiveEnd = a.ActiveEnd
                };
            }

            return a;
        }
    }
}
