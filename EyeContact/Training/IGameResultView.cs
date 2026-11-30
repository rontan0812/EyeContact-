using System.Windows;

namespace EyeContact
{
    // ============================================================
    //  IGameResultView<TResult> — トレーニングゲームの View 共通インターフェース。
    //
    //  各ゲームの View(TrainingView/SymbolCancellationView/DelayedRpsView/
    //  MemoryMatchView)は、いずれも「説明→課題→結果」を1ウィンドウで切り替え、
    //  終了時に自分の Result プロパティへ結果を格納するという同じ形をしている。
    //  これを共通化しておくことで、MainWindow 側の起動コード(ShowDialog→
    //  null チェック→受け取り)を1つのヘルパーメソッド(RunGame)にまとめられる。
    //  §25「1ゲーム＝1コアファイル」の手順3(MainWindowへの登録)を軽くするための、
    //  §29に続く拡張性改善の一環(§30)。
    // ============================================================

    /// <summary>ゲーム画面(Window)が「結果を Result プロパティで公開する」ことを表す最小のインターフェース。
    /// まだ結果が確定していない(閉じずにキャンセルした等)場合は null。</summary>
    public interface IGameResultView<TResult> where TResult : class
    {
        TResult? Result { get; }
    }
}
