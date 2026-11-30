namespace GazeTrainingCore
{
    /// <summary>
    /// 課題への入力(注視点)。マウス・視線のいずれからも供給できるよう、
    /// 課題ロジック(SustainedAttentionTask等)は座標の取得元を一切意識しない。
    /// 座標は正規化座標(0〜1、画面/課題表示領域基準)。既存の視線データ(GazeAnalysisCore)と
    /// 同じ形式にすることで、将来の視線データとの突き合わせを容易にする。
    /// </summary>
    public interface IPointerSource
    {
        /// <summary>現在の注視点(正規化座標 0〜1)。取得できない場合はnull(視線ロスト等)。</summary>
        (double X, double Y)? GetCurrent();
    }
}
